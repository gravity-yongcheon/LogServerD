using System.Text;
using System.Text.Json;

namespace LogServerD;

// JSON 서버 설정. 변경 후 재시작하며 실제 접속 정보와 비밀키는 로그/소스 관리에 노출하지 않습니다.
// Kestrel 섹션은 KestrelSettings에서 별도로 읽습니다.
// Endpoints의 Url로 HTTP/HTTPS 주소를 지정하며 localhost는 로컬, *는 전체 인터페이스입니다.
// HTTPS의 Protocols는 Http1AndHttp2를 사용할 수 있습니다.
// Certificates.Default.Path/Password는 개인키 포함 PFX 경로/비밀번호이며 빈 값은 개발 인증서를 사용합니다.
// 인증서 상대 경로는 JSON 폴더 기준, 비밀번호 환경 변수는 Kestrel__Certificates__Default__Password입니다.
// 로컬 개발 인증서는 dotnet dev-certs https --trust로 준비합니다.
public sealed class ServerConfig
{
    private static readonly string ProcessServerId = Guid.NewGuid().ToString("N");
    // 개발 MySQL / 운영 Aurora MySQL 연결 설정입니다.
    public MySqlSettings Mysql { get; set; } = new();
    // 게임 DB 읽기 전용 연결. 신형 JWT의 app_key/external_user_id를 내부 키로 바꿀 때만 씁니다.
    public GameDbSettings GameDb { get; set; } = new();
    // 프로세스 실행마다 생성하는 32자리 GUID. 실행 중 불변이며 JSON/환경 변수/EC2 이름으로 덮어쓰지 않습니다.
    [System.Text.Json.Serialization.JsonIgnore]
    public string ServerId => ProcessServerId;
    // DB 실패 로그의 영속 파일 경로. 상대 경로는 JSON 폴더 기준이며 다른 프로세스와 공유하지 않습니다.
    public string SpoolDir { get; set; } = "./spool";
    // HS256 공유키 원문 UTF-8. 운영은 32바이트 이상 무작위 키를 권장하며 LOGSERVER_JWT_SECRET이 우선합니다.
    public string JwtSecret { get; set; } = "";
    // Game API가 발급한 JWT의 iss와 일치해야 합니다.
    public string JwtIssuer { get; set; } = "";
    // JWT의 aud 문자열 또는 대상 배열에 포함되어야 합니다.
    public string JwtAudience { get; set; } = "";
    // 브라우저 직접 호출을 허용할 정확한 Origin 목록. 경로/끝 슬래시/와일드카드는 제외합니다.
    public string[] AllowedOrigins { get; set; } = [];
    // 인증부터 저장 완료까지 동시 처리 요청 상한(스레드 수가 아님). 큐 투입 후 연결이 끊겨도 저장 시도 완료까지 점유합니다.
    public int Inflight { get; set; } = 500;
    // 실행 슬롯 대기 요청 상한. 대기실까지 가득 차면 즉시 503이며 0이면 대기하지 않습니다.
    public int Waiters { get; set; } = 500;
    // 슬롯 확보와 채널 투입 각각의 대기 제한(ms). 시간 초과 시 503과 Retry-After를 반환합니다.
    public int AcquireMs { get; set; } = 1000;
    // 큐를 함께 읽어 DB에 병렬 저장하는 워커 수(1~32). 경로(로그인·익명)마다 이만큼 둡니다.
    // DB 연결도 경로마다 최대 db_writers + 1(복구)개를 동시에 씁니다. 1이면 기존 단일 워커와 같습니다.
    // 큐 용량은 별도 설정 없이 inflight와 같습니다(큐에 든 요청은 슬롯을 쥐고 있으므로 그 이상 쌓이지 않음).
    public int DbWriters { get; set; } = 4;
    // 트랜잭션 목표 이벤트 수(1~3000). 요청을 분할하지 않으므로 단일 요청이 더 크면 초과할 수 있습니다. SQL은 최대 100행씩 저장합니다.
    public int BatchEvents { get; set; } = 300;
    // 첫 요청을 배치에 넣은 뒤 기다릴 최대 시간(ms). DB/파일 처리 시간은 별도입니다.
    public int FlushMs { get; set; } = 100;
    // 신규 배치 또는 복구 파일 한 개의 DB 저장 대기 제한(ms). 종료되지 않은 실제 작업이 2개 이상 남아 있으면 새 시도를 하지 않습니다.
    // DB가 한꺼번에 멈추면 이미 진행 중이던 작업까지 경로마다 최대 db_writers + 1개가 격리될 수 있습니다.
    public int DbTimeoutMs { get; set; } = 5000;
    // 시작 직후 한 번 복구를 시도한 다음 반복할 검사 주기(1~3600초).
    public int RecoverySeconds { get; set; } = 30;
    // gzip 전송 크기와 해제 크기 각각의 상한. 기본 256KiB, 설정 최대 4MiB. 초과 시 413.
    public int MaxBodyBytes { get; set; } = 262144;
    // HTTP 요청당 최대 이벤트 수(1~100). 각 payload는 16KiB 이하 JSON 객체입니다.
    public int MaxEvents { get; set; } = 100;
    // 게임/사용자별 초당 요청 토큰 보충량. 인스턴스별 로컬 제한으로 전역 DDoS 방어가 아닙니다.
    public double RatePerSecond { get; set; } = 5;
    // 사용자별 순간 요청 허용 토큰 수. 부족하면 연결 강제 종료 대신 429와 Retry-After를 반환합니다.
    public int RateBurst { get; set; } = 10;
    // DB 실패 정책: spool은 파일 기록 후 202, reject는 파일 기록 없이 503을 반환합니다.
    public string DbFailurePolicy { get; set; } = "spool";
    // DB 장애 감지 후 다음 실제 저장 시도까지 기다릴 시간(초). 신규 저장과 복구가 공유합니다.
    public int DbRetrySeconds { get; set; } = 10;
    // 저장 지연 감지 기준(ms). 작업을 강제 취소하지 않으며 readiness를 실패 처리합니다.
    public int StorageStallMs { get; set; } = 15000;
    // 큐 투입 후 응답을 기다릴 최대 시간(ms). 초과 503이어도 이미 받은 저장 작업은 계속합니다.
    public int ResponseTimeoutMs { get; set; } = 15000;
    // 저장 지연 경고 검사 주기(초).
    public int MonitorSeconds { get; set; } = 5;
    // 한 복구 회차에서 처리할 최대 파일 수. 파일 누적 시 작업 독점을 제한합니다.
    public int RecoveryMaxFiles { get; set; } = 100;
    // 파일 기록 전에 확보되어 있어야 할 최소 디스크 여유(바이트).
    public long SpoolMinFreeBytes { get; set; } = 268435456;
    // 상세 운영 상태 API의 공유 비밀키. 비어 있으면 API를 비활성화합니다. 환경 변수 우선입니다.
    public string OpsToken { get; set; } = "";

    // ── 비로그인 익명 로그(POST /v1/logs/anonymous). 토큰 없이 받으므로 로그인 경로보다 작게 제한합니다. ──
    // 요청당 최대 이벤트 수(1~100).
    public int AnonMaxEvents { get; set; } = 20;
    // 이벤트 하나의 payload 최대 바이트(1~16384).
    public int AnonMaxPayloadBytes { get; set; } = 4096;
    // gzip 전송 크기와 해제 크기 각각의 상한(1~4MiB). max_body_bytes(Kestrel 전체 상한)보다 크면 그 값이 먼저 걸립니다.
    public int AnonMaxBodyBytes { get; set; } = 65536;
    // 익명 경로 전용 동시 처리 슬롯. 로그인 경로(inflight)와 공유하지 않아 익명 폭주가 로그인 로그를 막지 못합니다.
    public int AnonInflight { get; set; } = 200;
    // 익명 경로 전용 대기 상한. 0이면 대기하지 않습니다.
    public int AnonWaiters { get; set; } = 200;
    // 게임 DB app_tenants를 메모리로 다시 읽는 주기(1~3600초). 익명 요청마다 DB를 조회하지 않습니다.
    public int AnonTenantRefreshSeconds { get; set; } = 30;
    // 게임(테넌트)별 초당 요청 토큰 보충량. 인스턴스별 로컬 제한입니다.
    public double AnonTenantRatePerSecond { get; set; } = 2000;
    // 게임(테넌트)별 순간 허용 토큰 수.
    public int AnonTenantBurst { get; set; } = 5000;
    // 접속 IP별 초당 요청 토큰 보충량. 프록시 뒤에서는 ForwardedHeaders 설정 없이는 모든 클라이언트가 프록시 IP 하나로 보입니다.
    public double AnonIpRatePerSecond { get; set; } = 50;
    // 접속 IP별 순간 허용 토큰 수.
    public int AnonIpBurst { get; set; } = 200;

    // 익명 파이프라인용 설정 사본. 슬롯·대기 수만 익명 값으로 바꾸고 배치·DB·복구 정책은 그대로 쓴다.
    // 큐에 든 요청은 슬롯을 쥐고 있으므로 큐 길이는 슬롯 수를 넘지 않는다.
    public ServerConfig ForAnonymous()
    {
        var copy = (ServerConfig)MemberwiseClone();
        copy.Inflight = AnonInflight;
        copy.Waiters = AnonWaiters;
        return copy;
    }

    // JSON의 snake_case 속성명을 읽고, 환경 변수로 비밀 설정을 덮어쓴다. 비밀값은 로그에 출력하지 않는다.
    public static ServerConfig Load(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var value = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(fullPath),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })
            ?? throw new InvalidOperationException("설정 파일이 비어 있습니다.");
        var connectionOverride = Environment.GetEnvironmentVariable("LOGSERVER_MYSQL_CONNECTION_STRING");
        value.Mysql.ConnectionOverride = connectionOverride;
        var gameDbOverride = Environment.GetEnvironmentVariable("LOGSERVER_GAME_DB_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(gameDbOverride)) value.GameDb.ConnectionString = gameDbOverride;
        var secretOverride = Environment.GetEnvironmentVariable("LOGSERVER_JWT_SECRET");
        if (!string.IsNullOrEmpty(secretOverride)) value.JwtSecret = secretOverride;
        value.OpsToken = Environment.GetEnvironmentVariable("LOGSERVER_OPS_TOKEN") ?? value.OpsToken;
        value.SpoolDir = Path.GetFullPath(value.SpoolDir, Path.GetDirectoryName(fullPath)!);
        value.Validate();
        return value;
    }

    // 잘못된 제한값을 시작 전에 차단하여 무제한 대기나 잘못된 타이머 설정을 방지합니다.
    public void Validate()
    {
        if (DbFailurePolicy is not ("spool" or "reject") || DbRetrySeconds is < 1 or > 3600 ||
            StorageStallMs <= 0 || ResponseTimeoutMs <= 0 || MonitorSeconds is < 1 or > 3600 ||
            RecoveryMaxFiles is < 1 or > 10000 || SpoolMinFreeBytes < 0)
            throw new InvalidOperationException("DB 실패 정책 또는 장애 복구 설정 범위를 확인하세요.");
        if (string.IsNullOrWhiteSpace(JwtSecret) || string.IsNullOrWhiteSpace(JwtIssuer) || string.IsNullOrWhiteSpace(JwtAudience))
            throw new InvalidOperationException("jwt_secret, jwt_issuer, jwt_audience가 필요합니다.");
        if (Inflight <= 0 || Waiters < 0 || AcquireMs <= 0 || DbWriters is < 1 or > 32 || BatchEvents is < 1 or > 3000 ||
            FlushMs <= 0 || DbTimeoutMs <= 0 || RecoverySeconds is < 1 or > 3600 || MaxBodyBytes is < 1 or > 4194304 ||
            MaxEvents is < 1 or > 100 || !double.IsFinite(RatePerSecond) || RatePerSecond <= 0 || RateBurst <= 0)
            throw new InvalidOperationException("요청/배치/타임아웃 설정 범위를 확인하세요. db_writers 1~32, batch_events 최대 3000, max_events 최대 100, recovery_seconds 1~3600입니다.");
        if (AnonMaxEvents is < 1 or > 100 || AnonMaxPayloadBytes is < 1 or > 16384 || AnonMaxBodyBytes is < 1 or > 4194304 ||
            AnonInflight is < 1 or > 10000 || AnonWaiters is < 0 or > 10000 || AnonTenantRefreshSeconds is < 1 or > 3600 ||
            !double.IsFinite(AnonTenantRatePerSecond) || AnonTenantRatePerSecond <= 0 || AnonTenantBurst <= 0 ||
            !double.IsFinite(AnonIpRatePerSecond) || AnonIpRatePerSecond <= 0 || AnonIpBurst <= 0)
            throw new InvalidOperationException("익명 로그 설정 범위를 확인하세요. anon_max_events 1~100, anon_max_payload_bytes 1~16384, anon_max_body_bytes 최대 4MiB, anon_tenant_refresh_seconds 1~3600입니다.");
        if (string.IsNullOrWhiteSpace(SpoolDir)) throw new InvalidOperationException("spool_dir가 필요합니다.");
        foreach (var origin in AllowedOrigins)
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                origin != uri.GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException("allowed_origins에는 경로 없는 정확한 HTTP(S) Origin을 지정하세요.");
    }
}

public sealed class GameDbSettings
{
    // 게임 API DB(app_tenants, users)의 .NET 연결 문자열. SELECT 권한만 있는 계정을 사용합니다.
    // LOGSERVER_GAME_DB_CONNECTION_STRING 환경 변수가 우선합니다. 비어 있으면 신형 토큰은 401이고 구형 숫자 토큰만 동작합니다.
    public string ConnectionString { get; set; } = "";
}

public sealed class MySqlSettings
{
    // 로컬 MySQL 호스트 또는 Aurora writer 엔드포인트.
    public string Host { get; set; } = "127.0.0.1";
    // MySQL TCP 포트. 기본 3306.
    public uint Port { get; set; } = 3306;
    // DB 계정. 기존 테이블은 SELECT/INSERT, 최초 DB/테이블 생성은 CREATE 권한이 필요합니다. 운영은 전용 계정을 사용합니다.
    public string User { get; set; } = "root";
    // DB 비밀번호. 운영 비밀번호를 소스 관리에 넣지 마세요.
    public string Password { get; set; } = "";
    // 데이터베이스 이름. 기본 game_logs이며 저장 테이블은 game_event_log(로그인), game_event_log_anon(익명)입니다.
    public string Database { get; set; } = "game_logs";
    // true이면 인증서와 호스트명을 검증하는 VerifyFull 사용. Aurora CA 신뢰 설정이 필요합니다.
    public bool Tls { get; set; }
    // LOGSERVER_MYSQL_CONNECTION_STRING 환경 변수의 .NET 연결 문자열. JSON mysql 설정보다 우선하며 .NET 연결 문자열 형식으로 지정합니다.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ConnectionOverride { get; set; }
}
