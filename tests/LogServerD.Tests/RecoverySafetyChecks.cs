using System.Text.Json;
using LogServerD;
using Microsoft.Extensions.Logging.Abstractions;

static class RecoverySafetyChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var cfg = new ServerConfig { JwtSecret = "test", JwtIssuer = "test", JwtAudience = "test", RecoverySeconds = int.MaxValue };
        var rejected = false;
        try { cfg.Validate(); } catch (InvalidOperationException) { rejected = true; }
        check(rejected, "타이머 상한 초과 복구 주기는 워커 시작 전 설정 검증에서 거절");
        cfg.RecoverySeconds = 3600; cfg.Validate();
        check(true, "허용 복구 주기 상한 검증 통과");
        await LargeSpool(check);
        foreach (var policy in new[] { "spool", "reject" }) await StuckDatabase(policy, check);
        await SynchronousHang(check);
    }

    private static StoredLog Row(string requestId, ulong seq, JsonElement payload) => new()
    {
        RequestId = requestId,
        EventId = Wire.NewId(),
        AppId = 1,
        UserId = 1001,
        ServerId = "test",
        Seq = seq,
        Type = "test",
        ReceivedAt = DateTimeOffset.UtcNow,
        Payload = payload.Clone()
    };

    private static async Task LargeSpool(Action<bool, string> check)
    {
        var cfg = new ServerConfig
        {
            SpoolMinFreeBytes = 0,
            BatchEvents = 3000,
            SpoolDir = Path.Combine(Path.GetTempPath(), "LogServerD-large-" + Wire.NewId())
        };
        using var payload = JsonDocument.Parse("{\"x\":\"" + new string('\u00e9', 8100) + "\"}");
        // 요청 본문 기본 제한 안에 드는 10개씩 묶어 총 3000개를 만든다. 직렬화 후 약 140MiB이다.
        var rows = Enumerable.Range(0, 300).SelectMany(i =>
        {
            var id = Wire.NewId();
            return Enumerable.Range(0, 10).Select(_ => Row(id, (ulong)i, payload.RootElement));
        }).ToArray();
        using var spool = new FileSpool(cfg, NullLogger<FileSpool>.Instance);
        var pending = Path.Combine(cfg.SpoolDir, "pending");
        try
        {
            await spool.WriteAsync(rows);
            var files = Directory.GetFiles(pending, "*.ready");
            check(files.Length > 1 && files.All(f => new FileInfo(f).Length <= FileSpool.MaxFileBytes),
                "유니코드 최대 배치를 읽기 한도 이내 파일들로 분할");
            var expected = rows.Select(r => r.EventId).ToHashSet();
            var actual = new HashSet<string>(); var requests = new HashSet<string>(); var intact = true;
            foreach (var file in files)
            {
                var restored = await FileSpool.ReadAsync(file);
                foreach (var row in restored) actual.Add(row.EventId);
                foreach (var group in restored.GroupBy(r => r.RequestId)) intact &= group.Count() == 10 && requests.Add(group.Key);
            }
            check(expected.SetEquals(actual) && intact && requests.Count == 300, "분할 파일 재읽기: 모든 이벤트 보존 및 요청 단위 분리 금지");
            var db = new CounterStore();
            await spool.RecoverAsync(db, 5000, default);
            check(db.Saved == 3000 && !Directory.EnumerateFiles(pending).Any() && !Directory.EnumerateFiles(Path.Combine(cfg.SpoolDir, "corrupt")).Any(),
                "대용량 파일 전체 자동 복구 성공 및 손상 오분류 없음");
        }
        finally
        {
            // 테스트가 생성한 고유 pending의 큰 파일만 정리한다. 실제 운영 스풀은 사용하지 않는다.
            foreach (var file in Directory.EnumerateFiles(pending)) File.Delete(file);
        }
    }

    private static async Task StuckDatabase(string policy, Action<bool, string> check)
    {
        var cfg = new ServerConfig
        {
            DbFailurePolicy = policy,
            DbTimeoutMs = 100,
            DbRetrySeconds = 1,
            StorageStallMs = 1000,
            FlushMs = 5,
            BatchEvents = 1
        };
        var state = new RuntimeState(cfg); var db = new IgnoringCancellationStore();
        var store = new ResilientLogStore(db, cfg, state); var disk = new CounterSpool();
        var queue = new IngestionQueue(cfg); using var gate = new AdmissionGate(cfg);
        using var worker = new BatchWorker(queue, store, disk, cfg, state, NullLogger<BatchWorker>.Instance);
        await worker.StartAsync(default);
        async Task<bool> Send()
        {
            var row = Row(Wire.NewId(), 1, JsonSerializer.SerializeToElement(new { test = true }));
            var pending = new PendingBatch([row], (await gate.AcquireAsync(default))!);
            await queue.EnqueueAsync(pending, default);
            return await pending.Completion.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        try
        {
            check(await Send() == (policy == "spool"), policy + ": 취소 무시 DB 작업도 대기 제한 후 실패 정책 적용");
            await Task.Delay(1100);
            check(await Send() == (policy == "spool"), policy + ": 추가 DB 시도 역시 제한 시간 내 워커 반환");
            await Task.Delay(1100);
            for (var i = 0; i < 4; i++) await Send();
            check(db.Calls == 2 && state.HasDetachedDbOperations, policy + ": 끝나지 않는 DB 작업을 최대 2개로 제한");
            check(state.Ready == (policy == "spool") && (policy != "spool" || disk.Calls == 6), policy + ": 격리 작업과 무관하게 파일 보관 또는 수신 제한 유지");
            db.FailLate = true; db.Release.TrySetResult();
            for (var i = 0; i < 100 && state.HasDetachedDbOperations; i++) await Task.Delay(10);
            var status = JsonSerializer.SerializeToElement(state.Describe(0), Wire.Json);
            check(!state.HasDetachedDbOperations && status.GetProperty("lateDbFailures").GetInt64() == 2,
                policy + ": 늦은 예외 관찰 및 격리 작업 자원 반환");
            db.FailLate = false;
            check(await Send() && db.Saved == 1, policy + ": 장애 작업 종료 후 같은 워커에서 정상 DB 저장 재개");
        }
        finally { db.Release.TrySetResult(); await worker.StopAsync(default); }
    }

    private static async Task SynchronousHang(Action<bool, string> check)
    {
        var cfg = new ServerConfig { DbTimeoutMs = 100, DbRetrySeconds = 1 };
        var state = new RuntimeState(cfg);
        using var db = new BlockingStore();
        var store = new ResilientLogStore(db, cfg, state);
        var timedOut = false;
        try
        {
            await store.SaveAsync([Row(Wire.NewId(), 1, JsonSerializer.SerializeToElement(new { test = true }))], default)
                .WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException) { timedOut = true; }
        finally { db.Release.Set(); }
        for (var i = 0; i < 100 && state.HasDetachedDbOperations; i++) await Task.Delay(10);
        var status = JsonSerializer.SerializeToElement(state.Describe(0), Wire.Json);
        check(timedOut && db.Calls == 1, "DB 구현의 동기 정지도 호출 워커의 대기를 끝냄");
        check(!state.HasDetachedDbOperations && status.GetProperty("lateDbCompletions").GetInt64() == 1 &&
            status.GetProperty("lateDbFailures").GetInt64() == 0, "늦게 성공한 DB 작업도 관찰 후 자원 반환");
    }

    private sealed class BlockingStore : ILogStore, IDisposable
    {
        public int Calls;
        public ManualResetEventSlim Release = new(false);
        public Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Release.Wait(); // 비동기 Task를 반환하기 전 멈춘 구현도 격리되는지 검사한다.
            return Task.CompletedTask;
        }
        public void Dispose() => Release.Dispose();
    }
    private sealed class CounterStore : ILogStore
    {
        public int Saved;
        public Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct) { Interlocked.Add(ref Saved, rows.Count); return Task.CompletedTask; }
    }
    private sealed class CounterSpool : ILogSpool
    {
        public int Calls;
        public Task WriteAsync(IReadOnlyList<StoredLog> rows) { Interlocked.Increment(ref Calls); return Task.CompletedTask; }
    }
    private sealed class IgnoringCancellationStore : ILogStore
    {
        public int Calls, Saved;
        public bool FailLate;
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task; // 장애 주입: DB가 취소를 무시하고 뒤늦게 실패하는 상황.
            if (FailLate) throw new IOException("late database failure");
            Interlocked.Add(ref Saved, rows.Count);
        }
    }
}
