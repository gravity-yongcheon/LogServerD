using System.Text.Json;
using LogServerD;
using Microsoft.Extensions.Logging.Abstractions;

static class ReliabilityChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var config = new ServerConfig
        {
            DbRetrySeconds = 1,
            DbTimeoutMs = 100,
            FlushMs = 15,
            BatchEvents = 2,
            SpoolMinFreeBytes = 0,
            StorageStallMs = 50,
            SpoolDir = Path.Combine(Path.GetTempPath(), "LogServerD-resilience-" + Wire.NewId())
        };
        var state = new RuntimeState(config);
        var inner = new ControlledStore { Failure = new IOException("DB offline") };
        var circuit = new ResilientLogStore(inner, config, state);
        var rows = Rows();
        try { await circuit.SaveAsync(rows, default); } catch (IOException) { }
        try { await circuit.SaveAsync(rows, default); } catch (StorageUnavailableException) { }
        check(inner.Calls == 1, "DB 장애 후 다음 배치는 DB 연결 재시도 없이 차단");
        await Task.Delay(1050);
        inner.Failure = null;
        await circuit.SaveAsync(rows, default);
        check(inner.Calls == 2 && inner.Saved == 1, "대기 시간 경과 후 DB 저장 재개");

        using (var spool = new FileSpool(config, NullLogger<FileSpool>.Instance, state))
        {
            await spool.WriteAsync(rows);
            await spool.WriteAsync(Rows());
            var dataError = new ControlledStore { RejectId = rows[0].EventId };
            await spool.RecoverAsync(dataError, 100, default);
            check(dataError.Saved == 1 && Directory.GetFiles(Path.Combine(config.SpoolDir, "blocked")).Length == 1,
                "영구 데이터 오류 파일은 보존하고 정상 파일 복구 계속");
            check(!Directory.GetFiles(Path.Combine(config.SpoolDir, "pending"), "*.ready").Any(), "정상 복구 파일만 완료 정리");

            await spool.WriteAsync(Rows());
            var ready = Directory.GetFiles(Path.Combine(config.SpoolDir, "pending"), "*.ready").Single();
            File.Move(ready, Path.ChangeExtension(ready, ".tmp"));
            await spool.PrepareAsync(default);
            check(File.Exists(ready), "실행 중 미완료 tmp를 안전하게 재점검");
            await spool.RecoverAsync(new ControlledStore(), 100, default);

            await spool.WriteAsync(Rows());
            var locked = Directory.GetFiles(Path.Combine(config.SpoolDir, "pending"), "*.ready").Single();
            await spool.WriteAsync(Rows());
            var healthy = new ControlledStore();
            using (var fileLock = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                await spool.RecoverAsync(healthy, 100, default);
            check(healthy.Saved == 1 && File.Exists(locked), "파일 IO 장애가 다른 파일 복구를 막지 않음");
            await spool.RecoverAsync(healthy, 100, default);
            spool.RefreshSnapshot();
            check(healthy.Saved == 2, "일시 파일 IO 장애 해제 후 재복구");
            await spool.WriteAsync(Rows());
            await spool.WriteAsync(Rows());
            var first = Directory.GetFiles(Path.Combine(config.SpoolDir, "pending"), "*.ready").Order(StringComparer.Ordinal).First();
            config.RecoveryMaxFiles = 1;
            var fair = new ControlledStore();
            using (var fileLock = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                for (var i = 0; i < 3; i++) await spool.RecoverAsync(fair, 100, default);
                check(fair.Saved == 1, "회차 한도가 작아도 반복 실패 파일이 다른 파일을 굶기지 않음");
            }
            for (var i = 0; i < 2; i++) await spool.RecoverAsync(fair, 100, default);
            config.RecoveryMaxFiles = 100;
            await spool.WriteAsync(rows);
        }
        using (var reopened = new FileSpool(config, NullLogger<FileSpool>.Instance))
        {
            await reopened.PrepareAsync(default);
            var restored = new ControlledStore();
            await reopened.RecoverAsync(restored, 100, default);
            check(restored.Saved == 1, "스풀 객체 종료 후 재오픈하여 미처리 파일 복구");
        }

        config.SpoolDir += "-full";
        config.SpoolMinFreeBytes = long.MaxValue / 2;
        using (var full = new FileSpool(config, NullLogger<FileSpool>.Instance))
        {
            var rejected = false;
            try { await full.WriteAsync(rows); } catch (IOException) { rejected = true; }
            check(rejected && Directory.GetFiles(Path.Combine(config.SpoolDir, "pending")).Length == 0,
                "디스크 여유 기준 미달 시 성공 응답용 파일을 만들지 않음");
        }
        config.SpoolMinFreeBytes = 0;

        foreach (var policy in new[] { "spool", "reject" })
        {
            config.DbFailurePolicy = policy;
            var queue = new IngestionQueue(config);
            using var gate = new AdmissionGate(config);
            var db = new ControlledStore { Failure = new IOException("DB offline") };
            var disk = new ControlledSpool();
            var workerState = new RuntimeState(config);
            using var worker = new BatchWorker(queue, db, disk, config, workerState, new ThrowingLogger<BatchWorker>());
            await worker.StartAsync(default);
            var request = new PendingBatch(rows, (await gate.AcquireAsync(default))!);
            await queue.EnqueueAsync(request, default);
            check(await request.Completion.Task.WaitAsync(TimeSpan.FromSeconds(3)) == (policy == "spool"), policy + " DB 장애 정책");
            check(disk.Calls == (policy == "spool" ? 1 : 0), policy + " 정책의 파일 기록 여부");
            db.Failure = null;
            var next = new PendingBatch(Rows(), (await gate.AcquireAsync(default))!);
            await queue.EnqueueAsync(next, default);
            check(await next.Completion.Task.WaitAsync(TimeSpan.FromSeconds(3)), "진단 로그 출력 예외 이후에도 워커 처리 계속: " + policy);
            await worker.StopAsync(default);
        }

        config.DbFailurePolicy = "spool";
        // 여러 HTTP 요청 중 하나만 데이터 오류여도 정상 요청은 DB에 저장되어야 한다.
        {
            var queue = new IngestionQueue(config);
            using var gate = new AdmissionGate(config);
            var db = new ControlledStore { RejectId = rows[0].EventId };
            var disk = new ControlledSpool();
            using var worker = new BatchWorker(queue, db, disk, config, new RuntimeState(config), NullLogger<BatchWorker>.Instance);
            var bad = new PendingBatch(rows, (await gate.AcquireAsync(default))!);
            var good = new PendingBatch(Rows(), (await gate.AcquireAsync(default))!);
            await queue.EnqueueAsync(bad, default); await queue.EnqueueAsync(good, default);
            await worker.StartAsync(default);
            await Task.WhenAll(bad.Completion.Task, good.Completion.Task).WaitAsync(TimeSpan.FromSeconds(3));
            check(db.Saved == 1 && disk.Calls == 1, "데이터 오류 배치를 요청별로 분리하여 정상 요청 저장");
            await worker.StopAsync(default);
        }

        // db_writers개 워커가 실제로 동시에 저장하고, DB 시도 슬롯이 모자라 정상 DB를 두고 파일로 빠지지 않아야 한다.
        foreach (var writers in new[] { 1, 3 })
        {
            var cfg = new ServerConfig { DbWriters = writers, BatchEvents = 1, FlushMs = 5, SpoolMinFreeBytes = 0 };
            var parallelState = new RuntimeState(cfg);
            var db = new ConcurrencyStore();
            var disk = new ControlledSpool();
            var queue = new IngestionQueue(cfg);
            using var gate = new AdmissionGate(cfg);
            using var worker = new BatchWorker(queue, new ResilientLogStore(db, cfg, parallelState), disk, cfg, parallelState, NullLogger<BatchWorker>.Instance);
            await worker.StartAsync(default);
            var sent = new List<PendingBatch>();
            for (var i = 0; i < 6; i++)
            {
                var p = new PendingBatch(Rows(), (await gate.AcquireAsync(default))!);
                sent.Add(p);
                await queue.EnqueueAsync(p, default);
            }
            for (var i = 0; i < 200 && Volatile.Read(ref db.Current) < writers; i++) await Task.Delay(10);
            await Task.Delay(100);
            check(db.Peak == writers, $"저장 워커 {writers}개가 동시에 DB 저장 (관측 {db.Peak})");
            db.Release.SetResult();
            var results = await Task.WhenAll(sent.Select(p => p.Completion.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            check(results.All(x => x) && db.Saved == 6 && disk.Calls == 0, $"워커 {writers}개: 정상 DB에서는 파일로 빠지지 않고 모두 DB 저장");
            await worker.StopAsync(default);
        }

        // 다음 요청이 목표를 넘기면 현재 배치부터 저장하고, 그 요청은 잃지 않고 다음 배치로 넘긴다.
        {
            var cfg = new ServerConfig { DbWriters = 1, BatchEvents = 2, FlushMs = 5 };
            var db = new ControlledStore();
            var queue = new IngestionQueue(cfg);
            using var gate = new AdmissionGate(cfg);
            using var worker = new BatchWorker(queue, db, new ControlledSpool(), cfg, new RuntimeState(cfg), NullLogger<BatchWorker>.Instance);
            var sent = new List<PendingBatch>();
            foreach (var size in new[] { 1, 2, 1 })
            {
                var p = new PendingBatch(Enumerable.Range(0, size).SelectMany(_ => Rows()).ToArray(), (await gate.AcquireAsync(default))!);
                sent.Add(p);
                await queue.EnqueueAsync(p, default);
            }
            await worker.StartAsync(default);
            var results = await Task.WhenAll(sent.Select(p => p.Completion.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            check(results.All(x => x) && db.Saved == 4 && db.Calls == 3, "목표 초과 요청은 다음 배치로 넘겨 요청을 나누지 않고 모두 저장");
            await worker.StopAsync(default);
        }

        foreach (var invalid in new[] { 0, 33 })
        {
            var rejected = false;
            try { new ServerConfig { JwtSecret = "s", JwtIssuer = "i", JwtAudience = "a", DbWriters = invalid }.Validate(); }
            catch (InvalidOperationException) { rejected = true; }
            check(rejected, $"db_writers={invalid} 거절");
        }

        state.WorkerRunning(true);
        using (state.Begin("spool-write"))
        {
            await Task.Delay(70);
            check(!state.Ready, "저장 작업 지연 시 readiness 실패");
        }
        check(state.Ready, "지연 작업 완료 후 readiness 회복");
    }

    private static StoredLog[] Rows() => [new StoredLog { RequestId = Wire.NewId(), EventId = Wire.NewId(), AppId = 1,
        UserId = 1001, ServerId = "test", Type = "test", Seq = 1, ReceivedAt = DateTimeOffset.UtcNow,
        Payload = JsonSerializer.SerializeToElement(new { test = true }) }];
    private sealed class ControlledStore : ILogStore
    {
        public int Calls, Saved;
        public Exception? Failure;
        public string? RejectId;
        public Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Failure is { } error) throw error;
            if (rows.Any(r => r.EventId == RejectId)) throw new LogDataException("invalid event");
            Interlocked.Add(ref Saved, rows.Count);
            return Task.CompletedTask;
        }
    }
    // 동시에 저장 중인 호출 수를 센다. Release 전까지 모든 호출을 붙잡아 둔다.
    private sealed class ConcurrencyStore : ILogStore
    {
        public int Current, Peak, Saved;
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref Current);
            int seen;
            while ((seen = Volatile.Read(ref Peak)) < now && Interlocked.CompareExchange(ref Peak, now, seen) != seen) { }
            try { await Release.Task; Interlocked.Add(ref Saved, rows.Count); }
            finally { Interlocked.Decrement(ref Current); }
        }
    }
    private sealed class ControlledSpool : ILogSpool
    {
        public int Calls;
        public Task WriteAsync(IReadOnlyList<StoredLog> rows) { Interlocked.Increment(ref Calls); return Task.CompletedTask; }
    }
    private sealed class ThrowingLogger<T> : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
            => throw new IOException("diagnostic sink failed");
    }
}
