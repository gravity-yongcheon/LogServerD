using System.Threading.Channels;

namespace LogServerD;

public sealed class AdmissionGate(ServerConfig config) : IDisposable
{
    private readonly SemaphoreSlim slots = new(config.Inflight, config.Inflight);
    private int waiters;
    public int ActiveRequests => config.Inflight - slots.CurrentCount;
    public int WaitingRequests => Volatile.Read(ref waiters);

    // 실행 슬롯과 대기열을 따로 제한한다. 대기 가능한 요청은 지정 시간만큼 기다린다.
    public async Task<Lease?> AcquireAsync(CancellationToken ct)
    {
        if (await slots.WaitAsync(0, ct)) return new Lease(slots);
        if (Interlocked.Increment(ref waiters) > config.Waiters)
        { Interlocked.Decrement(ref waiters); return null; }
        try { return await slots.WaitAsync(config.AcquireMs, ct) ? new Lease(slots) : null; }
        finally { Interlocked.Decrement(ref waiters); }
    }
    public sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? owner = semaphore;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }
    public void Dispose() => slots.Dispose();
}

public sealed class PendingBatch(StoredLog[] rows, AdmissionGate.Lease lease)
{
    public StoredLog[] Rows { get; } = rows;
    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Finish(bool persisted)
    {
        lease.Dispose();
        Completion.TrySetResult(persisted);
    }
}

public sealed class IngestionQueue(ServerConfig config)
{
    // 큐에 든 요청은 모두 실행 슬롯을 쥐고 있으므로 큐 길이는 inflight를 넘지 않는다. 용량을 inflight로 맞춘다.
    // 저장 워커(db_writers개)가 같은 큐를 함께 읽는다.
    private readonly Channel<PendingBatch> channel = Channel.CreateBounded<PendingBatch>(new BoundedChannelOptions(config.Inflight)
    { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
    public ChannelReader<PendingBatch> Reader => channel.Reader;
    public int Count => channel.Reader.Count;
    public void Complete() => channel.Writer.TryComplete();

    // 성공 반환 후에는 워커가 슬롯과 데이터를 소유한다. HTTP 취소는 저장을 취소하지 않는다.
    public async Task<bool> EnqueueAsync(PendingBatch batch, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(config.AcquireMs);
        try { await channel.Writer.WriteAsync(batch, timeout.Token); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (ChannelClosedException) { return false; }
    }
}

// 경로(로그인·익명)마다 인스턴스를 따로 띄운다. 큐·저장소·스풀은 같은 경로의 것만 넘긴다.
public sealed class BatchWorker(IngestionQueue queue, ILogStore store, ILogSpool spool,
    ServerConfig config, RuntimeState state, ILogger<BatchWorker> logger, LogKind kind = LogKind.Main) : BackgroundService
{
    // 호스트의 HTTP 종료 제한이 지나도 저장 중인 자원을 먼저 해제하지 않는다.
    // OS 강제 종료는 막을 수 없으므로 배포 환경도 충분한 종료 유예를 제공해야 한다.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        state.BeginShutdown();
        queue.Complete();
        await base.StopAsync(CancellationToken.None);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 종료 시 writer를 닫고 남아 있는 요청을 끝까지 처리한다. DB 시도에는 별도 시간 제한을 적용한다.
        using var registration = stoppingToken.Register(queue.Complete);
        state.WorkerRunning(true, kind);
        try
        {
            // 저장 루프 db_writers개가 같은 큐를 읽어 각자 배치를 만들고 각자 DB 연결로 저장한다.
            // 큐 전체의 저장 순서는 보장하지 않는다(README의 seq·순서 설명 참고).
            await Task.WhenAll(Enumerable.Range(0, config.DbWriters).Select(_ => Task.Run(WriteLoopAsync)));
        }
        finally
        {
            state.WorkerRunning(false, kind);
            queue.Complete();
            while (queue.Reader.TryRead(out var item)) item.Finish(false);
        }
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<PendingBatch>();
        // 현재 배치에 넣으면 목표를 넘는 요청. 다른 루프가 가져가지 않도록 이 루프가 들고 있다가 다음 배치 첫 요청으로 쓴다.
        PendingBatch? carry = null;
        try
        {
            while (carry is not null || await queue.Reader.WaitToReadAsync())
            {
                batch.Clear();
                try
                {
                    var events = 0;
                    if (carry is not null) { batch.Add(carry); events = carry.Rows.Length; carry = null; }
                    using var window = new CancellationTokenSource(config.FlushMs);
                    while (events < config.BatchEvents)
                    {
                        while (events < config.BatchEvents && queue.Reader.TryRead(out var item))
                        {
                            // 요청 하나는 분리하지 않는다. 다음 요청이 목표를 넘기면 현재 배치부터 저장한다.
                            if (events > 0 && events + item.Rows.Length > config.BatchEvents) { carry = item; break; }
                            batch.Add(item);
                            events += item.Rows.Length;
                        }
                        if (carry is not null || events >= config.BatchEvents || state.IsStopping) break;
                        try { if (!await queue.Reader.WaitToReadAsync(window.Token)) break; }
                        catch (OperationCanceledException) { break; }
                    }
                    if (batch.Count > 0) await PersistAsync(batch);
                    batch.Clear();
                }
                catch (Exception ex) when (FailureHandling.Recoverable(ex))
                {
                    state.WorkerFailed();
                    FailureHandling.Report(logger, state, ex, "배치 처리 예외; 현재 요청을 실패 처리하고 다음 요청을 계속합니다.");
                    foreach (var item in batch) item.Finish(false);
                    batch.Clear();
                    await Task.Delay(100);
                }
            }
        }
        finally
        {
            foreach (var item in batch) item.Finish(false);
            carry?.Finish(false);
        }
    }

    private async Task PersistAsync(List<PendingBatch> batch)
    {
        var rows = batch.SelectMany(x => x.Rows).ToArray();
        try
        {
            // 종료 시 spool 정책은 DB 재시도를 생략하고 남은 큐를 영속 파일로 보존한다.
            // 이미 시작한 DB 작업은 기존 타임아웃/실패 정책에 따라 마무리한다.
            if (state.IsStopping && config.DbFailurePolicy == "spool")
            {
                using var operation = state.Begin("shutdown-spool-write");
                await spool.WriteAsync(rows);
                state.SpoolSaved();
                foreach (var item in batch) item.Finish(true);
                return;
            }
            using var timeout = new CancellationTokenSource(config.DbTimeoutMs);
            await store.SaveAsync(rows, timeout.Token);
            foreach (var item in batch) item.Finish(true);
        }
        catch (Exception ex) when (FailureHandling.Recoverable(ex))
        {
            // 데이터 오류가 여러 요청을 묶은 트랜잭션을 실패시킨 경우 요청별로 재시도한다.
            // 한 HTTP 요청의 원자성은 유지하고 정상 요청까지 같이 격리되는 것을 막는다.
            if (FailureHandling.IsDataError(ex) && batch.Count > 1)
            {
                foreach (var item in batch) await PersistAsync([item]);
                return;
            }
            if (ex is not StorageUnavailableException)
                FailureHandling.Report(logger, state, ex, "DB 저장 실패; 설정된 실패 정책을 적용합니다.");
            var success = false;
            if (config.DbFailurePolicy == "spool")
            {
                try
                {
                    using var operation = state.Begin("spool-write");
                    await spool.WriteAsync(rows);
                    state.SpoolSaved();
                    success = true;
                }
                catch (Exception fileError) when (FailureHandling.Recoverable(fileError))
                {
                    state.SpoolFailed();
                    FailureHandling.Report(logger, state, fileError, "파일 저장 실패; 클라이언트에 503을 반환합니다.");
                }
            }
            foreach (var item in batch) item.Finish(success);
        }
    }
}

public sealed class RecoveryWorker(FileSpool spool, ILogStore store, ServerConfig config,
    RuntimeState state, ILogger<RecoveryWorker> logger) : BackgroundService
{
    // 복구/유지보수가 파일을 사용하는 도중 .lock 및 세마포어를 해제하지 않는다.
    public override Task StopAsync(CancellationToken cancellationToken) => base.StopAsync(CancellationToken.None);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(config.RecoverySeconds));
        try
        {
            do
            {
                try
                {
                    await spool.PrepareAsync(stoppingToken);
                    await spool.RecoverAsync(store, config.DbTimeoutMs, stoppingToken);
                    spool.RefreshSnapshot();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (FailureHandling.Recoverable(ex)) { FailureHandling.Report(logger, state, ex, "스풀 복구 보류; 다음 주기에 재시도합니다."); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
