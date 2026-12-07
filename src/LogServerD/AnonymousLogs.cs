using System.Collections.Frozen;
using System.Net;

namespace LogServerD;

// 비로그인 익명 로그(POST /v1/logs/anonymous) 전용 부품. 로그인 경로와 슬롯·큐·스풀·테이블을 공유하지 않는다.
// 공유하는 것은 RuntimeState(DB 가용성·종료 상태)와 수신 순번(RecordFactory)뿐이다.

// 게임 DB app_tenants 한 행. 익명 허용 판단에 필요한 값만 읽는다.
public sealed class GameTenant
{
    public int Id { get; set; }
    public string AppKey { get; set; } = "";
    public bool IsActive { get; set; }
    public bool AnonymousLogEnabled { get; set; }
}

// 게임 DB의 테넌트 전체 목록. 읽기 전용이며 테스트에서는 대역으로 교체한다.
public interface IGameTenantSource
{
    // 게임 DB 연결 문자열이 없으면 false. 이때 익명 로그를 허용하는 게임은 없다.
    bool Enabled { get; }
    Task<IReadOnlyList<GameTenant>> LoadTenantsAsync(CancellationToken ct);
}

public enum AnonymousTenantAccess { Unavailable, Denied, Allowed }

// 익명 허용 게임(활성 + anonymous_log_enabled)의 app_key → app_tenants.id 메모리 사본.
// 요청 경로는 이 사본만 본다. 토큰 없는 경로라 임의 appKey를 DB로 보내면 그대로 DB 부하가 된다.
public sealed class AnonymousTenantDirectory(IGameTenantSource source, ILogger<AnonymousTenantDirectory>? logger = null)
{
    private sealed record Snapshot(FrozenDictionary<string, int> Allowed, DateTimeOffset LoadedAt);
    // 사본은 통째로 바꾼다. 읽는 쪽은 한 번 읽은 참조만 쓰므로 락이 없다.
    private volatile Snapshot? current;

    public DateTimeOffset? LoadedAt => current?.LoadedAt;
    public int EnabledTenants => current?.Allowed.Count ?? 0;

    // 비활성·미허용·없는 게임은 모두 Denied다. 응답에서 셋을 구분하지 않아 게임 존재 여부가 드러나지 않는다.
    public AnonymousTenantAccess Find(string appKey, out int appId)
    {
        appId = 0;
        var snapshot = current;
        if (snapshot is null) return AnonymousTenantAccess.Unavailable;
        return snapshot.Allowed.TryGetValue(appKey, out appId) ? AnonymousTenantAccess.Allowed : AnonymousTenantAccess.Denied;
    }

    // 실패하면 직전 사본을 그대로 쓴다. 빈 목록으로 바꾸면 DB 순단 한 번에 모든 게임의 익명 로그가 403이 된다.
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        if (!source.Enabled)
        {
            // 게임 DB가 없으면 허용할 게임도 없다. 503으로 재시도를 유도하지 않고 403으로 확정한다.
            current = new Snapshot(FrozenDictionary<string, int>.Empty, DateTimeOffset.UtcNow);
            return true;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var allowed = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tenant in await source.LoadTenantsAsync(timeout.Token))
                if (tenant.Id > 0 && tenant.IsActive && tenant.AnonymousLogEnabled && Wire.IsAppKey(tenant.AppKey))
                    allowed[tenant.AppKey] = tenant.Id;
            current = new Snapshot(allowed.ToFrozenDictionary(StringComparer.Ordinal), DateTimeOffset.UtcNow);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (FailureHandling.Recoverable(ex))
        {
            logger?.LogWarning(ex, "익명 로그 테넌트 목록 갱신 실패; 직전 목록을 유지합니다. 한 번도 읽지 못했으면 익명 요청은 503입니다. loaded={Loaded}", current is not null);
            return false;
        }
    }
}

// 테넌트 사본을 주기마다 다시 읽는다. 첫 적재 전에는 짧게 재시도해 503 구간을 줄인다.
public sealed class AnonymousTenantRefresher(AnonymousTenantDirectory directory, ServerConfig config) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                var seconds = directory.LoadedAt is null ? Math.Min(5, config.AnonTenantRefreshSeconds) : config.AnonTenantRefreshSeconds;
                await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
                await directory.RefreshAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

// 키별 토큰 버킷. UserRateLimiter와 같은 단조 시계·상한 규칙이다.
public sealed class TokenBucketSet<TKey>(int maxEntries) where TKey : notnull
{
    private sealed class Bucket { public double Tokens; public long Updated; }
    private readonly Dictionary<TKey, Bucket> buckets = [];
    private readonly object sync = new();
    private long lastSweep;

    public int Count { get { lock (sync) return buckets.Count; } }

    public bool Allow(TKey key, double ratePerSecond, int burst)
    {
        var now = Environment.TickCount64;
        lock (sync)
        {
            // 가득 찰 만큼 쉰 버킷은 지워도 새로 만든 버킷과 같다. 그래서 지워도 제한이 풀리지 않는다.
            // 상한에 닿았을 때도 1초에 한 번만 훑어 요청마다 전체를 도는 일을 막는다.
            if (now - lastSweep > 10000 || (buckets.Count >= maxEntries && now - lastSweep > 1000))
            {
                var idle = Math.Max(1000, (long)Math.Ceiling(burst / ratePerSecond * 1000));
                foreach (var stale in buckets.Where(p => now - p.Value.Updated >= idle).Select(p => p.Key).ToArray()) buckets.Remove(stale);
                lastSweep = now;
            }
            if (!buckets.TryGetValue(key, out var bucket))
            {
                // 상한을 넘는 새 키는 거절한다. 메모리는 항상 묶인다.
                if (buckets.Count >= maxEntries) return false;
                buckets[key] = bucket = new Bucket { Tokens = burst, Updated = now };
            }
            bucket.Tokens = Math.Min(burst, bucket.Tokens + (now - bucket.Updated) * ratePerSecond / 1000);
            bucket.Updated = now;
            if (bucket.Tokens < 1) return false;
            bucket.Tokens--;
            return true;
        }
    }
}

// 익명 경로의 IP별·게임별 속도 제한. 인스턴스별 로컬 제한이며 전역 DDoS 방어가 아니다.
// IP는 Connection.RemoteIpAddress다. 프록시 뒤에서는 ForwardedHeaders를 설정하지 않으면 모든 클라이언트가 한 IP로 묶인다.
public sealed class AnonymousRateLimiter(ServerConfig config)
{
    public const int MaxAddresses = 100000;
    public const int MaxTenants = 100000;
    private readonly TokenBucketSet<IPAddress> addresses = new(MaxAddresses);
    private readonly TokenBucketSet<int> tenants = new(MaxTenants);

    public int TrackedAddresses => addresses.Count;

    public bool AllowAddress(IPAddress? address)
    {
        // IPv4 연결이 IPv6 소켓으로 들어오면 매핑 주소가 된다. 같은 클라이언트를 한 버킷으로 센다.
        var key = address is null ? IPAddress.None : address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return addresses.Allow(key, config.AnonIpRatePerSecond, config.AnonIpBurst);
    }

    public bool AllowTenant(int appId) => tenants.Allow(appId, config.AnonTenantRatePerSecond, config.AnonTenantBurst);
}

// 익명 경로의 요청 쪽 자원(슬롯·대기실·큐). 로그인 경로의 AdmissionGate/IngestionQueue와 별도 인스턴스다.
public sealed class AnonymousPipeline : IDisposable
{
    public ServerConfig Config { get; }
    public AdmissionGate Gate { get; }
    public IngestionQueue Queue { get; }

    public AnonymousPipeline(ServerConfig config)
    {
        Config = config.ForAnonymous();
        Gate = new AdmissionGate(Config);
        Queue = new IngestionQueue(Config);
    }

    // 같은 BatchWorker 클래스의 익명 인스턴스. 이 경로의 큐와 익명 저장소·스풀만 넘긴다.
    public BatchWorker CreateBatchWorker(ILogStore store, ILogSpool spool, RuntimeState state, ILogger<BatchWorker> logger) =>
        new(Queue, store, spool, Config, state, logger, LogKind.Anonymous);

    public void Dispose() => Gate.Dispose();
}

// 익명 경로의 저장 쪽 자원. game_event_log_anon 저장소와 {spool_dir}/anonymous 스풀이다.
// DB 시도 슬롯(ResilientLogStore)도 따로 둬서 익명 저장이 로그인 저장의 DB 시도 슬롯을 차지하지 않는다.
public sealed class AnonymousStorage : IDisposable
{
    public MySqlLogStore Database { get; }
    public ILogStore Store { get; }
    public FileSpool Spool { get; }

    public AnonymousStorage(ServerConfig config, RuntimeState state, ILoggerFactory loggers)
    {
        Database = new MySqlLogStore(config, loggers.CreateLogger<MySqlLogStore>(), LogKind.Anonymous);
        Store = new ResilientLogStore(Database, config, state);
        Spool = new FileSpool(config, loggers.CreateLogger<FileSpool>(), state, LogKind.Anonymous);
    }

    public void Dispose() => Spool.Dispose();
}
