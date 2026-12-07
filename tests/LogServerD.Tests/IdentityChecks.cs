using LogServerD;

// 신형 토큰의 공개 식별자 → 내부 키 변환. 게임 DB는 대역으로 대신한다.
static class IdentityChecks
{
    public const string User = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

    public static async Task Run(ServerConfig config, Action<bool, string> check)
    {
        var store = new FakeIdentityStore();
        var resolver = new IdentityResolver(store);
        var resolved = await resolver.ResolveAsync(new TokenIdentity("test-game", User, null), default);
        check(resolved == new LogIdentity(1001, 7), "신형 토큰 app_key·UUID를 내부 키로 변환");
        await resolver.ResolveAsync(new TokenIdentity("test-game", User, null), default);
        check(store.AppQueries == 1 && store.UserQueries == 1, "변환 결과 메모리 캐시");
        check(await resolver.ResolveAsync(new TokenIdentity("other-game", User, null), default) is null, "없는 테넌트 거절");
        check(await resolver.ResolveAsync(new TokenIdentity("test-game", "00000000-0000-0000-0000-000000000000", null), default) is null, "없는 유저 거절");
        store.Users[(7, "00000000-0000-0000-0000-000000000000")] = 1002;
        check(await resolver.ResolveAsync(new TokenIdentity("test-game", "00000000-0000-0000-0000-000000000000", null), default) == new LogIdentity(1002, 7),
            "미존재 결과는 캐시하지 않아 방금 가입한 유저 허용");
        store.Users[(8, User)] = 2001; store.Apps["second-game"] = 8;
        check(await resolver.ResolveAsync(new TokenIdentity("second-game", User, null), default) == new LogIdentity(2001, 8), "같은 UUID도 테넌트별로 따로 변환");
        var before = store.AppQueries;
        var legacy = await resolver.ResolveAsync(new TokenIdentity("1", "1001", new LogIdentity(1001, 1)), default);
        check(legacy == new LogIdentity(1001, 1) && store.AppQueries == before, "구형 숫자 토큰은 게임 DB 없이 통과");
        store.Fail = true;
        var failed = false;
        try { await new IdentityResolver(store).ResolveAsync(new TokenIdentity("test-game", User, null), default); } catch (IdentityLookupException) { failed = true; }
        check(failed, "게임 DB 조회 실패는 인증 실패와 구분");
        store.Fail = false;
        var disabled = new IdentityResolver(new FakeIdentityStore { Enabled = false });
        check(await disabled.ResolveAsync(new TokenIdentity("test-game", User, null), default) is null &&
              await disabled.ResolveAsync(new TokenIdentity("1", "1001", new LogIdentity(1001, 1)), default) is not null, "게임 DB 미설정 시 신형만 거절, 구형 유지");
        check(!new MySqlGameIdentityStore(new ServerConfig()).Enabled &&
              new MySqlGameIdentityStore(new ServerConfig { GameDb = { ConnectionString = "Server=127.0.0.1;Database=game" } }).Enabled, "게임 DB 연결 문자열 유무로 사용 여부 결정");
        var original = Environment.GetEnvironmentVariable("LOGSERVER_GAME_DB_CONNECTION_STRING");
        var file = Path.Combine(Path.GetTempPath(), "LogServerD-gamedb-" + Wire.NewId() + ".json");
        try
        {
            await File.WriteAllTextAsync(file, "{\"jwt_secret\":\"" + config.JwtSecret +
                "\",\"jwt_issuer\":\"i\",\"jwt_audience\":\"a\",\"game_db\":{\"connection_string\":\"Server=json\"}}");
            Environment.SetEnvironmentVariable("LOGSERVER_GAME_DB_CONNECTION_STRING", null);
            check(ServerConfig.Load(file).GameDb.ConnectionString == "Server=json", "JSON game_db.connection_string 읽기");
            Environment.SetEnvironmentVariable("LOGSERVER_GAME_DB_CONNECTION_STRING", "Server=env");
            check(ServerConfig.Load(file).GameDb.ConnectionString == "Server=env", "게임 DB 연결 문자열 환경 변수 우선");
        }
        finally { Environment.SetEnvironmentVariable("LOGSERVER_GAME_DB_CONNECTION_STRING", original); File.Delete(file); }
    }
}

sealed class FakeIdentityStore : IGameIdentityStore
{
    public bool Enabled { get; init; } = true;
    public bool Fail;
    public int AppQueries, UserQueries;
    public Dictionary<string, int> Apps { get; } = new() { ["test-game"] = 7, ["1"] = 99 };
    public Dictionary<(int, string), long> Users { get; } = new() { [(7, IdentityChecks.User)] = 1001 };
    public Task<int?> FindAppIdAsync(string appKey, CancellationToken ct)
    {
        if (Fail) throw new IOException("테스트 게임 DB 장애");
        AppQueries++;
        return Task.FromResult(Apps.TryGetValue(appKey, out var id) ? id : (int?)null);
    }
    public Task<long?> FindUserIdAsync(int appId, string externalUserId, CancellationToken ct)
    {
        if (Fail) throw new IOException("테스트 게임 DB 장애");
        UserQueries++;
        return Task.FromResult(Users.TryGetValue((appId, externalUserId), out var id) ? id : (long?)null);
    }
}
