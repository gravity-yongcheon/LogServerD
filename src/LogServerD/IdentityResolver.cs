using System.Collections.Concurrent;
using Dapper;
using MySqlConnector;

namespace LogServerD;

// 게임 DB의 공개 식별자 → 내부 키 조회. 읽기 전용이며 테스트에서는 대역으로 교체한다.
public interface IGameIdentityStore
{
    // 게임 DB 연결 문자열이 없으면 false. 이때 신형 토큰은 모두 401이다.
    bool Enabled { get; }
    Task<int?> FindAppIdAsync(string appKey, CancellationToken ct);
    Task<long?> FindUserIdAsync(int appId, string externalUserId, CancellationToken ct);
}

public sealed class MySqlGameIdentityStore : IGameIdentityStore, IGameTenantSource
{
    private readonly string? connectionString;

    public MySqlGameIdentityStore(ServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.GameDb.ConnectionString)) return;
        // 로그 DB와 풀을 공유하지 않는다. 조회 두 개뿐이라 작은 풀과 짧은 제한 시간으로 충분하다.
        var builder = new MySqlConnectionStringBuilder(config.GameDb.ConnectionString)
        {
            MaximumPoolSize = 8,
            ConnectionTimeout = 3,
            DefaultCommandTimeout = 3,
            ConnectionLifeTime = 180,
            AllowUserVariables = false
        };
        connectionString = builder.ConnectionString;
    }

    public bool Enabled => connectionString is not null;

    public async Task<int?> FindAppIdAsync(string appKey, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        return await connection.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
            "SELECT id FROM app_tenants WHERE app_key = @appKey AND is_active = 1", new { appKey }, cancellationToken: ct));
    }

    public async Task<long?> FindUserIdAsync(int appId, string externalUserId, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        return await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT id FROM users WHERE app_id = @appId AND external_user_id = @externalUserId",
            new { appId, externalUserId }, cancellationToken: ct));
    }

    // 익명 로그 허용 판단용 전체 목록. 요청마다가 아니라 갱신 주기마다 한 번 읽는다.
    // anonymous_log_enabled는 GameApiCore 마이그레이션이 추가하는 컬럼이다. 없으면 이 조회가 실패하고 익명 경로만 503이다.
    public async Task<IReadOnlyList<GameTenant>> LoadTenantsAsync(CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        return (await connection.QueryAsync<GameTenant>(new CommandDefinition(
            "SELECT id AS Id, app_key AS AppKey, is_active AS IsActive, anonymous_log_enabled AS AnonymousLogEnabled FROM app_tenants",
            cancellationToken: ct))).AsList();
    }

    // 시작 시 연결/권한만 확인한다. 실패해도 로그 수신은 막지 않는다(구형 토큰은 계속 동작).
    public async Task ProbeAsync(CancellationToken ct)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT id, app_key, is_active, anonymous_log_enabled FROM app_tenants LIMIT 0; SELECT id, app_id, external_user_id FROM users LIMIT 0", cancellationToken: ct));
    }
}

// 게임 DB 조회 실패. 401이 아니라 503으로 응답해 클라이언트가 재시도하게 한다.
public sealed class IdentityLookupException(Exception inner) : Exception("게임 DB 식별자 조회 실패", inner);

// 토큰의 식별자를 저장용 내부 키(LogIdentity)로 바꾼다. 구형 숫자 토큰은 DB 없이 그대로 통과한다.
public sealed class IdentityResolver(IGameIdentityStore store, ILogger<IdentityResolver>? logger = null)
{
    private long lastWarning = long.MinValue / 2;
    // 매핑은 바뀌지 않으므로 성공만 캐시한다. 방금 가입한 유저가 바로 보이도록 미존재는 캐시하지 않는다.
    public const int MaxEntries = 100000;
    private readonly ConcurrentDictionary<string, int> apps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(int, string), long> users = new();

    public async Task<LogIdentity?> ResolveAsync(TokenIdentity token, CancellationToken ct)
    {
        // TODO(2026-10-29): 구형 토큰(숫자 sub/app_id) 유예 종료 후 이 분기와 TokenIdentity.Legacy를 제거한다.
        if (token.Legacy is { } legacy) return legacy;
        if (!store.Enabled) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (!apps.TryGetValue(token.AppId, out var appId))
            {
                if (await store.FindAppIdAsync(token.AppId, timeout.Token) is not { } found || found <= 0) return null;
                Remember(apps, token.AppId, appId = found);
            }
            var key = (appId, token.Subject);
            if (!users.TryGetValue(key, out var userId))
            {
                if (await store.FindUserIdAsync(appId, token.Subject, timeout.Token) is not { } found || found <= 0) return null;
                Remember(users, key, userId = found);
            }
            return new LogIdentity(userId, appId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (FailureHandling.Recoverable(ex))
        {
            // 장애 중 요청마다 쌓이지 않게 10초에 한 번만 남긴다.
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastWarning);
            if (now - last > 10000 && Interlocked.CompareExchange(ref lastWarning, now, last) == last)
                logger?.LogWarning(ex, "게임 DB 식별자 조회 실패; 신형 토큰 요청에 503을 반환합니다.");
            throw new IdentityLookupException(ex);
        }
    }

    // 상한을 넘으면 통째로 비운다. 다시 채우는 비용은 조회 한 번이고 메모리는 항상 묶인다.
    private static void Remember<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey key, TValue value) where TKey : notnull
    {
        if (cache.Count >= MaxEntries) cache.Clear();
        cache[key] = value;
    }
}
