using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using LogServerD;
using Microsoft.Extensions.Logging.Abstractions;

static class RuntimeIdentityChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var config = new ServerConfig();
        var id = config.ServerId;
        check(Wire.IsId(id) && id == id.ToLowerInvariant(), "실행 ID는 하이픈 없는 소문자 32자리 GUID");
        check(new ServerConfig().ServerId == id, "설정 객체를 다시 만들어도 같은 프로세스 ID 유지");
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var old = JsonSerializer.Deserialize<ServerConfig>("{\"server_id\":\"old-fixed-server\"}", jsonOptions)!;
        check(old.ServerId == id, "기존 JSON의 고정 server_id로 실행 ID를 덮어쓰지 못함");
        check(!JsonSerializer.SerializeToElement(config, jsonOptions).TryGetProperty("server_id", out _), "실행 ID를 설정 JSON에 직렬화하지 않음");
        var state = JsonSerializer.SerializeToElement(new RuntimeState(config).Describe(0), Wire.Json);
        check(state.GetProperty("serverId").GetString() == id, "운영 상태에 실제 실행 ID 표시");
        var child1 = await ChildId(); var child2 = await ChildId();
        check(Wire.IsId(child1) && Wire.IsId(child2) && child1 != id && child2 != id && child1 != child2,
            "별도 프로세스 실행마다 새로운 GUID 생성");

        config.SpoolDir = Path.Combine(Path.GetTempPath(), "LogServerD-id-" + Wire.NewId());
        config.SpoolMinFreeBytes = 0;
        using var spool = new FileSpool(config, NullLogger<FileSpool>.Instance);
        StoredLog[] rows = [new() { EventId = Wire.NewId(), RequestId = Wire.NewId(), AppId = 1,
            UserId = 1001, ServerId = "legacy-server-name", Seq = 42, Type = "test", ReceivedAt = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.SerializeToElement(new { test = true }) }];
        await spool.WriteAsync(rows);
        var restored = await FileSpool.ReadAsync(Directory.GetFiles(Path.Combine(config.SpoolDir, "pending"), "*.ready").Single());
        check(restored[0].ServerId == "legacy-server-name" && restored[0].Seq == 42, "이전 스풀의 서버 ID·순번 보존");
        var store = new RecordingStore(); await spool.RecoverAsync(store, 5000, default);
        check(store.Id == "legacy-server-name", "DB 복구에도 현재 ID가 아닌 파일의 기존 ID 사용");
    }

    private static async Task<string> ChildId()
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--print-server-id");
        using var process = Process.Start(start) ?? throw new IOException("실행 ID 검증 프로세스 시작 실패");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException(await error);
            return (await output).Trim();
        }
        finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
    }

    private sealed class RecordingStore : ILogStore
    {
        public string? Id;
        public Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct) { Id = rows[0].ServerId; return Task.CompletedTask; }
    }
}
