using System.Collections.Concurrent;
using MySqlConnector;

namespace LogServerD;

public static class FailureHandling
{
    // 메모리 고갈 등 프로세스 수준의 치명적 오류를 무조건 삼키지는 않는다.
    public static bool Recoverable(Exception ex) => ex is not OutOfMemoryException and not AccessViolationException;
    public static bool IsDataError(Exception ex) => ex is LogDataException ||
        ex is MySqlException { Number: 1048 or 1264 or 1292 or 1366 or 1406 or 3140 };

    // 진단 로그 출력 실패 때문에 실제 로그 저장/복구가 중단되지 않도록 분리한다.
    public static void Report(ILogger logger, RuntimeState state, Exception ex, string message)
    {
        try { logger.LogWarning(ex, "{StorageMessage}", message); }
        catch (Exception loggingError) when (Recoverable(loggingError)) { state.LoggingFailed(); }
    }
}

public sealed class LogDataException(string message) : Exception(message);
public sealed class StorageUnavailableException : Exception
{
    public StorageUnavailableException() : base("DB 재시도 대기 중입니다.") { }
}

public sealed class RuntimeState(ServerConfig config)
{
    private readonly ConcurrentDictionary<Guid, (string Kind, long Started)> active = new();
    private long dbFailures, spoolFailures, loggingFailures, workerFailures, dbSuccess, spoolSuccess;
    private int workerRunning, anonymousWorkerRunning;
    private int stopping;
    public bool IsStopping => Volatile.Read(ref stopping) != 0;
    public void BeginShutdown() => Volatile.Write(ref stopping, 1);
    private int detachedDbOperations;
    private long lateDbCompletions, lateDbFailures;
    private long circuitUntil;
    private long lastDbDurationMs;
    private SpoolSnapshot snapshot = new(0, 0, 0, 0, 0, null, null, null);
    private SpoolSnapshot anonymousSnapshot = new(0, 0, 0, 0, 0, null, null, null);
    public IDisposable Begin(string kind)
    {
        var id = Guid.NewGuid(); active[id] = (kind, Environment.TickCount64);
        return new Operation(() => active.TryRemove(id, out _));
    }
    private sealed class Operation(Action finish) : IDisposable
    {
        private Action? complete = finish;
        public void Dispose() => Interlocked.Exchange(ref complete, null)?.Invoke();
    }
    // 경로마다 배치 워커가 따로 돈다. 익명 워커 상태가 로그인 경로의 readiness를 바꾸지 않게 분리한다.
    public void WorkerRunning(bool running, LogKind kind = LogKind.Main)
    {
        if (kind == LogKind.Anonymous) Volatile.Write(ref anonymousWorkerRunning, running ? 1 : 0);
        else Volatile.Write(ref workerRunning, running ? 1 : 0);
    }
    public void WorkerFailed() => Interlocked.Increment(ref workerFailures);
    public void LoggingFailed() => Interlocked.Increment(ref loggingFailures);
    public void DbFailed() => Interlocked.Increment(ref dbFailures);
    public void DbSaved() => Interlocked.Exchange(ref dbSuccess, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public void DbDuration(long elapsed) => Interlocked.Exchange(ref lastDbDurationMs, elapsed);
    public void SpoolFailed() => Interlocked.Increment(ref spoolFailures);
    public void SpoolSaved() => Interlocked.Exchange(ref spoolSuccess, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public void Circuit(long until) => Interlocked.Exchange(ref circuitUntil, until);
    public void SetSpool(SpoolSnapshot value, LogKind kind = LogKind.Main)
    {
        if (kind == LogKind.Anonymous) Volatile.Write(ref anonymousSnapshot, value);
        else Volatile.Write(ref snapshot, value);
    }
    public void DbDetached() => Interlocked.Increment(ref detachedDbOperations);
    public void DbLateFinished(bool failed)
    {
        if (failed) Interlocked.Increment(ref lateDbFailures);
        Interlocked.Increment(ref lateDbCompletions);
        Interlocked.Decrement(ref detachedDbOperations);
    }
    public bool Stalled => active.Values.Any(x => Environment.TickCount64 - x.Started >= config.StorageStallMs);
    public bool HasDetachedDbOperations => Volatile.Read(ref detachedDbOperations) > 0;
    public bool StorageUnavailable => Stalled || (config.DbFailurePolicy == "reject" &&
        (Environment.TickCount64 < Interlocked.Read(ref circuitUntil) || Volatile.Read(ref detachedDbOperations) >= 2));
    public bool Ready => !IsStopping && Volatile.Read(ref workerRunning) == 1 && !StorageUnavailable;
    // 익명 경로 수신 가능 여부. /readyz는 로그인 경로(Ready)만 본다.
    public bool AnonymousReady => !IsStopping && Volatile.Read(ref anonymousWorkerRunning) == 1 && !StorageUnavailable;
    public object Describe(int queueCount, int activeRequests = 0, int waitingRequests = 0, AnonymousStatus? anonymous = null) => new
    {
        serverId = config.ServerId,
        ready = Ready,
        stopping = IsStopping,
        batchWorkerRunning = Volatile.Read(ref workerRunning) == 1,
        queueCount,
        activeRequests,
        waitingRequests,
        lastDbDurationMs = Interlocked.Read(ref lastDbDurationMs),
        dbCircuitOpen = Environment.TickCount64 < Interlocked.Read(ref circuitUntil),
        lastDbSuccessUnixMs = Interlocked.Read(ref dbSuccess),
        lastSpoolSuccessUnixMs = Interlocked.Read(ref spoolSuccess),
        dbFailures = Interlocked.Read(ref dbFailures),
        spoolFailures = Interlocked.Read(ref spoolFailures),
        workerFailures = Interlocked.Read(ref workerFailures),
        diagnosticLoggingFailures = Interlocked.Read(ref loggingFailures),
        detachedDbOperations = Volatile.Read(ref detachedDbOperations),
        lateDbCompletions = Interlocked.Read(ref lateDbCompletions),
        lateDbFailures = Interlocked.Read(ref lateDbFailures),
        activeOperations = active.Values.Select(x => new { kind = x.Kind, elapsedMs = Environment.TickCount64 - x.Started }).ToArray(),
        spool = Volatile.Read(ref snapshot),
        anonymous = anonymous is null ? null : new
        {
            ready = AnonymousReady,
            batchWorkerRunning = Volatile.Read(ref anonymousWorkerRunning) == 1,
            queueCount = anonymous.QueueCount,
            activeRequests = anonymous.ActiveRequests,
            waitingRequests = anonymous.WaitingRequests,
            tenantsLoadedAt = anonymous.TenantsLoadedAt,
            enabledTenants = anonymous.EnabledTenants,
            spool = Volatile.Read(ref anonymousSnapshot)
        }
    };
}

// 운영 상태 API에 싣는 익명 경로 요약. 테넌트 목록이 한 번도 안 읽혔으면 TenantsLoadedAt이 null이다.
public sealed record AnonymousStatus(int QueueCount, int ActiveRequests, int WaitingRequests, DateTimeOffset? TenantsLoadedAt, int EnabledTenants);

public sealed record SpoolSnapshot(long PendingFiles, long PendingBytes, long TemporaryFiles,
    long CorruptFiles, long BlockedFiles, DateTimeOffset? OldestPendingAt, long? DiskFreeBytes, DateTimeOffset? SampledAt);

// 신규 저장/복구가 같은 차단 상태를 공유하여 DB 장애 중 배치마다 타임아웃을 기다리지 않는다.
public sealed class ResilientLogStore(ILogStore inner, ServerConfig config, RuntimeState state) : ILogStore
{
    private readonly object sync = new();
    // 동시 DB 시도 상한. 저장 워커 db_writers개와 복구 1개가 공유한다.
    // 시간 초과한 작업도 실제로 끝날 때까지 슬롯을 쥐므로 DB가 멈춰도 이 수를 넘는 작업은 만들지 않는다.
    private readonly SemaphoreSlim attempts = new(config.DbWriters + 1, config.DbWriters + 1);
    // 끝나지 않은(격리된) DB 작업이 이만큼 남아 있으면 새 시도를 하지 않는다. 재확인 시도마다 멈춘 연결이 늘지 않게 한다.
    private const int MaxDetached = 2;
    private int detached;
    private long retryAt, generation;
    private bool probe;
    public async Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
    {
        long version;
        lock (sync)
        {
            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 < retryAt || probe || detached >= MaxDetached) throw new StorageUnavailableException();
            if (!attempts.Wait(0)) throw new StorageUnavailableException();
            if (retryAt != 0) probe = true;
            version = generation;
        }
        using var operation = state.Begin("database");
        var started = Environment.TickCount64;
        CancellationTokenSource? deadline = null;
        Task? actual = null;
        try
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(config.DbTimeoutMs);
            var token = deadline.Token;
            // 동기 구간에서 멈춘 저장 구현도 호출 워커를 묶지 않도록 별도 실행한다.
            actual = Task.Run(async () =>
            {
                try { await inner.SaveAsync(rows, token); }
                finally { attempts.Release(); }
            });
            await actual.WaitAsync(TimeSpan.FromMilliseconds(config.DbTimeoutMs), ct);
            state.DbSaved();
            lock (sync)
            {
                if (generation == version) { retryAt = 0; probe = false; state.Circuit(0); }
            }
        }
        catch (Exception ex) when (FailureHandling.Recoverable(ex))
        {
            state.DbFailed();
            lock (sync)
            {
                if (!FailureHandling.IsDataError(ex))
                {
                    generation++; retryAt = Environment.TickCount64 + config.DbRetrySeconds * 1000L;
                    state.Circuit(retryAt);
                }
                // 오래된 시도의 데이터 오류가 새 재확인 시도의 소유권을 해제하지 않게 한다.
                if (!FailureHandling.IsDataError(ex) || generation == version) probe = false;
            }
            throw;
        }
        finally
        {
            state.DbDuration(Environment.TickCount64 - started);
            if (actual is null) { attempts.Release(); deadline?.Dispose(); }
            else if (actual.IsCompleted) { _ = actual.Exception; deadline?.Dispose(); }
            else
            {
                lock (sync) detached++;
                state.DbDetached();
                _ = ObserveLateAsync(actual, deadline!);
            }
        }
    }

    // 대기 시간 초과 후에도 원래 작업의 종료를 관찰한다. 슬롯/토큰은 실제 종료 전까지 유지한다.
    // 늦은 커밋과 파일 재전송이 중복될 수 있으므로 이 완료만으로 새 회로 상태를 초기화하지 않는다.
    private async Task ObserveLateAsync(Task actual, CancellationTokenSource deadline)
    {
        var failed = false;
        try { await actual; }
        catch (Exception ex) when (FailureHandling.Recoverable(ex)) { failed = true; }
        finally
        {
            deadline.Dispose();
            lock (sync) detached--;
            state.DbLateFinished(failed);
        }
    }
}

public sealed class StorageWatchdog(RuntimeState state, ServerConfig config, ILogger<StorageWatchdog> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.MonitorSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                if (state.Stalled || state.HasDetachedDbOperations) FailureHandling.Report(logger, state, new TimeoutException("저장 작업 지연"),
                    "저장 지연 또는 종료되지 않은 DB 작업이 있습니다. /readyz 및 보호된 /ops/status를 확인하세요. 진행 중인 파일 쓰기는 강제 중단하지 않습니다.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
