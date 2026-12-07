using System.Net;
using System.Text.Json;
using LogServerD;
using Microsoft.Extensions.Logging.Abstractions;

// 비로그인 익명 로그 경로. 설정·검증·테넌트 사본·속도 제한·스풀 분리를 DB 없이 확인한다.
static class AnonymousChecks
{
    public static async Task Run(ServerConfig config, Action<bool, string> check)
    {
        var defaults = new ServerConfig();
        check(defaults.AnonMaxEvents == 20 && defaults.AnonMaxPayloadBytes == 4096 && defaults.AnonMaxBodyBytes == 65536 &&
              defaults.AnonInflight == 200 && defaults.AnonWaiters == 200 && defaults.AnonTenantRefreshSeconds == 30 &&
              defaults.AnonTenantRatePerSecond == 2000 && defaults.AnonTenantBurst == 5000 &&
              defaults.AnonIpRatePerSecond == 50 && defaults.AnonIpBurst == 200, "익명 설정 기본값");
        foreach (var (name, change) in new (string, Action<ServerConfig>)[]
        {
            ("anon_max_events 0", c => c.AnonMaxEvents = 0), ("anon_max_events 101", c => c.AnonMaxEvents = 101),
            ("anon_max_payload_bytes 16385", c => c.AnonMaxPayloadBytes = 16385), ("anon_max_body_bytes 0", c => c.AnonMaxBodyBytes = 0),
            ("anon_inflight 0", c => c.AnonInflight = 0), ("anon_waiters -1", c => c.AnonWaiters = -1),
            ("anon_tenant_refresh_seconds 0", c => c.AnonTenantRefreshSeconds = 0), ("anon_ip_rate_per_second 0", c => c.AnonIpRatePerSecond = 0),
            ("anon_tenant_rate_per_second NaN", c => c.AnonTenantRatePerSecond = double.NaN), ("anon_ip_burst 0", c => c.AnonIpBurst = 0)
        })
        {
            var bad = Valid(); change(bad);
            var rejected = false;
            try { bad.Validate(); } catch (InvalidOperationException) { rejected = true; }
            check(rejected, "익명 설정 범위 거절: " + name);
        }
        var original = Valid();
        var anonymousConfig = original.ForAnonymous();
        check(anonymousConfig.Inflight == original.AnonInflight && anonymousConfig.Waiters == original.AnonWaiters &&
              original.Inflight == 500 && anonymousConfig.SpoolDir == original.SpoolDir, "익명 파이프라인 설정 사본은 슬롯만 분리");
        string[] keys = ["anon_max_events", "anon_max_payload_bytes", "anon_max_body_bytes", "anon_inflight", "anon_waiters",
            "anon_tenant_refresh_seconds", "anon_tenant_rate_per_second", "anon_tenant_burst", "anon_ip_rate_per_second", "anon_ip_burst"];
        foreach (var file in new[] { "appsettings.json", "appsettings.dev.json", "appsettings.docker.json" })
        {
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file));
            check(keys.All(k => json.RootElement.TryGetProperty(k, out _)), "익명 설정 키 기재: " + file);
            var loaded = JsonSerializer.Deserialize<ServerConfig>(json.RootElement.GetRawText(),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;
            check(loaded.AnonMaxEvents == 20 && loaded.AnonIpBurst == 200 && loaded.AnonTenantRefreshSeconds == 30, "익명 설정 snake_case 읽기: " + file);
        }

        // 요청 검증
        check(Request().Validate(config) is null, "익명 요청 정상 검증");
        var numericRejected = false;
        try { JsonSerializer.Deserialize<AnonymousLogRequest>(JsonSerializer.Serialize(Request(), Wire.Json).Replace("\"appId\":\"test-game\"", "\"appId\":7"), Wire.Json); }
        catch (JsonException) { numericRejected = true; }
        check(numericRejected, "익명 요청 JSON 숫자 appId 거절");
        foreach (var badApp in new[] { "7", "", "Test-Game", "-game" })
        { var r = Request(); r.AppId = badApp; check(r.Validate(config) is not null, "익명 요청 appId 형식 거절: " + badApp); }
        foreach (var anonId in new[] { "", "abc", new string('g', 32), new string('a', 33), "3f2504e0-4f89-41d3-9a0c-0305e82c3301" })
        { var r = Request(); r.AnonId = anonId; check(r.Validate(config) is not null, "익명 요청 anonId 형식 거절: " + anonId); }
        var upper = Request(); upper.AnonId = upper.AnonId.ToUpperInvariant();
        var rows = new RecordFactory(config).CreateAnonymous(upper, 7);
        check(upper.Validate(config) is null && rows.All(r => r.AnonId == upper.AnonId.ToLowerInvariant() && r.UserId == 0 && r.AppId == 7),
            "익명 행은 anonId 소문자·user_id 0·내부 app_id로 생성");
        var many = Request(); many.Events = Enumerable.Range(0, 21).Select(_ => Event()).ToList();
        check(many.Validate(config) is not null, "익명 이벤트 개수 상한(20) 초과 거절");
        many.Events.RemoveAt(0);
        check(many.Validate(config) is null, "익명 이벤트 20개 허용");
        var large = Request(); large.Events[0].Payload = Payload(4097);
        check(large.Validate(config) is not null, "익명 payload 상한(4096바이트) 초과 거절");
        large.Events[0].Payload = Payload(4096);
        check(large.Validate(config) is null, "익명 payload 4096바이트 허용");
        var mainRequest = new LogRequest { RequestId = Wire.NewId(), AppId = "test-game", Events = [Event()] };
        mainRequest.Events[0].Payload = Payload(16384);
        check(mainRequest.Validate(config) is null, "로그인 요청 payload 상한(16KiB)은 그대로");
        var mainRow = new RecordFactory(config).Create(mainRequest, new LogIdentity(1001, 7));
        check(!JsonSerializer.SerializeToElement(mainRow[0], Wire.Json).TryGetProperty("anonId", out _) &&
              JsonSerializer.SerializeToElement(rows[0], Wire.Json).TryGetProperty("anonId", out _), "로그인 행 스풀 형식에 anonId 미출력");

        // 테넌트 메모리 사본
        var source = new FakeTenantSource();
        var directory = new AnonymousTenantDirectory(source);
        check(directory.Find("test-game", out _) == AnonymousTenantAccess.Unavailable && source.Loads == 0, "첫 적재 전에는 사용 불가(503) 상태");
        check(await directory.RefreshAsync(default) && directory.Find("test-game", out var appId) == AnonymousTenantAccess.Allowed && appId == 7, "익명 허용 게임 내부 키 확인");
        check(directory.Find("closed-game", out _) == AnonymousTenantAccess.Denied, "익명 미허용 게임 거절");
        check(directory.Find("inactive-game", out _) == AnonymousTenantAccess.Denied, "비활성 게임 거절");
        check(directory.Find("no-such-game", out _) == AnonymousTenantAccess.Denied, "없는 게임 거절");
        for (var i = 0; i < 100; i++) directory.Find("random-" + i, out _);
        check(source.Loads == 1, "요청 판정은 DB를 조회하지 않음");
        source.Fail = true;
        check(!await directory.RefreshAsync(default) && directory.Find("test-game", out appId) == AnonymousTenantAccess.Allowed && appId == 7,
            "테넌트 목록 갱신 실패 시 직전 사본 유지");
        source.Fail = false;
        source.Tenants[1].AnonymousLogEnabled = true;
        source.Tenants[0].AnonymousLogEnabled = false;
        await directory.RefreshAsync(default);
        check(directory.Find("closed-game", out appId) == AnonymousTenantAccess.Allowed && appId == 8 &&
              directory.Find("test-game", out _) == AnonymousTenantAccess.Denied, "갱신 후 허용 플래그 변경 반영");
        var failing = new AnonymousTenantDirectory(new FakeTenantSource { Fail = true });
        check(!await failing.RefreshAsync(default) && failing.Find("test-game", out _) == AnonymousTenantAccess.Unavailable, "한 번도 못 읽으면 계속 사용 불가");
        var disabled = new AnonymousTenantDirectory(new FakeTenantSource { Enabled = false });
        check(await disabled.RefreshAsync(default) && disabled.Find("test-game", out _) == AnonymousTenantAccess.Denied, "게임 DB 미설정 시 모든 게임 거절");

        // 속도 제한
        var limits = Valid(); limits.AnonIpBurst = 2; limits.AnonIpRatePerSecond = 0.01; limits.AnonTenantBurst = 1; limits.AnonTenantRatePerSecond = 0.01;
        var limiter = new AnonymousRateLimiter(limits);
        var ip = IPAddress.Parse("203.0.113.5");
        check(limiter.AllowAddress(ip) && limiter.AllowAddress(ip) && !limiter.AllowAddress(ip), "IP별 순간 허용량 초과 거절");
        check(!limiter.AllowAddress(IPAddress.Parse("::ffff:203.0.113.5")) && limiter.AllowAddress(IPAddress.Parse("203.0.113.6")),
            "IPv4 매핑 주소는 같은 IP로 세고 다른 IP는 별도");
        check(limiter.AllowTenant(7) && !limiter.AllowTenant(7) && limiter.AllowTenant(8), "게임별 속도 제한");
        var bounded = new TokenBucketSet<int>(2);
        check(bounded.Allow(1, 0.01, 1) && bounded.Allow(2, 0.01, 1) && !bounded.Allow(3, 0.01, 1) && bounded.Count == 2, "속도 제한 버킷 수 상한");

        // 경로별 상태 분리
        var state = new RuntimeState(Valid());
        state.WorkerRunning(true, LogKind.Anonymous);
        check(!state.Ready && state.AnonymousReady, "익명 워커 상태가 로그인 readiness를 바꾸지 않음");
        state.WorkerRunning(true);
        state.WorkerRunning(false, LogKind.Anonymous);
        check(state.Ready && !state.AnonymousReady, "익명 워커 정지는 로그인 경로에 영향 없음");

        // 익명 테이블 DDL
        var ddl = MySqlLogStore.AnonymousSchemaSql();
        check(ddl.Contains("CREATE TABLE IF NOT EXISTS game_event_log_anon (") && !ddl.Contains("user_id") &&
              ddl.Contains("anon_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL") &&
              ddl.Contains("KEY ix_anon_time(app_id,anon_id,received_at)") && ddl.Contains("KEY ix_type_time(app_id,event_type,received_at)") &&
              ddl.Contains("KEY ix_ingest(server_id,seq)") && ddl.Contains("PRIMARY KEY(id,received_at)"), "익명 테이블 DDL 컬럼·인덱스");
        check(ddl.Split("COMMENT '").Length - 1 == 12 && ddl.Split("VALUES IN (").Length - 1 == 53, "익명 테이블 12개 컬럼 한글 주석·53주 파티션");
        check(MySqlLogStore.AnonymousColumns.Split(',').Length == 11 && !MySqlLogStore.AnonymousColumns.Contains("user_id") &&
              new MySqlLogStore(Valid(), NullLogger<MySqlLogStore>.Instance, LogKind.Anonymous).TableName == "game_event_log_anon" &&
              new MySqlLogStore(Valid(), NullLogger<MySqlLogStore>.Instance).TableName == "game_event_log", "경로별 저장 테이블 분리");

        await SpoolSeparation(rows, mainRow, check);
    }

    // 두 경로의 스풀은 디렉터리·.lock이 따로이고, 다른 경로의 파일은 복구하지 않고 격리한다.
    private static async Task SpoolSeparation(StoredLog[] anonymousRows, StoredLog[] mainRows, Action<bool, string> check)
    {
        var config = Valid();
        config.SpoolDir = Path.Combine(Path.GetTempPath(), "LogServerD-anon-spool-" + Wire.NewId());
        config.SpoolMinFreeBytes = 0;
        using var main = new FileSpool(config, NullLogger<FileSpool>.Instance);
        using var anonymous = new FileSpool(config, NullLogger<FileSpool>.Instance, kind: LogKind.Anonymous);
        var mainPending = Path.Combine(config.SpoolDir, "pending");
        var anonPending = Path.Combine(config.SpoolDir, "anonymous", "pending");
        check(anonymous.Root == Path.GetFullPath(Path.Combine(config.SpoolDir, "anonymous")) && File.Exists(Path.Combine(anonymous.Root, ".lock")),
            "익명 스풀은 {spool_dir}/anonymous 별도 디렉터리·잠금");
        await anonymous.WriteAsync(anonymousRows);
        await main.WriteAsync(mainRows);
        check(Directory.GetFiles(anonPending, "*.ready").Length == 1 && Directory.GetFiles(mainPending, "*.ready").Length == 1, "경로별 스풀 파일 위치 분리");
        var mainStore = new CapturingStore();
        var anonStore = new CapturingStore();
        await main.RecoverAsync(mainStore, 1000, default);
        check(mainStore.Rows.Count == mainRows.Length && mainStore.Rows.All(r => r.AnonId is null && r.UserId == 1001) &&
              Directory.GetFiles(anonPending, "*.ready").Length == 1, "로그인 스풀 복구는 익명 파일을 건드리지 않음");
        await anonymous.RecoverAsync(anonStore, 1000, default);
        check(anonStore.Rows.Count == anonymousRows.Length && anonStore.Rows.All(r => r.AnonId is not null && r.UserId == 0) &&
              !Directory.GetFiles(anonPending, "*.ready").Any(), "익명 스풀은 익명 저장소로만 복구");

        // 파일을 잘못된 디렉터리로 옮겨도 다른 테이블로 들어가지 않는다.
        await anonymous.WriteAsync(anonymousRows);
        var stray = Directory.GetFiles(anonPending, "*.ready").Single();
        File.Move(stray, Path.Combine(mainPending, Path.GetFileName(stray)));
        await main.WriteAsync(mainRows);
        var strayMain = Directory.GetFiles(mainPending, "*.ready").Single(p => Path.GetFileName(p) != Path.GetFileName(stray));
        File.Move(strayMain, Path.Combine(anonPending, Path.GetFileName(strayMain)));
        mainStore.Rows.Clear(); anonStore.Rows.Clear();
        await main.RecoverAsync(mainStore, 1000, default);
        await anonymous.RecoverAsync(anonStore, 1000, default);
        check(mainStore.Rows.Count == 0 && anonStore.Rows.Count == 0 &&
              Directory.GetFiles(Path.Combine(config.SpoolDir, "corrupt")).Length == 1 &&
              Directory.GetFiles(Path.Combine(config.SpoolDir, "anonymous", "corrupt")).Length == 1, "다른 경로 스풀 파일은 복구하지 않고 격리");
        var mainRead = false;
        try { await FileSpool.ReadAsync(Directory.GetFiles(Path.Combine(config.SpoolDir, "corrupt")).Single()); } catch (InvalidDataException) { mainRead = true; }
        check(mainRead && (await FileSpool.ReadAsync(Directory.GetFiles(Path.Combine(config.SpoolDir, "corrupt")).Single(), LogKind.Anonymous)).All(r => r.AnonId is not null),
            "격리된 익명 파일은 익명 형식으로 그대로 보존");
    }

    private static ServerConfig Valid() => new() { JwtSecret = "test", JwtIssuer = "test", JwtAudience = "test", SpoolDir = Path.GetTempPath() };
    private static JsonElement Payload(int bytes) => JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["x"] = new string('a', bytes - 8) });
    private static LogEvent Event() => new() { EventId = Wire.NewId(), Type = "title_view", ClientTime = DateTimeOffset.UtcNow,
        Payload = JsonSerializer.SerializeToElement(new { screen = "title", message = "한글 로그" }) };
    public static AnonymousLogRequest Request() => new() { RequestId = Wire.NewId(), AppId = "test-game", AnonId = Wire.NewId(), Events = [Event()] };

    private sealed class CapturingStore : ILogStore
    {
        public List<StoredLog> Rows { get; } = [];
        public Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct) { Rows.AddRange(rows); return Task.CompletedTask; }
    }
}

sealed class FakeTenantSource : IGameTenantSource
{
    public bool Enabled { get; init; } = true;
    public bool Fail;
    public int Loads;
    public List<GameTenant> Tenants { get; } =
    [
        new() { Id = 7, AppKey = "test-game", IsActive = true, AnonymousLogEnabled = true },
        new() { Id = 8, AppKey = "closed-game", IsActive = true, AnonymousLogEnabled = false },
        new() { Id = 9, AppKey = "inactive-game", IsActive = false, AnonymousLogEnabled = true }
    ];
    public Task<IReadOnlyList<GameTenant>> LoadTenantsAsync(CancellationToken ct)
    {
        if (Fail) throw new IOException("테스트 게임 DB 장애");
        Loads++;
        return Task.FromResult<IReadOnlyList<GameTenant>>(Tenants.Select(t => new GameTenant
        { Id = t.Id, AppKey = t.AppKey, IsActive = t.IsActive, AnonymousLogEnabled = t.AnonymousLogEnabled }).ToList());
    }
}
