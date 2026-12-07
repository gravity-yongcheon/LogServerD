using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LogServerD;
using Microsoft.Extensions.Logging.Abstractions;

static class SpoolMountChecks
{
    public static async Task Run(string mountPath, Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux에서 실행하세요.");
        mountPath = Path.GetFullPath(mountPath);
        if (!Directory.Exists(mountPath)) throw new DirectoryNotFoundException(mountPath);
        var rootFree = await FreeBytes("/");
        var mountFree = await FreeBytes(mountPath);
        // 루트 용량으로 잘못 판정하면 쓰기가 허용되는 조건을 만들어 회귀를 검출한다.
        if (rootFree - mountFree < 32 * 1024 * 1024)
            throw new InvalidOperationException("루트보다 여유 공간이 32MiB 이상 적은 별도 마운트를 지정하세요. 예: /dev/shm");
        var threshold = mountFree + (rootFree - mountFree) / 2;
        var testRoot = Path.Combine(mountPath, "LogServerD-mount-" + Wire.NewId());
        var linkRoot = Path.Combine(Path.GetTempPath(), "LogServerD-link-" + Wire.NewId());
        Directory.CreateDirectory(testRoot);
        Directory.CreateDirectory(linkRoot);
        try
        {
            var nested = Path.Combine(testRoot, "한글 공백", "spool");
            Directory.CreateDirectory(nested);
            await Verify(nested, threshold, check, "별도 마운트 하위 경로");
            var link = Path.Combine(linkRoot, "spool-link");
            Directory.CreateSymbolicLink(link, nested);
            try { await Verify(link, threshold, check, "다른 파일시스템을 가리키는 심볼릭 링크"); }
            finally { Directory.Delete(link); } // 링크만 삭제하고 대상 디렉터리는 아래에서 별도로 정리한다.
        }
        finally
        {
            // 사용자가 지정한 마운트 자체가 아니라 이 테스트에서 만든 고유 하위 폴더만 삭제한다.
            Directory.Delete(testRoot, recursive: true);
            Directory.Delete(linkRoot);
        }
    }

    private static async Task Verify(string path, long threshold, Action<bool, string> check, string label)
    {
        var config = new ServerConfig { SpoolDir = path, SpoolMinFreeBytes = threshold };
        var state = new RuntimeState(config);
        using var spool = new FileSpool(config, NullLogger<FileSpool>.Instance, state);
        var pending = Path.Combine(path, "pending");
        var before = await FreeBytes(pending);
        spool.RefreshSnapshot();
        var after = await FreeBytes(pending);
        var status = JsonSerializer.SerializeToElement(state.Describe(0), Wire.Json);
        var reported = status.GetProperty("spool").GetProperty("diskFreeBytes").GetInt64();
        check(reported >= Math.Min(before, after) - 1024 * 1024 && reported <= Math.Max(before, after) + 1024 * 1024,
            label + ": 상태 API 디스크 여유가 df 측정과 일치");
        StoredLog[] rows = [new() { RequestId = Wire.NewId(), EventId = Wire.NewId(), AppId = 1,
            UserId = 1001, ServerId = "test", Type = "test", Seq = 1,
            ReceivedAt = DateTimeOffset.UtcNow, Payload = JsonSerializer.SerializeToElement(new { test = true }) }];
        var denied = false;
        try { await spool.WriteAsync(rows); } catch (IOException) { denied = true; }
        check(denied && !Directory.EnumerateFiles(pending).Any(), label + ": 루트에 공간이 있어도 대상 볼륨 기준으로 쓰기 거절");
        config.SpoolMinFreeBytes = 0;
        await spool.WriteAsync(rows);
        var ready = Directory.GetFiles(pending, "*.ready").Single();
        check((await FileSpool.ReadAsync(ready))[0].EventId == rows[0].EventId, label + ": 공간 조건 충족 시 정상 파일 저장");
        File.Delete(ready);
        Directory.Delete(pending);
        try
        {
            var failed = false;
            try { await spool.WriteAsync(rows); } catch (IOException) { failed = true; }
            check(failed, label + ": 대상 경로 조회 실패 시 루트 용량으로 대체하지 않음");
        }
        finally { Directory.CreateDirectory(pending); }
    }

    // 구현과 독립적인 OS 명령으로 실제 경로의 사용 가능 바이트 수를 확인한다.
    private static async Task<long> FreeBytes(string path)
    {
        var start = new ProcessStartInfo("df") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-B1", "--output=avail", "--", path }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("df 실행 실패");
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("df 실패: " + error);
        return long.Parse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim(), CultureInfo.InvariantCulture);
    }
}
