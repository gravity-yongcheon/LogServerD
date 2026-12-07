using System.Text.Json;

namespace LogServerD;

public static class ServerLogging
{
    // 다른 환경 JSON의 Logging 섹션을 합치지 않고 선택 파일/환경 변수/실행 인자만 읽는다.
    public static IConfigurationRoot LoadSettings(string path, string[] hostArgs) =>
        new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(path), optional: false, reloadOnChange: false)
            .AddEnvironmentVariables().AddCommandLine(hostArgs).Build();

    public static void ApplySelectedSettings(WebApplicationBuilder builder, IConfiguration settings)
    {
        builder.Services.Configure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.Information;
        });
        builder.Logging.AddConfiguration(settings.GetSection("Logging"));
    }

    public static void AddProvider(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        log4net.GlobalContext.Properties["LogDirectory"] = Path.GetFullPath("logs");
        log4net.GlobalContext.Properties["ServerId"] = new ServerConfig().ServerId;
        var path = Path.GetFullPath("log4net.config");
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "log4net.config");
        logging.AddLog4Net(path, watch: false);
    }

    // 오류 원문에 비밀 설정이 섞일 수 있어 예외 종류와 발생 위치만 기록한다.
    public static void WriteFatal(string stage, Exception error)
    {
        var json = error as JsonException ?? error.InnerException as JsonException;
        var detail = $"서버 시작/실행 실패 stage={stage} exception={error.GetType().FullName} json_line={json?.LineNumber} json_byte={json?.BytePositionInLine} stack={error.StackTrace}";
        Console.Error.WriteLine(detail);
        try
        {
            using var factory = LoggerFactory.Create(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                AddProvider(logging);
            });
            factory.CreateLogger("LogServerD.Startup").LogCritical("{StartupFailure}", detail);
        }
        catch (Exception loggingError)
        {
            Console.Error.WriteLine($"시작 오류 파일 기록 실패 exception={loggingError.GetType().FullName}");
        }
    }
}
