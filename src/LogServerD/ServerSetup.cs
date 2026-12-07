namespace LogServerD;

public static class ServerSetup
{
    // 사용자 정의 --config만 분리하고 나머지 인자는 ASP.NET Core에 전달한다.
    public static (string ConfigPath, string[] HostArgs) ParseArguments(string[] args)
    {
        var index = Array.IndexOf(args, "--config");
        if (index >= 0 && (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--")))
            throw new ArgumentException("--config 뒤에 appsettings.json 또는 appsettings.dev.json 경로를 지정하세요.");
        var path = index >= 0 ? args[index + 1] : "appsettings.json";
        var hostArgs = index >= 0 ? args.Where((_, i) => i != index && i != index + 1).ToArray() : args;
        return (path, hostArgs);
    }

    // 서버 구성만 등록한다. DB 접속과 스풀 검사는 Build 이후 초기화 단계에서 수행한다.
    public static void AddLogServer(this WebApplicationBuilder builder, ServerConfig config, IConfiguration endpoints)
    {
        // 기존 ILogger 호출을 log4net 콘솔/파일 출력으로 연결한다. 운영 로그는 스풀과 분리한다.
        ServerLogging.AddProvider(builder.Logging);
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Configure(endpoints.GetSection("Kestrel"), reloadOnChange: false);
            o.Limits.MaxRequestBodySize = config.MaxBodyBytes;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
            o.Limits.MaxRequestHeaderCount = 32;
            o.Limits.MaxRequestHeadersTotalSize = 16384;
        });
        RegisterServices(builder.Services, config);
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
        {
            if (config.AllowedOrigins.Length > 0) policy.WithOrigins(config.AllowedOrigins).WithMethods("POST")
                .WithHeaders("Authorization", "Content-Type", "Content-Encoding").WithExposedHeaders("Retry-After");
        }));
    }

    private static void RegisterServices(IServiceCollection services, ServerConfig config)
    {
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(60));
        services.AddSingleton(config);
        services.AddSingleton<RuntimeState>();
        services.AddSingleton<MySqlLogStore>();
        services.AddSingleton<ILogStore>(s => new ResilientLogStore(s.GetRequiredService<MySqlLogStore>(), config, s.GetRequiredService<RuntimeState>()));
        services.AddSingleton<FileSpool>();
        services.AddSingleton<ILogSpool>(s => s.GetRequiredService<FileSpool>());
        services.AddSingleton<AdmissionGate>();
        services.AddSingleton<TokenVerifier>();
        services.AddSingleton<MySqlGameIdentityStore>();
        services.AddSingleton<IGameIdentityStore>(s => s.GetRequiredService<MySqlGameIdentityStore>());
        services.AddSingleton<IdentityResolver>();
        services.AddSingleton<UserRateLimiter>();
        services.AddSingleton<RecordFactory>();
        services.AddSingleton<IngestionQueue>();
        services.AddHostedService<BatchWorker>();
        services.AddHostedService<RecoveryWorker>();
        services.AddHostedService<StorageWatchdog>();
        // 비로그인 익명 경로. 같은 클래스의 두 번째 인스턴스라 AddHostedService(같은 타입 중복 무시)가 아니라 직접 등록한다.
        services.AddSingleton<IGameTenantSource>(s => s.GetRequiredService<MySqlGameIdentityStore>());
        services.AddSingleton<AnonymousTenantDirectory>();
        services.AddSingleton<AnonymousRateLimiter>();
        services.AddSingleton<AnonymousPipeline>();
        services.AddSingleton<AnonymousStorage>();
        services.AddSingleton<IHostedService>(s =>
        {
            var storage = s.GetRequiredService<AnonymousStorage>();
            return s.GetRequiredService<AnonymousPipeline>().CreateBatchWorker(storage.Store, storage.Spool,
                s.GetRequiredService<RuntimeState>(), s.GetRequiredService<ILogger<BatchWorker>>());
        });
        services.AddSingleton<IHostedService>(s =>
        {
            var storage = s.GetRequiredService<AnonymousStorage>();
            return new RecoveryWorker(storage.Spool, storage.Store, config, s.GetRequiredService<RuntimeState>(), s.GetRequiredService<ILogger<RecoveryWorker>>());
        });
        services.AddHostedService<AnonymousTenantRefresher>();
    }
}
