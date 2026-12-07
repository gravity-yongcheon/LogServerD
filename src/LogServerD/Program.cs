using LogServerD;

// 설정 단계도 최상위 예외 처리에 포함해 시작 실패를 파일에 기록한다.
var stage = "arguments";
try
{
    var (configPath, hostArgs) = ServerSetup.ParseArguments(args);
    stage = "configuration";
    var config = ServerConfig.Load(configPath);
    using var endpoints = KestrelSettings.Load(configPath);
    using var loggingSettings = (ConfigurationRoot)ServerLogging.LoadSettings(configPath, hostArgs);
    stage = "host_build";
    var builder = WebApplication.CreateBuilder(hostArgs);
    ServerLogging.ApplySelectedSettings(builder, loggingSettings);
    builder.AddLogServer(config, endpoints);

    await using var app = builder.Build();
    stage = "storage_initialization";
    if (!await app.InitializeLogServerAsync(config))
    {
        Environment.ExitCode = 1;
        return;
    }
    app.UseLogErrors();
    app.UseCors();
    app.MapLogEndpoints();
    using var shutdown = app.RegisterLogServerShutdown();
    stage = "host_run";
    await app.RunAsync();
}
catch (Exception error) when (FailureHandling.Recoverable(error))
{
    Environment.ExitCode = 1;
    ServerLogging.WriteFatal(stage, error);
}
