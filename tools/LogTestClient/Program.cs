using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
log4net.GlobalContext.Properties["ClientLogDirectory"] = Path.Combine(builder.Environment.ContentRootPath, "logs");
builder.Logging.AddLog4Net(Path.Combine(AppContext.BaseDirectory, "log4net.config"), watch: false);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1024 * 1024);
// app_id는 실제 JSON 숫자만 받는다. 사용자 번호는 정밀도 보존용 문자열로 별도 검증한다.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
builder.Services.AddSingleton<Sender>();
builder.Services.AddSingleton(LoadSettings.Load(builder.Configuration));
builder.Services.AddSingleton<DevTokens>();
builder.Services.AddSingleton<LoadRunner>();
builder.Services.AddHostedService(s => s.GetRequiredService<LoadRunner>());
var app = builder.Build();
// 예상하지 못한 API 오류는 추적 ID로 연결한다. 입력 본문이나 예외 메시지를 응답하지 않는다.
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
        if (ctx.Response.StatusCode >= 400)
            app.Logger.LogWarning("웹 API 오류 route={Route} status={Status} trace_id={TraceId}",
                ctx.GetEndpoint()?.DisplayName ?? "unmatched", ctx.Response.StatusCode, ctx.TraceIdentifier);
    }
    catch (Exception ex)
    {
        TestDiagnostics.Failure(app.Logger, ex, "web_api", ctx.TraceIdentifier);
        if (ctx.Response.HasStarted) { ctx.Abort(); return; }
        ctx.Response.Clear();
        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await ctx.Response.WriteAsJsonAsync(new { error = "테스트 클라이언트 내부 오류. 파일 로그를 확인하세요.", traceId = ctx.TraceIdentifier });
    }
});

// 로컬 관리 도구이므로 원격 접속과 다른 사이트에서의 API 호출을 차단한다.
app.Use(async (ctx, next) =>
{
    if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip))
    { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'";
    if (ctx.Request.Path.StartsWithSegments("/api") && ctx.Request.Method == "POST")
    {
        if (ctx.Request.Headers["X-Log-Test-Client"] != "1") { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"{ctx.Request.Scheme}://{ctx.Request.Host}")
        { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/examples", () => Results.Ok(LogExamples.All));
app.MapGet("/api/load/settings", (LoadSettings settings) => Results.Ok(settings));
app.MapGet("/api/load/status", (LoadRunner runner) => Results.Ok(runner.Status()));
app.MapGet("/api/load/report", (LoadRunner runner) => Results.Json(runner.Report()));
app.MapGet("/api/load/report.html", (LoadRunner runner) => Results.Text(LoadHtmlReport.Render(runner.Report()), "text/html; charset=utf-8"));
app.MapPost("/api/load/start", (LoadOptions options, LoadRunner runner) =>
{
    try { return Results.Ok(runner.Start(options)); }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/load/stop", (LoadRunner runner) => { runner.Stop(); return Results.Ok(new { stopped = true }); });
app.MapGet("/api/settings", (IConfiguration config, DevTokens tokens) =>
{
    try
    {
        var jwt = tokens.ReadConfig();
        return Results.Ok(new { target = config["TestClient:DefaultTarget"] ?? "http://127.0.0.1:8093/v1/logs", issuer = jwt.Issuer, audience = jwt.Audience, algorithm = "HS256" });
    }
    catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
});
app.MapPost("/api/send", async (SendRequest request, Sender sender, CancellationToken ct) =>
{
    try { return Results.Ok(await sender.Send(request, ct)); }
    catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
});
app.MapPost("/api/dev-token", (TokenRequest request, DevTokens tokens) =>
{
    if (!AppIdentifiers.TryUserId(request.UserId, out _) || !AppIdentifiers.IsValid(request.AppId))
        return Results.BadRequest(new { error = "사용자 ID·앱 ID를 확인하세요." });
    try { return Results.Ok(tokens.Create(request)); }
    catch (InvalidOperationException e) { return Results.BadRequest(new { error = e.Message }); }
});
app.Run();

public record SendRequest(string Target, string Token, string Body, bool Gzip);
public record TokenRequest(string UserId, [property: System.Text.Json.Serialization.JsonPropertyName("app_id")] int AppId);
public record SendResult(int? Status, double ElapsedMs, int OriginalBytes, int SentBytes,
    string ResponseBody, string? RetryAfter, string? Error, bool Truncated, string? FailureKind = null);

// 요청을 C# HttpClient로 한 번 전송한다. 자동 재전송은 하지 않으며 부하의 동시성은 LoadRunner가 관리한다.
public sealed class Sender : IDisposable
{
    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<string> hosts;
    private readonly ILogger<Sender> logger;
    public Sender(IConfiguration config, ILogger<Sender> logger)
    {
        this.logger = logger;
        hosts = new(config.GetSection("TestClient:AllowedTargetHosts").Get<string[]>() ?? ["127.0.0.1"], StringComparer.OrdinalIgnoreCase);
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("TestClient:TimeoutSeconds", 30), 1, 120));
    }
    public Uri ValidateTarget(string targetUrl)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")
            || !hosts.Contains(target.Host) || target.UserInfo.Length != 0)
            throw new ArgumentException("허용되지 않은 주소입니다. appsettings.json의 AllowedTargetHosts를 확인하세요.");
        return target;
    }
    public async Task<SendResult> Send(SendRequest request, CancellationToken ct, bool concurrent = false)
    {
        // 유효한 GUID 요청 ID만 추출한다. 잘못된 JSON/입력 문자열 자체는 기록하지 않는다.
        var id = Guid.NewGuid().ToString("N");
        try
        {
            if (request.Body?.Length <= 524288)
            {
                using var json = JsonDocument.Parse(request.Body);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("requestId", out var value) && value.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(value.GetString(), out var parsed)) id = parsed.ToString("N");
            }
        }
        catch (JsonException) { }
        try { return await SendCore(request, ct, concurrent, id); }
        catch (OperationCanceledException ex)
        {
            if (!concurrent || !ct.IsCancellationRequested)
                TestDiagnostics.Failure(logger, ex, ct.IsCancellationRequested ? "cancelled_before_send" : "timeout_before_send", id);
            return new(null, 0, 0, 0, "", null, $"전송 준비 중 취소 request_id={id}", false, ct.IsCancellationRequested ? "cancelled" : "timeout");
        }
        catch (Exception ex) { TestDiagnostics.Failure(logger, ex, "prepare_request", id); throw; }
    }
    private async Task<SendResult> SendCore(SendRequest request, CancellationToken ct, bool concurrent, string id)
    {
        var target = ValidateTarget(request.Target);
        var token = request.Token?.Trim() ?? "";
        if (token.Length > 8192 || token.Contains('\r') || token.Contains('\n')) throw new ArgumentException("토큰 형식이 잘못되었습니다.");
        var raw = Encoding.UTF8.GetBytes(request.Body ?? "");
        if (raw.Length > 524288) throw new ArgumentException("테스트 본문은 최대 512KiB입니다.");
        // 잘못된 JSON도 그대로 보내 서버의 400 응답을 검사할 수 있게 한다.
        byte[] bytes = raw;
        if (request.Gzip)
        {
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, true)) await gzip.WriteAsync(raw, ct);
            bytes = buffer.ToArray();
        }
        if (!concurrent && !await gate.WaitAsync(0, ct)) return new(null, 0, raw.Length, bytes.Length, "", null, "다른 요청을 전송 중입니다.", false);
        var watch = Stopwatch.StartNew();
        var stage = "send_headers";
        // 쿼리/경로에는 토큰이 섞일 수 있으므로 스킴·호스트·포트만 기록한다.
        var safeTarget = target.GetLeftPart(UriPartial.Authority);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, target);
            message.Content = new ByteArrayContent(bytes);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (request.Gzip) message.Content.Headers.ContentEncoding.Add("gzip");
            if (token.Length > 0) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            // 응답 본문까지 같은 시간 제한을 적용하고 최대 64KiB만 읽는다.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(client.Timeout);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.Accepted)
                logger.LogWarning("로그 서버 응답 request_id={RequestId} target={Target} stage=response_headers status={Status}",
                    id, safeTarget, (int)response.StatusCode);
            stage = "read_response";
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var data = new byte[65537];
            var length = await stream.ReadAtLeastAsync(data, data.Length, false, timeout.Token);
            var truncated = length > 65536;
            return new((int)response.StatusCode, watch.Elapsed.TotalMilliseconds, raw.Length, bytes.Length,
                Encoding.UTF8.GetString(data, 0, Math.Min(length, 65536)), response.Headers.RetryAfter?.ToString(), null, truncated);
        }
        catch (OperationCanceledException ex)
        {
            var kind = ct.IsCancellationRequested ? "cancelled" : "timeout";
            if (!concurrent || kind != "cancelled") TestDiagnostics.Failure(logger, ex, stage + ":" + kind, id, safeTarget);
            return new(null, watch.Elapsed.TotalMilliseconds, raw.Length, bytes.Length, "", null,
                $"{kind}: {stage} request_id={id}. 서버 저장 여부는 별도 확인하세요.", false, kind);
        }
        catch (HttpRequestException ex)
        {
            TestDiagnostics.Failure(logger, ex, stage + ":" + ex.HttpRequestError, id, safeTarget);
            return new(null, watch.Elapsed.TotalMilliseconds, raw.Length, bytes.Length, "", null,
                $"연결 오류: {ex.HttpRequestError}, {stage} request_id={id}", false);
        }
        catch (IOException ex)
        {
            TestDiagnostics.Failure(logger, ex, stage, id, safeTarget);
            return new(null, watch.Elapsed.TotalMilliseconds, raw.Length, bytes.Length, "", null,
                $"응답 읽기 오류: {stage} request_id={id}. 저장 여부를 확인하세요.", false);
        }
        finally { if (!concurrent) gate.Release(); }
    }
    public void Dispose() { client.Dispose(); gate.Dispose(); }
}

// 개발 JWT는 로그 서버 JSON을 서버 측에서만 읽어 발급한다. 비밀키는 응답에 포함하지 않는다.
public sealed class DevTokens(IConfiguration config, IWebHostEnvironment env, ILogger<DevTokens> logger)
{
    public sealed record JwtConfig(string Secret, string Issuer, string Audience);
    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // 발급할 때마다 읽어 JSON 수정 내용을 반영한다. 로그 서버는 별도 재시작이 필요하다.
    public JwtConfig ReadConfig()
    {
        try
        {
            var path = Path.GetFullPath(config["TestClient:LogServerConfig"] ?? "../../appsettings.json", env.ContentRootPath);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            var secret = root.GetProperty("jwt_secret").GetString();
            var issuer = root.GetProperty("jwt_issuer").GetString();
            var audience = root.GetProperty("jwt_audience").GetString();
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
                throw new InvalidOperationException("JWT 설정 값이 비어 있습니다.");
            return new(secret, issuer, audience);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            TestDiagnostics.Failure(logger, e, "read_jwt_config", "—");
            throw new InvalidOperationException("로그 서버 JSON의 jwt_secret·jwt_issuer·jwt_audience와 LogServerConfig 경로를 확인하세요.");
        }
    }

    public object Create(TokenRequest r)
    {
        var jwt = ReadConfig();
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return new { token = Sign(jwt, r, expires), expires, issuer = jwt.Issuer, audience = jwt.Audience };
    }

    // 부하 실행 시작 때 읽은 설정으로 가상 사용자별 토큰을 만들며 키/토큰은 결과에 기록하지 않는다.
    public static string Sign(JwtConfig jwt, TokenRequest r, long expires)
    {
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(new { iss = jwt.Issuer, aud = jwt.Audience, sub = r.UserId, app_id = r.AppId, scope = "log:write", exp = expires }));
        var input = header + "." + payload;
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwt.Secret), Encoding.ASCII.GetBytes(input));
        return input + "." + B64(signature);
    }
}
