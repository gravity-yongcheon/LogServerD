using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using LogServerD;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging.Abstractions;

// 별도 프로세스의 실행 ID를 확인하기 위한 테스트 전용 모드. 서버/DB는 시작하지 않는다.
if (args.Length == 1 && args[0] == "--print-server-id")
{
    Console.WriteLine(new ServerConfig().ServerId);
    return;
}
var checks = 0;
void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
    checks++;
}
// 별도 마운트 검증은 DB/HTTP 서버 없이 Linux에서 명시적으로 실행한다.
if (args.Length == 2 && args[0] == "--spool-mount")
{
    await SpoolMountChecks.Run(args[1], Check);
    Console.WriteLine($"ALL PASS ({checks} Linux mount checks).");
    return;
}
var tempRoot = Path.Combine(Path.GetTempPath(), "LogServerD-tests-" + Wire.NewId());
Directory.CreateDirectory(tempRoot);
var config = new ServerConfig
{
    JwtSecret = "96f86f2c8e799daf3768454d5c6fb17df714ea1b076f4995d793e0f65014d00a",
    JwtIssuer = "h5localhost",
    JwtAudience = "h5localhost",
    SpoolDir = tempRoot,
    Inflight = 2,
    Waiters = 2,
    AcquireMs = 100,
    BatchEvents = 3,
    FlushMs = 25,
    MaxBodyBytes = 4096,
    RateBurst = 1000,
    RatePerSecond = 1000,
    AnonIpBurst = 1000,
    AnonIpRatePerSecond = 1000,
    AnonTenantBurst = 1000,
    AnonTenantRatePerSecond = 1000
};
config.Validate();
var parsedArgs = ServerSetup.ParseArguments(["--environment", "Development", "--config", "custom.json"]);
Check(parsedArgs.ConfigPath == "custom.json" && parsedArgs.HostArgs.SequenceEqual(new[] { "--environment", "Development" }), "설정 인자와 호스트 인자 분리");
Check(ServerSetup.ParseArguments([]).ConfigPath == "appsettings.json", "기본 설정 파일 유지");
Check(ServerSetup.ParseArguments(["--config", "appsettings.dev.json"]).ConfigPath == "appsettings.dev.json", "개발 설정 파일 명시 선택");
var missingConfigRejected = false;
try { ServerSetup.ParseArguments(["--config"]); } catch (ArgumentException) { missingConfigRejected = true; }
Check(missingConfigRejected, "설정 파일 경로 누락 거절");
using (var setupEndpoints = KestrelSettings.Load("appsettings.dev.json"))
{
    var setupBuilder = WebApplication.CreateBuilder();
    setupBuilder.Configuration.Sources.Clear(); setupBuilder.Configuration.AddInMemoryCollection();
    setupBuilder.AddLogServer(config, setupEndpoints);
    Check(setupBuilder.Services.Any(d => d.ServiceType == typeof(ILogStore)) &&
          setupBuilder.Services.Any(d => d.ServiceType == typeof(ILogSpool)), "저장 서비스 등록 유지");
    Check(setupBuilder.Services.Any(d => d.ImplementationType == typeof(BatchWorker)) &&
          setupBuilder.Services.Any(d => d.ImplementationType == typeof(RecoveryWorker)), "배치 및 복구 워커 등록 유지");
    await using var setupApp = setupBuilder.Build();
    using var shutdown = setupApp.RegisterLogServerShutdown();
    var setupQueue = setupApp.Services.GetRequiredService<IngestionQueue>();
    var setupAnonymous = setupApp.Services.GetRequiredService<AnonymousPipeline>();
    // 익명 워커는 같은 타입의 두 번째 인스턴스다. AddHostedService는 같은 타입을 중복 무시하므로 팩토리 등록이어야 한다.
    var hosted = setupApp.Services.GetServices<IHostedService>().ToArray();
    Check(hosted.OfType<BatchWorker>().Count() == 2 && hosted.OfType<RecoveryWorker>().Count() == 2 && hosted.OfType<AnonymousTenantRefresher>().Count() == 1,
        "익명 배치·복구·테넌트 갱신 워커 별도 등록");
    Check(!ReferenceEquals(setupAnonymous.Queue, setupQueue) && !ReferenceEquals(setupAnonymous.Gate, setupApp.Services.GetRequiredService<AdmissionGate>()),
        "익명 경로 큐·슬롯은 로그인 경로와 별도 인스턴스");
    setupApp.Lifetime.StopApplication();
    Check(!await setupQueue.Reader.WaitToReadAsync(), "종료 신호 시 큐 입력 완료");
    Check(!await setupAnonymous.Queue.Reader.WaitToReadAsync(), "종료 신호 시 익명 큐 입력 완료");
}
using (var endpoints = KestrelSettings.Load("appsettings.dev.json"))
{
    Check(endpoints["Kestrel:Endpoints:Http:Url"] == "http://localhost:8093", "표준 Kestrel HTTP 주소");
    Check(endpoints["Kestrel:Endpoints:Https:Protocols"] == "Http1AndHttp2", "HTTPS 프로토콜 설정");
    Check(endpoints["Kestrel:Certificates:Default:Path"] is null, "빈 인증서 설정은 개발 인증서 선택");
}
// 테스트 전용 인증서만 신뢰하는 클라이언트로 HTTP/HTTPS 동시 수신을 검증한다.
// OS 인증서 저장소를 변경하거나 TLS 검증을 끄지 않는다.
using (var rsa = RSA.Create(2048))
{
    var certRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
    san.AddDnsName("localhost");
    certRequest.CertificateExtensions.Add(san.Build());
    certRequest.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
    using var cert = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    var certPath = Path.Combine(tempRoot, "endpoint-test.pfx");
    await File.WriteAllBytesAsync(certPath, cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "test-only"));
    var endpointFile = Path.Combine(tempRoot, "endpoints.json");
    await File.WriteAllTextAsync(endpointFile, """
        {"Kestrel":{"Endpoints":{"Http":{"Url":"http://127.0.0.1:0","Protocols":"Http1"},
        "Https":{"Url":"https://127.0.0.1:0","Protocols":"Http1AndHttp2"}},
        "Certificates":{"Default":{"Path":"endpoint-test.pfx","Password":"test-only"}}}}
        """);
    using var endpoints = KestrelSettings.Load(endpointFile);
    Check(endpoints["Kestrel:Certificates:Default:Path"] == certPath, "JSON 기준 인증서 상대 경로");
    var tlsBuilder = WebApplication.CreateBuilder();
    tlsBuilder.Configuration.Sources.Clear(); tlsBuilder.Configuration.AddInMemoryCollection();
    tlsBuilder.Logging.ClearProviders();
    tlsBuilder.WebHost.ConfigureKestrel(o => o.Configure(endpoints.GetSection("Kestrel"), reloadOnChange: false));
    await using var tlsApp = tlsBuilder.Build();
    tlsApp.MapGet("/probe", () => "ok");
    await tlsApp.StartAsync();
    try
    {
        var urls = tlsApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        using var httpClient = new HttpClient();
        Check(await httpClient.GetStringAsync(urls.Single(u => u.StartsWith("http:")) + "/probe") == "ok", "표준 설정 HTTP 실제 수신");
        var policy = new System.Security.Cryptography.X509Certificates.X509ChainPolicy
        {
            TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust,
            RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(cert);
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.CertificateChainPolicy = policy;
        using var httpsClient = new HttpClient(handler);
        using var message = new HttpRequestMessage(HttpMethod.Get, urls.Single(u => u.StartsWith("https:")).Replace("127.0.0.1", "localhost") + "/probe")
        { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await httpsClient.SendAsync(message);
        Check(response.IsSuccessStatusCode && response.Version.Major == 2, "지정 PFX 인증서 및 HTTPS HTTP/2 실제 수신");
    }
    finally { await tlsApp.StopAsync(); File.Delete(certPath); }
}
var identity = new TokenVerifier(config);
await AppIdChecks.Run(config, tempRoot, Check);
await IdentityChecks.Run(config, Check);
await AnonymousChecks.Run(config, Check);
Check(identity.Verify("Bearer " + Token(config))?.Legacy?.UserId == 1001, "기존 개발 키 HS256 호환");
Check(identity.Verify("Bearer " + Token(config, exp: -1)) is null, "만료 JWT 거절");
Check(identity.Verify("Bearer " + Token(config, algorithm: "none")) is null, "alg none 거절");
Check(identity.Verify("Bearer " + Token(config, audience: "wrong")) is null, "audience 불일치 거절");
Check(identity.Verify("Bearer " + Token(config, issuer: "wrong")) is null, "issuer 불일치 거절");
Check(identity.Verify("Bearer " + Token(config, scope: "read")) is null, "scope 불일치 거절");
Check(identity.Verify("Bearer " + Token(config, secret: "bad-key")) is null, "변조 서명 거절");
Check(identity.Verify("Bearer " + Token(config, nbf: DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds())) is null, "미래 nbf 거절");
var request = Request();
Check(request.Validate(config) is null, "정상 로그 검증");
request.Events[0].Payload = JsonSerializer.SerializeToElement("string");
Check(request.Validate(config) is not null, "객체가 아닌 payload 거절");
request = Request();
var factory = new RecordFactory(config);
var records = factory.Create(request, new(1001, 1));
Check(factory.Create(request, new(1001, 1))[0].Seq == records[0].Seq + 1, "수신 순번 증가");
Check(factory.Create(request, new(1001, 1))[0].EventId == records[0].EventId, "재전송 eventId 보존");
var rate = new UserRateLimiter(new ServerConfig { RateBurst = 1, RatePerSecond = 0.01 });
Check(rate.Allow(new(1001, 1)) && !rate.Allow(new(1001, 1)) && rate.Allow(new(1001, 2)), "앱/사용자별 속도 제한");
using (var gate = new AdmissionGate(new ServerConfig { Inflight = 1, Waiters = 1, AcquireMs = 80 }))
{
    using var slot = await gate.AcquireAsync(default);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    using var denied = await gate.AcquireAsync(default);
    Check(denied is null && watch.ElapsedMilliseconds >= 50, "세마포어 시간 제한 대기");
}

using (var spool = new FileSpool(config, NullLogger<FileSpool>.Instance))
{
    await spool.PrepareAsync(default);
    await spool.WriteAsync(records);
    var path = Directory.GetFiles(Path.Combine(tempRoot, "pending"), "*.ready").Single();
    var reread = await FileSpool.ReadAsync(path);
    Check(reread[0].EventId == records[0].EventId && reread[0].Seq == records[0].Seq, "실패 파일 체크섬/식별자 왕복");
    File.Move(path, Path.ChangeExtension(path, ".tmp"));
    await spool.PrepareAsync(default);
    Check(File.Exists(path), "재시작 미완료 tmp 복구");
    var recovered = new FakeStore();
    await spool.RecoverAsync(recovered, 1000, default);
    await spool.RecoverAsync(recovered, 1000, default);
    Check(recovered.Saved.Count == 1 && !Directory.GetFiles(Path.Combine(tempRoot, "pending"), "*.ready").Any(), "복구 후 삭제 및 재복구 방지");
    await spool.WriteAsync(records);
    var failed = new FakeStore { Fail = true };
    try { await spool.RecoverAsync(failed, 1000, default); } catch (IOException) { }
    Check(Directory.GetFiles(Path.Combine(tempRoot, "pending"), "*.ready").Length == 1, "DB 장애 시 실패 파일 유지");
    await spool.RecoverAsync(recovered, 1000, default);
    // Go의 json.RawMessage처럼 원문 공백/이스케이프/나노초 시각을 포함한 체크섬을 검증한다.
    var raw = JsonSerializer.Serialize(records, Wire.Json)
        .Replace("\"serverId\"", "\"ingestServerId\"")
        .Replace("\"seq\"", "\"ingestSeq\"").Replace("\"payload\":", "\"payload\" : ");
    raw = System.Text.RegularExpressions.Regex.Replace(raw, "\"receivedAt\":\"[^\"]+\"", "\"receivedAt\":\"2026-09-15T00:00:00.123456789Z\"");
    var envelope = "{\"version\":1,\"data\":" + raw + ",\"sha256\":\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw))) + "\"}";
    var compatible = Path.Combine(tempRoot, "pending", "go-compatible.tmp");
    await File.WriteAllTextAsync(compatible, envelope);
    var legacy = (await FileSpool.ReadAsync(compatible))[0];
    Check(legacy.EventId == records[0].EventId && legacy.ServerId == records[0].ServerId && legacy.Seq == records[0].Seq, "기존 스풀 필드명 및 원문 체크섬 호환");
    using (var serialized = JsonDocument.Parse(JsonSerializer.Serialize(records[0], Wire.Json)))
        Check(!serialized.RootElement.TryGetProperty("ingestBootId", out _) &&
              !serialized.RootElement.TryGetProperty("eventIndex", out _) &&
              serialized.RootElement.TryGetProperty("seq", out _), "신규 스풀 제거 필드 미출력");
    await spool.PrepareAsync(default);
    await spool.RecoverAsync(recovered, 1000, default);
    await File.WriteAllTextAsync(Path.Combine(tempRoot, "pending", "broken.tmp"), "{}");
    await spool.PrepareAsync(default);
    Check(Directory.GetFiles(Path.Combine(tempRoot, "corrupt")).Length == 1, "손상 파일 격리");
    try
    {
        using var duplicate = new FileSpool(config, NullLogger<FileSpool>.Instance);
        Check(false, "스풀 중복 소유 거절");
    }
    catch (IOException) { Check(true, "스풀 중복 소유 거절"); }
}

// 실제 Kestrel HTTP로 API/채널/배치 워커를 통합 검증한다. DB는 장애 제어 가능한 대역을 쓴다.
var builder = WebApplication.CreateBuilder();
// 테스트 서버가 프로젝트 루트의 로컬 Kestrel 포트/인증서를 자동으로 사용하지 않게 한다.
builder.Configuration.Sources.Clear(); builder.Configuration.AddInMemoryCollection();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
var fakeStore = new FakeStore();
var fakeSpool = new FakeSpool();
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<RuntimeState>();
builder.Services.AddSingleton<ILogStore>(fakeStore);
builder.Services.AddSingleton<ILogSpool>(fakeSpool);
builder.Services.AddSingleton<AdmissionGate>();
builder.Services.AddSingleton<TokenVerifier>();
var identityStore = new FakeIdentityStore();
builder.Services.AddSingleton(new IdentityResolver(identityStore));
builder.Services.AddSingleton<UserRateLimiter>();
builder.Services.AddSingleton<RecordFactory>();
builder.Services.AddSingleton<IngestionQueue>();
builder.Services.AddHostedService<BatchWorker>();
// 익명 경로는 로그인 경로와 다른 저장소·스풀 대역을 받아 섞이지 않는지 확인한다.
var anonStore = new FakeStore();
var anonSpool = new FakeSpool();
var tenantSource = new FakeTenantSource();
var tenantDirectory = new AnonymousTenantDirectory(tenantSource);
await tenantDirectory.RefreshAsync(default);
builder.Services.AddSingleton(tenantDirectory);
builder.Services.AddSingleton<AnonymousRateLimiter>();
builder.Services.AddSingleton<AnonymousPipeline>();
builder.Services.AddSingleton<IHostedService>(s => s.GetRequiredService<AnonymousPipeline>().CreateBatchWorker(anonStore, anonSpool,
    s.GetRequiredService<RuntimeState>(), NullLogger<BatchWorker>.Instance));
await using (var app = builder.Build())
{
    app.UseLogErrors();
    app.MapLogEndpoints();
    app.MapGet("/test/unexpected", (Func<IResult>)(() => throw new InvalidOperationException("private-server-detail")));
    await app.StartAsync();
    try
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var token = Token(config);
        using (var response = await client.GetAsync("/test/unexpected"))
        {
            var body = await response.Content.ReadAsStringAsync();
            Check((int)response.StatusCode == StatusCodes.Status500InternalServerError && body.Contains("internal_error") && !body.Contains("private-server-detail"), "예상 외 HTTP 오류 표준화 및 내부 정보 비노출");
        }
        using (var response = await client.GetAsync("/ops/status")) Check((int)response.StatusCode == StatusCodes.Status404NotFound, "운영 키 미설정 시 상세 상태 API 비활성화");
        config.OpsToken = "test-ops-secret";
        using (var response = await client.GetAsync("/ops/status")) Check((int)response.StatusCode == StatusCodes.Status401Unauthorized, "상세 상태 API 인증 필요");
        using (var message = new HttpRequestMessage(HttpMethod.Get, "/ops/status"))
        {
            message.Headers.Add("X-Ops-Token", config.OpsToken);
            using var response = await client.SendAsync(message);
            var status = await response.Content.ReadAsStringAsync();
            Check((int)response.StatusCode == StatusCodes.Status200OK && status.Contains("queueCount"), "운영 키 인증 후 저장 상태 조회");
            Check(status.Contains("\"anonymous\"") && status.Contains("enabledTenants"), "운영 상태에 익명 경로 별도 표시");
        }
        config.OpsToken = "";
        async Task<HttpResponseMessage> Send(LogRequest? req = null, bool gzip = false, string? auth = null, byte[]? body = null)
        {
            var bytes = body ?? JsonSerializer.SerializeToUtf8Bytes(req ?? Request(), Wire.Json);
            if (gzip)
            {
                using var output = new MemoryStream();
                using (var zip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(bytes);
                bytes = output.ToArray();
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/logs");
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (auth ?? token));
            message.Content = new ByteArrayContent(bytes);
            message.Content.Headers.ContentType = new("application/json");
            if (gzip) message.Content.Headers.ContentEncoding.Add("gzip");
            return await client.SendAsync(message);
        }
        using (var result = await Send()) Check(result.StatusCode == HttpStatusCode.Accepted && fakeStore.Saved.Count == 1, "HTTP 202 이전 DB 저장 완료");
        using (var result = await Send(gzip: true)) Check(result.StatusCode == HttpStatusCode.Accepted, "gzip 수신");
        using (var result = await Send(auth: "invalid")) Check(result.StatusCode == HttpStatusCode.Unauthorized, "HTTP JWT 거절");
        var wrongGame = Request(); wrongGame.AppId = "2";
        using (var result = await Send(wrongGame)) Check(result.StatusCode == HttpStatusCode.Forbidden, "JWT 앱 ID 교차 요청 거절");
        // 본문 appId와 토큰 app_id는 문자열로 비교한다. 저장 키는 언제나 토큰에서 확정한 내부 키다.
        var legacyBody = Request();
        using (var result = await Send(body: Encoding.UTF8.GetBytes(JsonSerializer.Serialize(legacyBody, Wire.Json).Replace("\"appId\":\"1\"", "\"appId\":1"))))
            Check(result.StatusCode == HttpStatusCode.Accepted && fakeStore.Saved.Any(r => r.RequestId == legacyBody.RequestId && r.AppId == 1 && r.UserId == 1001), "구형 SDK 숫자 appId + 구형 토큰 수신");
        var textBody = Request();
        using (var result = await Send(textBody))
            Check(result.StatusCode == HttpStatusCode.Accepted && fakeStore.Saved.Any(r => r.RequestId == textBody.RequestId && r.AppId == 1), "신형 SDK 문자열 \"1\" + 구형 토큰 수신");
        var modernToken = AppIdChecks.Token(config, "test-game", IdentityChecks.User)[7..];
        var modern = Request(); modern.AppId = "test-game";
        using (var result = await Send(modern, auth: modernToken))
            Check(result.StatusCode == HttpStatusCode.Accepted && fakeStore.Saved.Any(r => r.RequestId == modern.RequestId && r.AppId == 7 && r.UserId == 1001), "신형 토큰 app_key·UUID를 내부 키로 저장");
        using (var result = await Send(auth: modernToken)) Check(result.StatusCode == HttpStatusCode.Forbidden, "신형 토큰 + 숫자 문자열 appId 거절");
        using (var result = await Send(body: Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Request(), Wire.Json).Replace("\"appId\":\"1\"", "\"appId\":7")), auth: modernToken))
            Check(result.StatusCode == HttpStatusCode.Forbidden, "신형 토큰 + 내부 번호 숫자 appId 거절");
        using (var result = await Send(modern)) Check(result.StatusCode == HttpStatusCode.Forbidden, "구형 토큰 + app_key appId 거절");
        using (var result = await Send(modern, auth: AppIdChecks.Token(config, "test-game", "00000000-0000-0000-0000-000000000000")[7..]))
            Check(result.StatusCode == HttpStatusCode.Unauthorized, "게임 DB에 없는 유저 401");
        using (var result = await Send(modern, auth: AppIdChecks.Token(config, "no-such-game", IdentityChecks.User)[7..]))
            Check(result.StatusCode == HttpStatusCode.Unauthorized, "게임 DB에 없는 테넌트 401");
        identityStore.Fail = true;
        using (var result = await Send(modern, auth: AppIdChecks.Token(config, "second-game", IdentityChecks.User)[7..]))
            Check(result.StatusCode == HttpStatusCode.ServiceUnavailable && result.Headers.RetryAfter is not null, "게임 DB 조회 장애 503");
        using (var result = await Send()) Check(result.StatusCode == HttpStatusCode.Accepted, "게임 DB 장애 중에도 구형 토큰 수신");
        identityStore.Fail = false;
        using (var result = await Send(body: Encoding.UTF8.GetBytes("{"))) Check(result.StatusCode == HttpStatusCode.BadRequest, "잘못된 JSON 400");
        using (var result = await Send(body: new byte[5000])) Check((int)result.StatusCode == StatusCodes.Status413PayloadTooLarge, "본문 크기 초과 413");
        using (var result = await Send(gzip: true, body: new byte[5000])) Check((int)result.StatusCode == StatusCodes.Status413PayloadTooLarge, "gzip 해제 크기 초과 413");
        fakeStore.Fail = true;
        using (var result = await Send()) Check(result.StatusCode == HttpStatusCode.Accepted && fakeSpool.Saved.Count == 1, "DB 실패 후 파일 저장 성공 202");
        fakeSpool.Fail = true;
        using (var result = await Send()) Check(result.StatusCode == HttpStatusCode.ServiceUnavailable && result.Headers.RetryAfter is not null, "DB/파일 모두 실패 503");
        fakeStore.Fail = false; fakeSpool.Fail = false;
        fakeStore.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeStore.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var inProgress = Send();
        await fakeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!inProgress.IsCompleted, "저장 완료 전 성공 응답 금지");
        fakeStore.Block.SetResult();
        using (var result = await inProgress) Check(result.StatusCode == HttpStatusCode.Accepted, "저장 완료 후 응답 재개");
        fakeStore.Block = null;
        // 응답 대기 시간 초과와 작업 취소는 별개다. 늦게 완료된 데이터도 저장하며 ID 재사용이 필요하다.
        config.ResponseTimeoutMs = 80;
        fakeStore.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeStore.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = Send();
        await fakeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using (var result = await delayed) Check((int)result.StatusCode == StatusCodes.Status503ServiceUnavailable && (await result.Content.ReadAsStringAsync()).Contains("storage_unavailable"), "저장 응답 대기 초과는 503");
        Check(!fakeStore.Block.Task.IsCompleted, "응답 타임아웃으로 진행 중인 저장을 강제 취소하지 않음");
        fakeStore.Block.SetResult();
        fakeStore.Block = null;
        config.ResponseTimeoutMs = 15000;
        // 큐가 소유한 슬롯은 클라이언트 취소 후에도 저장 완료 전까지 반환되지 않아야 한다.
        using var gate = new AdmissionGate(new ServerConfig { Inflight = 1, Waiters = 1, AcquireMs = 50 });
        var held = await gate.AcquireAsync(default);
        var queued = new PendingBatch(records, held!);
        var queue = app.Services.GetRequiredService<IngestionQueue>();
        fakeStore.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeStore.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.EnqueueAsync(queued, default);
        await fakeStore.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using (var denied = await gate.AcquireAsync(default)) Check(denied is null, "큐 소유 슬롯은 저장까지 유지");
        fakeStore.Block.SetResult();
        Check(await queued.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2)), "큐 수신 이후 독립 저장");
        using (var available = await gate.AcquireAsync(default)) Check(available is not null, "저장 후 슬롯 반환");
        fakeStore.Block = null;

        // ── 비로그인 익명 경로 ──
        async Task<HttpResponseMessage> SendAnonymous(AnonymousLogRequest? req = null, bool gzip = false, string? auth = null, byte[]? body = null)
        {
            var bytes = body ?? JsonSerializer.SerializeToUtf8Bytes(req ?? AnonymousChecks.Request(), Wire.Json);
            if (gzip)
            {
                using var output = new MemoryStream();
                using (var zip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(bytes);
                bytes = output.ToArray();
            }
            using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/logs/anonymous");
            if (auth is not null) message.Headers.TryAddWithoutValidation("Authorization", auth);
            message.Content = new ByteArrayContent(bytes);
            message.Content.Headers.ContentType = new("application/json");
            if (gzip) message.Content.Headers.ContentEncoding.Add("gzip");
            return await client.SendAsync(message);
        }
        var mainBefore = fakeStore.Saved.Count;
        var anonymousRequest = AnonymousChecks.Request();
        anonymousRequest.AnonId = anonymousRequest.AnonId.ToUpperInvariant();
        using (var result = await SendAnonymous(anonymousRequest))
        {
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Check(result.StatusCode == HttpStatusCode.Accepted && json.RootElement.GetProperty("requestId").GetString() == anonymousRequest.RequestId &&
                  json.RootElement.GetProperty("accepted").GetInt32() == 1 && json.RootElement.GetProperty("serverId").GetString() == config.ServerId &&
                  json.RootElement.GetProperty("seq").GetUInt64() > 0, "토큰 없는 익명 요청 202 및 응답 형식");
            Check(anonStore.Saved.Any(r => r.RequestId == anonymousRequest.RequestId && r.AppId == 7 && r.UserId == 0 &&
                  r.AnonId == anonymousRequest.AnonId.ToLowerInvariant()), "익명 로그는 익명 저장소에 내부 app_id·소문자 anonId로 저장");
            Check(fakeStore.Saved.Count == mainBefore && !fakeStore.Saved.Any(r => r.RequestId == anonymousRequest.RequestId), "익명 로그는 로그인 저장소에 섞이지 않음");
        }
        using (var result = await SendAnonymous(auth: "Bearer not-a-token")) Check(result.StatusCode == HttpStatusCode.Accepted, "익명 경로는 Authorization 헤더를 무시");
        using (var result = await SendAnonymous(auth: "Bearer " + token)) Check(result.StatusCode == HttpStatusCode.Accepted && fakeStore.Saved.Count == mainBefore, "익명 경로는 유효 토큰도 사용하지 않음");
        using (var result = await SendAnonymous(gzip: true)) Check(result.StatusCode == HttpStatusCode.Accepted, "익명 gzip 수신");
        var denialBodies = new List<string>();
        foreach (var appKey in new[] { "closed-game", "inactive-game", "no-such-game" })
        {
            var denied = AnonymousChecks.Request(); denied.AppId = appKey;
            using var result = await SendAnonymous(denied);
            denialBodies.Add(await result.Content.ReadAsStringAsync());
            Check(result.StatusCode == HttpStatusCode.Forbidden, "익명 비허용 게임 403: " + appKey);
        }
        Check(denialBodies.All(b => b == "{\"error\":\"anonymous_log_disabled\"}"), "미허용·비활성·없는 게임 403 본문 동일");
        using (var result = await SendAnonymous(body: Encoding.UTF8.GetBytes(JsonSerializer.Serialize(AnonymousChecks.Request(), Wire.Json).Replace("\"appId\":\"test-game\"", "\"appId\":7"))))
            Check(result.StatusCode == HttpStatusCode.BadRequest, "익명 경로 숫자 appId 400");
        var numericText = AnonymousChecks.Request(); numericText.AppId = "7";
        using (var result = await SendAnonymous(numericText)) Check(result.StatusCode == HttpStatusCode.BadRequest, "익명 경로 숫자 문자열 appId 400");
        var badAnon = AnonymousChecks.Request(); badAnon.AnonId = "not-hex";
        using (var result = await SendAnonymous(badAnon)) Check(result.StatusCode == HttpStatusCode.BadRequest, "익명 경로 잘못된 anonId 400");
        var tooMany = AnonymousChecks.Request();
        tooMany.Events = Enumerable.Range(0, 21).Select(_ => AnonymousChecks.Request().Events[0]).ToList();
        using (var result = await SendAnonymous(tooMany)) Check(result.StatusCode == HttpStatusCode.BadRequest, "익명 이벤트 21개 400");
        var bigPayload = AnonymousChecks.Request();
        bigPayload.Events[0].Payload = JsonSerializer.SerializeToElement(new { x = new string('a', 4096) });
        using (var result = await SendAnonymous(bigPayload)) Check(result.StatusCode == HttpStatusCode.BadRequest, "익명 payload 4096바이트 초과 400");
        using (var result = await SendAnonymous(body: new byte[config.AnonMaxBodyBytes + 1])) Check((int)result.StatusCode == StatusCodes.Status413PayloadTooLarge, "익명 본문 크기 초과 413");
        using (var result = await SendAnonymous(gzip: true, body: new byte[config.AnonMaxBodyBytes + 1])) Check((int)result.StatusCode == StatusCodes.Status413PayloadTooLarge, "익명 gzip 해제 크기 초과 413");
        // IP별 제한: 순간 허용 1, 보충 거의 없음으로 바꾸면 두 번째 요청이 429다.
        config.AnonIpBurst = 1; config.AnonIpRatePerSecond = 0.001;
        using (var first = await SendAnonymous())
        using (var second = await SendAnonymous())
            Check(first.StatusCode == HttpStatusCode.Accepted && (int)second.StatusCode == StatusCodes.Status429TooManyRequests && second.Headers.RetryAfter is not null, "익명 IP별 속도 제한 429");
        config.AnonIpBurst = 1000; config.AnonIpRatePerSecond = 1000;
        await Task.Delay(20);
        config.AnonTenantBurst = 1; config.AnonTenantRatePerSecond = 0.001;
        using (var first = await SendAnonymous())
        using (var second = await SendAnonymous())
        {
            var other = AnonymousChecks.Request(); other.AppId = "closed-game";
            tenantSource.Tenants[1].AnonymousLogEnabled = true;
            await tenantDirectory.RefreshAsync(default);
            using var third = await SendAnonymous(other);
            Check(first.StatusCode == HttpStatusCode.Accepted && (int)second.StatusCode == StatusCodes.Status429TooManyRequests &&
                  second.Headers.RetryAfter is not null && third.StatusCode == HttpStatusCode.Accepted, "익명 게임별 속도 제한 429(다른 게임은 별도)");
        }
        config.AnonTenantBurst = 1000; config.AnonTenantRatePerSecond = 1000;
        await Task.Delay(20);
        // 로그인 경로 슬롯이 모두 차도 익명 경로는 자기 슬롯으로 받는다.
        var mainGate = app.Services.GetRequiredService<AdmissionGate>();
        using (var slot1 = await mainGate.AcquireAsync(default))
        using (var slot2 = await mainGate.AcquireAsync(default))
        {
            using var anonymousResult = await SendAnonymous();
            using var mainResult = await Send();
            Check(anonymousResult.StatusCode == HttpStatusCode.Accepted && mainResult.StatusCode == HttpStatusCode.ServiceUnavailable, "로그인 슬롯 포화와 무관하게 익명 수신");
        }
        anonStore.Fail = true;
        var mainSpoolBefore = fakeSpool.Saved.Count;
        using (var result = await SendAnonymous())
            Check(result.StatusCode == HttpStatusCode.Accepted && anonSpool.Saved.Count == 1 && fakeSpool.Saved.Count == mainSpoolBefore, "익명 DB 실패는 익명 스풀에만 기록");
        anonStore.Fail = false;
        using (var message = new HttpRequestMessage(HttpMethod.Post, "/v1/logs"))
        {
            message.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(Request(), Wire.Json));
            message.Content.Headers.ContentType = new("application/json");
            using var result = await client.SendAsync(message);
            Check(result.StatusCode == HttpStatusCode.Unauthorized, "로그인 경로는 토큰 없는 요청을 계속 401");
        }
        using (var result = await Send(body: JsonSerializer.SerializeToUtf8Bytes(AnonymousChecks.Request(), Wire.Json)))
            Check(result.StatusCode != HttpStatusCode.Accepted, "익명 본문을 로그인 경로로 보내면 저장하지 않음");
    }
    finally { fakeStore.Block?.TrySetResult(); await app.StopAsync(); }
}

if (args.Length >= 2 && args[0] == "--mysql-config")
{
    var realConfig = ServerConfig.Load(args[1]);
    var store = new MySqlLogStore(realConfig, NullLogger<MySqlLogStore>.Instance);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await store.InitializeAsync(timeout.Token);
    await using var db = store.CreateConnection();
    await db.OpenAsync(timeout.Token);
    Console.WriteLine("MySQL database=" + store.Database);
    var partition = await db.QueryAsync("SELECT PARTITION_METHOD,COUNT(*) AS partitions FROM information_schema.PARTITIONS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='game_event_log' GROUP BY PARTITION_METHOD");
    foreach (var item in partition) Console.WriteLine(JsonSerializer.Serialize(item));
    var testRows = new RecordFactory(realConfig).Create(Request(), new(1001, 1));
    testRows[0].Type = "logserverd_integration_test";
    var requestId = testRows[0].RequestId;
    var testTable = "logserverd_test_" + Wire.NewId();
    try
    {
        await store.SaveAsync(testRows, timeout.Token);
        await store.SaveAsync(testRows, timeout.Token);
        var count = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log WHERE request_id=@requestId AND event_id=@id", new { requestId, id = testRows[0].EventId });
        Check(count == 2, "실제 공유 MySQL 저장 및 중복 허용");
        var saved = await db.QuerySingleAsync<string>("SELECT JSON_UNQUOTE(JSON_EXTRACT(payload,'$.message')) FROM game_event_log WHERE request_id=@requestId LIMIT 1", new { requestId });
        Check(saved == "한글 로그", "MySQL 한글 JSON 저장");
        // 테스트 전용 난수 테이블에서만 신규 고정 주차 DDL을 검증한다. 기존 테이블은 변경하지 않는다.
        await db.ExecuteAsync(MySqlLogStore.SchemaSql().Replace("game_event_log", testTable));
        Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table AND COLUMN_COMMENT<>''", new { table = testTable }) == 12,
            "신규 테이블 전체 12개 컬럼 한글 주석");
        Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM information_schema.PARTITIONS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@table", new { table = testTable }) == 53, "MySQL 고정 53주 파티션 DDL");
        await db.ExecuteAsync($"INSERT INTO `{testTable}` ({MySqlLogStore.Columns}) SELECT {MySqlLogStore.Columns} FROM game_event_log WHERE request_id=@requestId", new { requestId });
        Check(await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM `{testTable}`") == 2, "고정 주차 파티션 INSERT");
        await db.ExecuteAsync($"UPDATE `{testTable}` SET received_at='2021-01-01 00:00:00'");
        Check(await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM `{testTable}` PARTITION(p53)") == 2, "연도 경계 ISO 53주 배치");
        await store.SaveAsync(Enumerable.Repeat(testRows[0], 101).ToArray(), timeout.Token);
        Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log WHERE request_id=@requestId", new { requestId }) == 103,
            "100행 초과 SQL 분할 배치 저장");
        var invalid = JsonSerializer.Deserialize<StoredLog>(JsonSerializer.Serialize(testRows[0], Wire.Json), Wire.Json)!;
        invalid.Type = new string('x', 65);
        var dataErrorDetected = false;
        try { await store.SaveAsync(Enumerable.Repeat(testRows[0], 100).Append(invalid).ToArray(), timeout.Token); }
        catch (Exception ex) when (FailureHandling.IsDataError(ex)) { dataErrorDetected = true; }
        Check(dataErrorDetected, "실제 MySQL 데이터 길이 오류 분류");
        Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log WHERE request_id=@requestId", new { requestId }) == 103,
            "분할 INSERT 후반 실패 시 트랜잭션 전체 롤백");
        // 익명 테이블은 시작 시 생성·확인하고 로그인 테이블과 행이 섞이지 않는다.
        var mysqlAnon = new MySqlLogStore(realConfig, NullLogger<MySqlLogStore>.Instance, LogKind.Anonymous);
        await mysqlAnon.InitializeAsync(timeout.Token);
        var mysqlAnonRows = new RecordFactory(realConfig).CreateAnonymous(AnonymousChecks.Request(), 1);
        mysqlAnonRows[0].Type = "logserverd_integration_test";
        try
        {
            await mysqlAnon.SaveAsync(mysqlAnonRows, timeout.Token);
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log_anon WHERE request_id=@id AND anon_id=@anon", new { id = mysqlAnonRows[0].RequestId, anon = mysqlAnonRows[0].AnonId }) == 1 &&
                  await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log WHERE request_id=@id", new { id = mysqlAnonRows[0].RequestId }) == 0, "실제 MySQL 익명 테이블 저장 분리");
            var mixedRejected = false;
            try { await mysqlAnon.SaveAsync(testRows, timeout.Token); } catch (LogDataException) { mixedRejected = true; }
            Check(mixedRejected, "로그인 행은 익명 테이블에 저장하지 않음");
        }
        finally { await db.ExecuteAsync("DELETE FROM game_event_log_anon WHERE request_id=@id", new { id = mysqlAnonRows[0].RequestId }); }
        if (args.Length == 4 && args[2] == "--web-url")
        {
            using var web = new HttpClient { BaseAddress = new Uri(args[3]) };
            web.DefaultRequestHeaders.Add("X-Log-Test-Client", "1");
            var tokenResponse = await web.PostAsJsonAsync("/api/dev-token", new { userId = "1001", app_id = 1 });
            tokenResponse.EnsureSuccessStatusCode();
            using var jwt = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
            var webRequest = Request();
            try
            {
                var sendResponse = await web.PostAsJsonAsync("/api/send", new
                {
                    target = KestrelSettings.Load(args[1])["Kestrel:Endpoints:Http:Url"]!.TrimEnd('/') + "/v1/logs",
                    token = jwt.RootElement.GetProperty("token").GetString(),
                    body = JsonSerializer.Serialize(webRequest, Wire.Json),
                    gzip = true
                });
                sendResponse.EnsureSuccessStatusCode();
                using var sendJson = JsonDocument.Parse(await sendResponse.Content.ReadAsStringAsync());
                Check(sendJson.RootElement.GetProperty("status").GetInt32() == StatusCodes.Status202Accepted, "웹 토큰 발급 → gzip 전송 → 실제 C# API 202");
                Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM game_event_log WHERE request_id=@id AND user_id=1001", new { id = webRequest.RequestId }) == 1,
                    "웹 클라이언트부터 공유 MySQL까지 저장 확인");
            }
            finally
            {
                await db.ExecuteAsync("DELETE FROM game_event_log WHERE request_id=@id AND user_id=1001", new { id = webRequest.RequestId });
            }
        }
    }
    finally
    {
        // 이 실행이 생성한 requestId의 테스트 이벤트와 난수 테이블만 정리한다.
        await db.ExecuteAsync("DELETE FROM game_event_log WHERE request_id=@requestId AND event_id=@id", new { requestId, id = testRows[0].EventId });
        await db.ExecuteAsync($"DROP TABLE IF EXISTS `{testTable}`");
    }
}
await ReliabilityChecks.Run(Check);
await RecoverySafetyChecks.Run(Check);
await RuntimeIdentityChecks.Run(Check);
Console.WriteLine($"ALL PASS ({checks} checks). 테스트 임시 스풀: {tempRoot}");

static LogRequest Request() => new()
{
    RequestId = Wire.NewId(),
    AppId = "1",
    Events = [new()
{ EventId = Wire.NewId(), Type = "stage_clear", ClientTime = DateTimeOffset.UtcNow,
    Payload = JsonSerializer.SerializeToElement(new { stage = 1, message = "한글 로그" }) }]
};
static string Token(ServerConfig config, long exp = 3600, string algorithm = "HS256", string? audience = null,
    string? issuer = null, string scope = "log:write", string? secret = null, long? nbf = null)
{
    static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = algorithm, typ = "JWT" }));
    var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
    {
        sub = "1001",
        app_id = 1,
        scope,
        iss = issuer ?? config.JwtIssuer,
        aud = audience ?? config.JwtAudience,
        exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + exp,
        nbf = nbf ?? 0
    }));
    var signing = header + "." + payload;
    return signing + "." + Encode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret ?? config.JwtSecret), Encoding.ASCII.GetBytes(signing)));
}
sealed class FakeStore : ILogStore
{
    public volatile bool Fail;
    public TaskCompletionSource? Block;
    public TaskCompletionSource? Entered;
    public System.Collections.Concurrent.ConcurrentBag<StoredLog> Saved { get; } = [];
    public async Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
    {
        Entered?.TrySetResult();
        if (Block is { } block) await block.Task.WaitAsync(ct);
        if (Fail) throw new IOException("테스트 DB 장애");
        foreach (var row in rows) Saved.Add(row);
    }
}
sealed class FakeSpool : ILogSpool
{
    public bool Fail;
    public List<StoredLog> Saved { get; } = [];
    public Task WriteAsync(IReadOnlyList<StoredLog> rows)
    {
        if (Fail) throw new IOException("테스트 파일 장애");
        Saved.AddRange(rows);
        return Task.CompletedTask;
    }
}
