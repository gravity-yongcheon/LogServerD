using System.Diagnostics;
using System.Text.Json;

public sealed record LoadOptions(string Target, [property: System.Text.Json.Serialization.JsonPropertyName("app_id")] int AppId, int Users, int Rate, int Concurrency,
    int DurationSeconds, int MaxRequests, int EventsPerRequest, string Example,
    bool Gzip, string Auth, int StopAfterErrors, int DrainSeconds);
public sealed record LoadSample(string RequestId, string UserId, string[] EventIds, int? Status, double ElapsedMs, string? Error, string? FailureKind = null);

// 웹 UI와 별개로 수명을 관리한다. 한 작업만 실행하며 메모리/동시 작업/총 이벤트 수를 제한한다.
public sealed class LoadRunner(Sender sender, DevTokens tokens, ILogger<LoadRunner> logger, LoadSettings settings) : IHostedService, IDisposable
{
    private readonly object sync = new();
    private CancellationTokenSource? cancel;
    // 발생 중단과 진행 중 HTTP 취소는 별도 토큰으로 관리한다.
    private CancellationTokenSource? requests;
    private string requestCancellation = "drain_timeout";
    private Task? running;
    private string? runId;
    private string phase = "idle", reason = "";
    private DateTimeOffset started;
    private LoadOptions? options;
    private readonly List<LoadSample> samples = [];
    private long skipped;
    private long schedulerSkipped;
    private readonly Stopwatch sendingWatch = new();
    private int active, consecutiveErrors;
    private bool disposed;
    private bool stopping;

    public object Start(LoadOptions value)
    {
        sender.ValidateTarget(value.Target);
        settings.Validate(value);
        if (!AppIdentifiers.IsValid(value.AppId) ||
            value.Auth is not ("valid" or "missing" or "invalid") ||
            (value.Example != "mixed" && !LogExamples.All.Any(x => x.Key == value.Example)))
            throw new ArgumentException("앱 ID, 인증 모드 또는 로그 예제를 확인하세요.");
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stopping) throw new InvalidOperationException("테스트 도구가 종료 중입니다.");
            if (running is { IsCompleted: false }) throw new InvalidOperationException("이미 부하 테스트가 실행 중입니다.");
            var jwt = value.Auth == "valid" ? tokens.ReadConfig() : null;
            cancel?.Dispose(); cancel = new CancellationTokenSource();
            requests?.Dispose(); requests = new CancellationTokenSource(); requestCancellation = "drain_timeout";
            runId = Guid.NewGuid().ToString("N"); options = value; started = DateTimeOffset.UtcNow;
            samples.Clear(); active = 0; skipped = 0; consecutiveErrors = 0; phase = "running"; reason = "";
            schedulerSkipped = 0; sendingWatch.Reset();
            running = Run(value, runId, jwt, cancel.Token, requests);
            logger.LogInformation("부하 시작 run_id={RunId} users={Users} rate={Rate} concurrency={Concurrency} duration={Duration}",
                runId, value.Users, value.Rate, value.Concurrency, value.DurationSeconds);
            return new { runId };
        }
    }

    public void Stop() { lock (sync) { if (phase == "running") { reason = "사용자 중지"; cancel!.Cancel(); } } }
    public object Status()
    {
        lock (sync)
        {
            var values = samples.Select(x => x.ElapsedMs).Order().ToArray();
            double Percentile(double p) => values.Length == 0 ? 0 : values[Math.Min(values.Length - 1, (int)Math.Ceiling(values.Length * p) - 1)];
            var seconds = Math.Max(0.001, (phase is "running" or "draining" ? DateTimeOffset.UtcNow - started : elapsed).TotalSeconds);
            return new { runId, phase, reason, options, active, completed = samples.Count, sent = samples.Count + active, skipped,
                schedulerSkipped, sendingSeconds = sendingWatch.Elapsed.TotalSeconds,
                sentRate = (samples.Count + active) / Math.Max(0.001, sendingWatch.Elapsed.TotalSeconds),
                accepted = samples.Count(x => x.Status == StatusCodes.Status202Accepted),
                acceptedEvents = samples.Where(x => x.Status == StatusCodes.Status202Accepted).Sum(x => x.EventIds.Length),
                seconds = phase == "idle" ? 0 : seconds, actualRate = samples.Count / seconds,
                averageMs = values.Length == 0 ? 0 : values.Average(), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
                statuses = samples.GroupBy(x => x.Status?.ToString() ?? x.FailureKind ?? "transport_error").ToDictionary(x => x.Key, x => x.Count()) };
        }
    }
    public object Report() { lock (sync) return new { summary = Status(), requests = samples.ToArray() }; }
    private TimeSpan elapsed;

    private async Task Run(LoadOptions value, string id, DevTokens.JwtConfig? jwt, CancellationToken ct, CancellationTokenSource requestStop)
    {
        // 시작 응답 전에 긴 작업을 수행하지 않는다. Task 목록에는 동시 실행 개수만 보관한다.
        await Task.Yield();
        var tasks = new List<Task>(); var watch = Stopwatch.StartNew();
        try
        {
            var userBase = checked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000);
            var userIds = Enumerable.Range(0, value.Users).Select(i => (userBase + i).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var expires = DateTimeOffset.UtcNow.AddSeconds((long)value.DurationSeconds + value.DrainSeconds + 300).ToUnixTimeSeconds();
            var credentials = userIds.Select(u => jwt is not null ? DevTokens.Sign(jwt, new(u, value.AppId), expires) : value.Auth == "invalid" ? "invalid.jwt.token" : "").ToArray();
            var count = 0;
            var pacer = new LoadPacer(value.Rate, settings.CatchUpWindowMs);
            // 토큰 준비 시간과 종료 응답 대기를 실제 전송 시간에서 제외합니다.
            lock (sync) sendingWatch.Start();
            while (!ct.IsCancellationRequested && count < value.MaxRequests && sendingWatch.Elapsed.TotalSeconds < value.DurationSeconds)
            {
                var tick = pacer.Take(sendingWatch.Elapsed);
                lock (sync) schedulerSkipped += tick.Missed;
                for (var slot = 0; slot < tick.Due && count < value.MaxRequests; slot++)
                {
                    if (ct.IsCancellationRequested || sendingWatch.Elapsed.TotalSeconds >= value.DurationSeconds) break;
                    tasks.RemoveAll(t => t.IsCompleted);
                    if (tasks.Count >= value.Concurrency)
                    {
                        // 동시 요청 제한으로 놓친 기회는 나중에 재전송하지 않습니다.
                        lock (sync) skipped += tick.Due - slot;
                        break;
                    }
                    var user = count % userIds.Length;
                    tasks.Add(SendOne(value, id, userIds[user], credentials[user], requestStop.Token)); count++;
                }
                if (count < value.MaxRequests && !ct.IsCancellationRequested)
                    await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
            }
            lock (sync) if (reason.Length == 0) reason = count >= value.MaxRequests ? "최대 요청 수 도달" : "시간 제한";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { lock (sync) if (reason.Length == 0) reason = "시간 제한"; }
        catch (Exception ex) { TestDiagnostics.Failure(logger, ex, "load_scheduler", id); lock (sync) reason = "부하 발생기 내부 오류"; cancel!.Cancel(); }
        finally
        {
            // 신규 전송은 끝났지만 이미 전송한 요청은 유예 시간까지 정상 응답을 기다린다.
            lock (sync) { sendingWatch.Stop(); phase = "draining"; }
            logger.LogInformation("부하 전송 종료; 응답 대기 run_id={RunId} reason={Reason} grace_seconds={Grace}", id, reason, value.DrainSeconds);
            requestStop.CancelAfter(TimeSpan.FromSeconds(value.DrainSeconds));
            await Task.WhenAll(tasks);
            lock (sync) { elapsed = watch.Elapsed; phase = "finished"; }
            logger.LogInformation("부하 종료 run_id={RunId} reason={Reason} completed={Completed} elapsed_ms={ElapsedMs} sending_ms={SendingMs} concurrency_skipped={ConcurrencySkipped} scheduler_skipped={SchedulerSkipped}",
                id, reason, samples.Count, watch.Elapsed.TotalMilliseconds, sendingWatch.Elapsed.TotalMilliseconds, skipped, schedulerSkipped);
        }
    }

    private async Task SendOne(LoadOptions value, string id, string user, string token, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var ids = Enumerable.Range(0, value.EventsPerRequest).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var watch = Stopwatch.StartNew();
        lock (sync) active++;
        LoadSample sample;
        try
        {
            var body = JsonSerializer.Serialize(LogExamples.Request(value.Example, value.AppId, requestId, ids, user, id));
            var result = await sender.Send(new(value.Target, token, body, value.Gzip), ct, concurrent: true);
            var kind = result.FailureKind;
            if (kind == "cancelled" && ct.IsCancellationRequested) { lock (sync) kind = requestCancellation; }
            var error = kind == "drain_timeout" ? "종료 유예 시간 초과. 서버 저장 여부는 별도 확인하세요."
                : kind == "shutdown_cancelled" ? "테스트 도구 종료로 요청 취소. 서버 저장 여부는 별도 확인하세요." : result.Error;
            sample = new(requestId, user, ids, result.Status, result.ElapsedMs, error, kind);
        }
        catch (Exception ex)
        {
            TestDiagnostics.Failure(logger, ex, "load_request", requestId);
            sample = new(requestId, user, ids, null, watch.Elapsed.TotalMilliseconds, "발생기 요청 오류 또는 취소");
        }
        lock (sync)
        {
            active--; samples.Add(sample);
            if (sample.FailureKind is "drain_timeout" or "shutdown_cancelled")
                logger.LogInformation("부하 종료 미확인 요청 run_id={RunId} request_id={RequestId} kind={Kind}", id, requestId, sample.FailureKind);
            else if (sample.Status != StatusCodes.Status202Accepted)
                logger.LogWarning("부하 요청 실패 run_id={RunId} request_id={RequestId} status={Status} detail={Detail}",
                    id, requestId, sample.Status, sample.Error);
            consecutiveErrors = sample.Status == StatusCodes.Status202Accepted ? 0 : consecutiveErrors + 1;
            if (consecutiveErrors >= value.StopAfterErrors && phase == "running" && !cancel!.IsCancellationRequested)
            { reason = "연속 오류 한도 도달"; cancel!.Cancel(); }
        }
    }
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken ct)
    {
        Task? task; lock (sync) { stopping = true; if (phase == "running") reason = "테스트 도구 종료"; cancel?.Cancel(); task = running; }
        using var registration = ct.Register(() =>
        {
            lock (sync) { if (!disposed) { requestCancellation = "shutdown_cancelled"; requests?.Cancel(); } }
        });
        // 호스트 제한은 HTTP 취소를 유발하지만 작업 정리가 끝나기 전 자원을 해제하지 않는다.
        if (task is not null) await task;
    }
    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            stopping = true; requestCancellation = "shutdown_cancelled";
            cancel?.Cancel(); requests?.Cancel();
            // Dispose가 먼저 호출되어도 Run의 finally가 토큰을 사용할 수 있게 수명을 연장한다.
            var sendStop = cancel; var requestStop = requests;
            if (running is { IsCompleted: false } task)
                _ = task.ContinueWith(t =>
                {
                    _ = t.Exception;
                    sendStop?.Dispose(); requestStop?.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else { sendStop?.Dispose(); requestStop?.Dispose(); }
        }
    }
}
