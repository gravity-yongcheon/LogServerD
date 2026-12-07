using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LogServerD;

public interface ILogSpool
{
    Task WriteAsync(IReadOnlyList<StoredLog> rows);
}

public sealed class FileSpool : ILogSpool, IDisposable
{
    public const int MaxFileBytes = 128 * 1024 * 1024;
    // 직렬화 시 유니코드 이스케이프로 크기가 늘어날 수 있어 이벤트 수가 아닌 실제 바이트로 나눈다.
    public const int TargetDataBytes = 16 * 1024 * 1024;
    private readonly string root;
    private readonly string pending;
    private readonly string corrupt;
    private readonly string blocked;
    private readonly ServerConfig config;
    private readonly RuntimeState state;
    private readonly SemaphoreSlim fileMaintenance = new(1, 1);
    private string recoveryCursor = "", maintenanceCursor = "";
    private readonly FileStream lease;
    private readonly SemaphoreSlim recovery = new(1, 1);
    private readonly ILogger<FileSpool> logger;
    // 익명 스풀 하위 디렉터리 이름. 로그인 스풀은 pending/corrupt/blocked만 훑으므로 이 디렉터리를 건드리지 않는다.
    public const string AnonymousDirectory = "anonymous";
    public LogKind Kind { get; }
    public string Root => root;

    // 경로마다 디렉터리·.lock을 따로 둔다. 로그인: {spool_dir}, 익명: {spool_dir}/anonymous.
    // 파일을 다른 경로 디렉터리에 옮겨 두어도 ReadAsync의 경로별 검증에서 corrupt로 격리되어 엉뚱한 테이블로 들어가지 않는다.
    public FileSpool(ServerConfig config, ILogger<FileSpool> logger, RuntimeState? state = null, LogKind kind = LogKind.Main)
    {
        this.logger = logger;
        this.config = config;
        this.state = state ?? new RuntimeState(config);
        Kind = kind;
        root = kind == LogKind.Anonymous ? Path.GetFullPath(Path.Combine(config.SpoolDir, AnonymousDirectory)) : Path.GetFullPath(config.SpoolDir);
        pending = Path.Combine(root, "pending");
        corrupt = Path.Combine(root, "corrupt");
        blocked = Path.Combine(root, "blocked");
        Directory.CreateDirectory(root);
        // 프로세스 간 동시 복구를 막기 위해 디렉터리를 잠근다. 스풀 경로는 서버 인스턴스별로 분리한다.
        lease = new FileStream(Path.Combine(root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Directory.CreateDirectory(pending);
            Directory.CreateDirectory(corrupt);
            Directory.CreateDirectory(blocked);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(corrupt, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            SyncDirectory(root);
            SyncDirectory(Path.GetDirectoryName(root)!);
        }
        catch { lease.Dispose(); throw; }
    }

    // 파일 내용을 디스크에 동기화한 뒤 원자적으로 이름을 바꾼다. 성공 이후에만 HTTP 202를 보낸다.
    public async Task WriteAsync(IReadOnlyList<StoredLog> rows)
    {
        if (rows.Count == 0) throw new ArgumentException("빈 배치는 스풀에 저장하지 않습니다.");
        await fileMaintenance.WaitAsync();
        try
        {
            using var buffer = new MemoryStream();
            buffer.WriteByte((byte)'[');
            for (var start = 0; start < rows.Count;)
            {
                var end = start + 1;
                // 한 HTTP 요청은 하나의 파일 안에 둬서 복구 시 요청 내부의 트랜잭션 원자성을 유지한다.
                while (end < rows.Count && rows[end].RequestId == rows[start].RequestId &&
                    rows[end].ServerId == rows[start].ServerId && rows[end].Seq == rows[start].Seq) end++;
                var group = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(start, end - start).Select(i => rows[i]).ToArray(), Wire.Json);
                if (group.Length > TargetDataBytes)
                    throw new InvalidDataException("단일 요청의 직렬화 크기가 스풀 파일 한도를 초과했습니다.");
                if (buffer.Length > 1 && buffer.Length + group.Length > TargetDataBytes)
                {
                    buffer.WriteByte((byte)']');
                    await WriteDataAsync(buffer.ToArray());
                    buffer.SetLength(0);
                    buffer.Position = 0;
                    buffer.WriteByte((byte)'[');
                }
                if (buffer.Length > 1) buffer.WriteByte((byte)',');
                buffer.Write(group, 1, group.Length - 2);
                start = end;
            }
            buffer.WriteByte((byte)']');
            await WriteDataAsync(buffer.ToArray());
        }
        finally { fileMaintenance.Release(); }
    }

    // 모든 조각의 fsync/이름 변경이 완료되어야 호출자에게 성공을 돌려준다.
    // 중간 실패 시 앞서 완료된 파일은 보존하며 클라이언트 재시도로 생기는 중복은 허용한다.
    private async Task WriteDataAsync(byte[] data)
    {
        if (data.Length > TargetDataBytes || data.LongLength + 1024 > MaxFileBytes)
            throw new InvalidDataException("스풀 쓰기/읽기 크기 한도를 초과했습니다.");
        var free = AvailableSpoolBytes();
        if (free - data.LongLength - 1024 < config.SpoolMinFreeBytes)
            throw new IOException("스풀 디스크 여유 공간이 최소 기준보다 부족합니다.");
        var path = Path.Combine(pending, Wire.NewId() + ".tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(path, options))
        {
            using var writer = new Utf8JsonWriter(file);
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WritePropertyName("data");
            writer.WriteRawValue(data);
            writer.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(data)));
            writer.WriteEndObject();
            await writer.FlushAsync();
            file.Flush(flushToDisk: true);
        }
        File.Move(path, Path.ChangeExtension(path, ".ready"));
        SyncDirectory(pending);
    }

    // 직렬화 과정의 공백·이스케이프 차이에 영향받지 않도록 체크섬은 저장된 data 원문으로 검증한다.
    public static Task<StoredLog[]> ReadAsync(string path, CancellationToken ct = default) => ReadAsync(path, LogKind.Main, ct);

    public static async Task<StoredLog[]> ReadAsync(string path, LogKind kind, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("스풀 파일 크기 제한 초과");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 40 });
            var envelope = doc.RootElement;
            var data = envelope.GetProperty("data");
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data.GetRawText())));
            if (envelope.GetProperty("version").GetInt32() != 1 || hash != envelope.GetProperty("sha256").GetString())
                throw new InvalidDataException("스풀 체크섬/버전 불일치");
            // 호환 옵션은 스풀에만 적용한다. 숫자로 변환 불가능한 기존 ID는 보존/격리하고 임의 치환하지 않는다.
            var legacyJson = new JsonSerializerOptions(Wire.Json)
            { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };
            var rows = data.Deserialize<StoredLog[]>(legacyJson);
            // 이전 형식의 실패 파일은 체크섬 확인 후 옛 필드명을 현재 저장 모델에 매핑한다.
            // 신규 필드가 있으면 그 값을 우선하며 제거된 bootId/eventIndex는 무시한다.
            if (rows is not null)
            {
                var elements = data.EnumerateArray().ToArray();
                for (var i = 0; i < rows.Length; i++)
                {
                    if (rows[i] is null) continue;
                    // 구형 gameId 필드도 INT 범위에서만 복구한다. API/JWT에는 이 별칭을 허용하지 않는다.
                    if (!elements[i].TryGetProperty("app_id", out _) &&
                        elements[i].TryGetProperty("gameId", out var oldGame) &&
                        oldGame.TryGetInt32(out var oldGameId) && oldGameId > 0)
                        rows[i].AppId = oldGameId;
                    if (!elements[i].TryGetProperty("serverId", out _) &&
                        elements[i].TryGetProperty("ingestServerId", out var oldServer))
                        rows[i].ServerId = oldServer.GetString() ?? "";
                    if (!elements[i].TryGetProperty("seq", out _) &&
                        elements[i].TryGetProperty("ingestSeq", out var oldSeq))
                        rows[i].Seq = oldSeq.GetUInt64();
                }
            }
            // 로그인 파일은 양수 user_id만, 익명 파일은 user_id 0과 anon_id만 받는다. 다른 경로의 행은 형식 오류로 격리한다.
            if (rows is not { Length: > 0 } || rows.Any(r => r is null || !Wire.IsId(r.EventId) || !Wire.IsId(r.RequestId) ||
                r.AppId <= 0 || (kind == LogKind.Anonymous ? r.UserId != 0 || !Wire.IsId(r.AnonId) : r.UserId <= 0 || r.AnonId is not null) ||
                string.IsNullOrEmpty(r.ServerId) || string.IsNullOrEmpty(r.Type) || r.Payload.ValueKind != JsonValueKind.Object ||
                r.ReceivedAt.UtcDateTime.Year < 1000)) throw new InvalidDataException("스풀 레코드 형식 오류");
            return rows;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("스풀 JSON 형식 오류", ex); }
    }

    public async Task PrepareAsync(CancellationToken ct)
    {
        // 기록 중인 tmp와 경합하지 않도록 쓰기와 유지보수를 직렬화한다. 실행 중에도 검사한다.
        await fileMaintenance.WaitAsync(ct);
        try
        {
            using var operation = state.Begin("spool-maintenance");
            foreach (var path in SelectFiles([".tmp", ".done"], ref maintenanceCursor))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    switch (Path.GetExtension(path))
                    {
                        case ".tmp":
                            try { await ReadAsync(path, Kind, ct); File.Move(path, Path.ChangeExtension(path, ".ready")); }
                            catch (InvalidDataException ex) { Quarantine(path, ex); }
                            break;
                        case ".done": File.Delete(path); break;
                    }
                }
                catch (Exception ex) when (FailureHandling.Recoverable(ex) && ex is not OperationCanceledException)
                { FailureHandling.Report(logger, state, ex, "파일 유지보수 실패; 해당 파일은 보존합니다."); }
            }
            SyncDirectory(pending);
        }
        finally { fileMaintenance.Release(); }
    }

    public async Task RecoverAsync(ILogStore store, int timeoutMs, CancellationToken ct)
    {
        await recovery.WaitAsync(ct);
        try
        {
            foreach (var path in SelectFiles([".ready"], ref recoveryCursor))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var operation = state.Begin("spool-recovery-file");
                    StoredLog[] rows;
                    try { rows = await ReadAsync(path, Kind, ct); }
                    catch (InvalidDataException ex) { Quarantine(path, ex); continue; }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(timeoutMs);
                    try { await store.SaveAsync(rows, timeout.Token); }
                    catch (Exception ex) when (FailureHandling.IsDataError(ex))
                    {
                        // 데이터 자체 오류는 별도 보존한다. 정상 파일 복구는 계속한다.
                        File.Move(path, Path.Combine(blocked, Path.GetFileName(path) + "." + Wire.NewId()));
                        SyncDirectory(blocked);
                        SyncDirectory(pending);
                        FailureHandling.Report(logger, state, ex, "DB 데이터 오류 파일을 blocked에 보존했습니다. 확인 후 수동 재처리가 필요합니다.");
                        continue;
                    }
                    var done = Path.ChangeExtension(path, ".done");
                    File.Move(path, done);
                    SyncDirectory(pending);
                    File.Delete(done);
                    SyncDirectory(pending);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (StorageUnavailableException) { break; }
                catch (Exception ex) when (FailureHandling.Recoverable(ex))
                {
                    FailureHandling.Report(logger, state, ex, "복구 파일 처리 실패; 파일을 보존하고 다음 파일을 확인합니다.");
                    // 공통 DB 장애로 회로가 열리면 다음 파일에서 즉시 중단된다.
                }
            }
        }
        finally { recovery.Release(); }
    }

    private void Quarantine(string path, Exception ex)
    {
        File.Move(path, Path.Combine(corrupt, Path.GetFileName(path) + "." + Wire.NewId()));
        SyncDirectory(corrupt);
        SyncDirectory(pending);
        FailureHandling.Report(logger, state, ex, "손상 스풀을 corrupt에 보존했습니다. 운영 확인이 필요합니다.");
    }

    // 상태 API는 디스크를 직접 스캔하지 않고 이 주기적 표본을 사용한다.
    public void RefreshSnapshot()
    {
        using var operation = state.Begin("spool-status-scan");
        long files = 0, bytes = 0, temporary = 0;
        DateTimeOffset? oldest = null;
        foreach (var path in Directory.EnumerateFiles(pending))
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Extension == ".ready")
                {
                    files++; bytes += info.Length;
                    var created = new DateTimeOffset(info.LastWriteTimeUtc);
                    if (oldest is null || created < oldest) oldest = created;
                }
                else if (info.Extension == ".tmp") temporary++;
            }
            catch (FileNotFoundException) { } // 동시에 완료된 파일은 다음 표본에 반영한다.
        }
        state.SetSpool(new SpoolSnapshot(files, bytes, temporary, Directory.EnumerateFiles(corrupt).LongCount(),
            Directory.EnumerateFiles(blocked).LongCount(), oldest,
            AvailableSpoolBytes(), DateTimeOffset.UtcNow), Kind);
        if (files > 0 || Directory.EnumerateFiles(blocked).Any() || Directory.EnumerateFiles(corrupt).Any())
            FailureHandling.Report(logger, state, new IOException("미처리 또는 격리된 로그 파일 존재"), "스풀 적체/격리 파일을 확인하세요.");
    }

    // Linux에서는 실제 기록 경로를 전달해야 별도 마운트/심볼릭 링크 대상의 여유 공간을 조회한다.
    // 루트(/)로 자르거나 조회 실패 시 다른 디스크 값으로 대체하지 않는다. Windows는 기존 드라이브 기준 동작을 유지한다.
    private long AvailableSpoolBytes() => new DriveInfo(pending).AvailableFreeSpace;

    // 실패 파일이 회차 제한 앞부분을 계속 차지하지 않도록 파일명을 기준으로 순환한다.
    // 디렉터리 전체 파일명을 메모리에 적재하지 않고 회차 한도만큼만 보유한다.
    private string[] SelectFiles(string[] extensions, ref string cursor)
    {
        using var operation = state.Begin("spool-file-scan");
        var after = new SortedSet<string>(StringComparer.Ordinal);
        var before = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(pending))
        {
            if (!extensions.Contains(Path.GetExtension(path))) continue;
            var selected = StringComparer.Ordinal.Compare(path, cursor) > 0 ? after : before;
            selected.Add(path);
            if (selected.Count > config.RecoveryMaxFiles) selected.Remove(selected.Max!);
        }
        var result = after.Concat(before).Take(config.RecoveryMaxFiles).ToArray();
        cursor = result.LastOrDefault() ?? "";
        return result;
    }

    // Linux에서는 파일명 변경도 fsync한다. Windows 전원 장애 내구성은 별도 실환경 검증이 필요하다.
    private static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var fd = open(directory, 0);
        if (fd < 0) throw new IOException("디렉터리 open 실패", new Win32Exception(Marshal.GetLastPInvokeError()));
        try { if (fsync(fd) != 0) throw new IOException("디렉터리 fsync 실패", new Win32Exception(Marshal.GetLastPInvokeError())); }
        finally { close(fd); }
    }
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    public void Dispose() { lease.Dispose(); recovery.Dispose(); fileMaintenance.Dispose(); }
}
