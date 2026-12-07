using System.IO.Compression;
using System.Text.Json;

namespace LogServerD;

public static class LogApi
{
    public static void MapLogEndpoints(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/readyz", (RuntimeState state) => Results.Json(new { status = state.Ready ? "ready" : "unavailable" }, statusCode: state.Ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/ops/status", (HttpContext context, ServerConfig config, RuntimeState state, IngestionQueue queue, AdmissionGate gate,
            AnonymousPipeline anonymous, AnonymousTenantDirectory tenants) =>
        {
            if (string.IsNullOrEmpty(config.OpsToken)) return Results.NotFound();
            var provided = context.Request.Headers["X-Ops-Token"].ToString();
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(provided)),
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(config.OpsToken)))) return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(state.Describe(queue.Count, gate.ActiveRequests, gate.WaitingRequests,
                new AnonymousStatus(anonymous.Queue.Count, anonymous.Gate.ActiveRequests, anonymous.Gate.WaitingRequests, tenants.LoadedAt, tenants.EnabledTenants)));
        });
        app.MapPost("/v1/logs", HandleAsync);
        app.MapPost("/v1/logs/anonymous", HandleAnonymousAsync);
    }

    public static async Task<IResult> HandleAsync(HttpContext context, ServerConfig config, AdmissionGate gate,
        TokenVerifier verifier, IdentityResolver resolver, UserRateLimiter limiter, RecordFactory factory, IngestionQueue queue, RuntimeState state)
    {
        AdmissionGate.Lease? lease = null;
        var transferred = false;
        try
        {
            if (!state.Ready) return state.StorageUnavailable ? StorageFailed(context) : Busy(context);
            lease = await gate.AcquireAsync(context.RequestAborted);
            if (lease is null) return Busy(context);
            var token = verifier.Verify(context.Request.Headers.Authorization.ToString());
            // 공개 식별자(app_key, external_user_id)는 게임 DB에서 내부 키로 바꾼다. 없는 테넌트·유저는 401이다.
            LogIdentity? identity;
            try { identity = token is null ? null : await resolver.ResolveAsync(token, context.RequestAborted); }
            catch (IdentityLookupException) { return IdentityUnavailable(context); }
            if (token is null || identity is null) { context.Response.Headers.WWWAuthenticate = "Bearer"; return Results.Unauthorized(); }
            if (!limiter.Allow(identity)) return TooManyRequests(context, config.RatePerSecond);
            var (rejected, bytes) = await ReadJsonBodyAsync(context, config.MaxBodyBytes);
            if (rejected is not null) return rejected;
            var request = JsonSerializer.Deserialize<LogRequest>(bytes, Wire.Json);
            if (request is null) return Results.BadRequest(new { error = "빈 요청" });
            var error = request.Validate(config);
            if (error is not null) return Results.BadRequest(new { error });
            // 본문 appId(숫자는 십진 문자열로 변환됨)와 토큰 app_id를 문자열로 비교한다.
            // 구형 SDK 7 + 구형 토큰 7, 신형 SDK "7" + 구형 토큰 7, 신형 SDK "game" + 신형 토큰 "game" 모두 통과한다.
            if (!string.Equals(request.AppId, token.AppId, StringComparison.Ordinal)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var records = factory.Create(request, identity);
            transferred = true;
            return await SubmitAsync(context, config, queue, records, lease, request.RequestId);
        }
        catch (BodyLimitException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        { return Results.BadRequest(new { error = "JSON 또는 gzip 형식이 잘못되었습니다." }); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(StatusCodes.Status499ClientClosedRequest); }
        finally { if (!transferred) lease?.Dispose(); }
    }

    // 비로그인 익명 로그. Authorization 헤더는 보내더라도 읽지 않는다(검증·사용 모두 하지 않음).
    // 슬롯·큐·워커·스풀·테이블이 모두 익명 전용이라 익명 폭주가 로그인 로그 수신을 굶기지 못한다.
    public static async Task<IResult> HandleAnonymousAsync(HttpContext context, ServerConfig config, AnonymousPipeline pipeline,
        AnonymousTenantDirectory tenants, AnonymousRateLimiter limiter, RecordFactory factory, RuntimeState state)
    {
        AdmissionGate.Lease? lease = null;
        var transferred = false;
        try
        {
            if (!state.AnonymousReady) return state.StorageUnavailable ? StorageFailed(context) : Busy(context);
            // IP 제한은 슬롯을 잡기 전, 본문을 읽기 전에 건다. 게임별 제한은 본문의 appId가 있어야 하므로 파싱 직후에 건다.
            if (!limiter.AllowAddress(context.Connection.RemoteIpAddress)) return TooManyRequests(context, config.AnonIpRatePerSecond);
            lease = await pipeline.Gate.AcquireAsync(context.RequestAborted);
            if (lease is null) return Busy(context);
            var (rejected, bytes) = await ReadJsonBodyAsync(context, config.AnonMaxBodyBytes);
            if (rejected is not null) return rejected;
            var request = JsonSerializer.Deserialize<AnonymousLogRequest>(bytes, Wire.Json);
            if (request is null) return Results.BadRequest(new { error = "빈 요청" });
            // 형식이 틀린 appId(숫자 포함)는 테넌트 조회 전에 거절한다.
            if (!Wire.IsAppKey(request.AppId)) return Results.BadRequest(new { error = "appId는 app_key 문자열이어야 합니다." });
            switch (tenants.Find(request.AppId, out var appId))
            {
                case AnonymousTenantAccess.Unavailable: return IdentityUnavailable(context);
                // 없는 게임·비활성 게임·익명 미허용 게임은 같은 응답이다. 게임 존재 여부를 드러내지 않는다.
                case AnonymousTenantAccess.Denied: return Results.Json(new { error = "anonymous_log_disabled" }, statusCode: StatusCodes.Status403Forbidden);
            }
            if (!limiter.AllowTenant(appId)) return TooManyRequests(context, config.AnonTenantRatePerSecond);
            var error = request.Validate(config);
            if (error is not null) return Results.BadRequest(new { error });
            var records = factory.CreateAnonymous(request, appId);
            transferred = true;
            return await SubmitAsync(context, config, pipeline.Queue, records, lease, request.RequestId);
        }
        catch (BodyLimitException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        { return Results.BadRequest(new { error = "JSON 또는 gzip 형식이 잘못되었습니다." }); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(StatusCodes.Status499ClientClosedRequest); }
        finally { if (!transferred) lease?.Dispose(); }
    }

    // Content-Type·Content-Encoding을 확인하고 본문을 읽는다. 거절이면 Error에 응답이 담긴다.
    // 압축 전송 크기와 압축 해제 크기를 각각 제한해 gzip 폭탄을 차단한다.
    private static async Task<(IResult? Error, byte[] Body)> ReadJsonBodyAsync(HttpContext context, int maxBytes)
    {
        if (!context.Request.HasJsonContentType()) return (Results.Json(new { error = "Content-Type: application/json이 필요합니다." }, statusCode: StatusCodes.Status415UnsupportedMediaType), []);
        var encoding = context.Request.Headers.ContentEncoding.ToString().Trim();
        if (encoding.Length != 0 && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase) && !encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
            return (Results.Json(new { error = "지원하지 않는 Content-Encoding" }, statusCode: StatusCodes.Status415UnsupportedMediaType), []);
        if (context.Request.ContentLength > maxBytes) return (Results.StatusCode(StatusCodes.Status413PayloadTooLarge), []);
        var bytes = await ReadLimitedAsync(context.Request.Body, maxBytes, context.RequestAborted);
        if (encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            bytes = await ReadLimitedAsync(gzip, maxBytes, context.RequestAborted);
        }
        return (null, bytes);
    }

    // 호출 시점부터 lease는 이 함수가 소유한다. 큐 투입에 실패하면 여기서 반환하고, 성공하면 워커가 저장 후 반환한다.
    private static async Task<IResult> SubmitAsync(HttpContext context, ServerConfig config, IngestionQueue queue,
        StoredLog[] records, AdmissionGate.Lease lease, string requestId)
    {
        var pending = new PendingBatch(records, lease);
        bool queued;
        try { queued = await queue.EnqueueAsync(pending, context.RequestAborted); }
        catch { lease.Dispose(); throw; }
        if (!queued) { lease.Dispose(); return Busy(context); }
        // 큐 투입만으로 성공 응답을 보내지 않는다. 연결이 끊겨도 워커는 저장을 계속한다.
        try
        {
            if (!await pending.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(config.ResponseTimeoutMs), context.RequestAborted))
                return StorageFailed(context);
        }
        catch (TimeoutException) { return StorageFailed(context); }
        return Results.Json(new
        {
            requestId = requestId.ToLowerInvariant(),
            accepted = records.Length,
            serverId = config.ServerId,
            seq = records[0].Seq
        }, statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult TooManyRequests(HttpContext context, double ratePerSecond)
    {
        context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(1 / ratePerSecond)).ToString();
        return Results.Json(new { error = "요청 빈도 제한 초과" }, statusCode: StatusCodes.Status429TooManyRequests);
    }
    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Results.Json(new { error = "server_busy", traceId = context.TraceIdentifier }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    private static IResult StorageFailed(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Results.Json(new { error = "storage_unavailable", traceId = context.TraceIdentifier }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    // 게임 DB 조회 실패는 인증 실패가 아니다. 토큰을 버리지 않고 재시도하도록 503을 준다.
    // 익명 경로에서는 테넌트 목록을 한 번도 읽지 못한 상태다.
    private static IResult IdentityUnavailable(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Results.Json(new { error = "identity_unavailable", traceId = context.TraceIdentifier }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    private sealed class BodyLimitException : Exception;
    private static async Task<byte[]> ReadLimitedAsync(Stream input, int maximum, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(maximum + 1, 16384)];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum + 1 - (int)output.Length)), ct)) > 0)
        {
            if (output.Length + count > maximum) throw new BodyLimitException();
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
}
