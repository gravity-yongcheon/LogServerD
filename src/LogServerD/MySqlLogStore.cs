using System.Data;
using System.Text;
using Dapper;
using MySqlConnector;

namespace LogServerD;

public interface ILogStore
{
    Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken cancellationToken);
}

public sealed class MySqlLogStore : ILogStore
{
    public const string Table = "game_event_log";
    // 비로그인 익명 로그 테이블. 로그인 테이블과 행을 섞지 않으며 user_id 대신 anon_id를 둔다.
    public const string AnonymousTable = "game_event_log_anon";
    private readonly string connectionString;
    private readonly ILogger<MySqlLogStore> logger;
    public string Database { get; }
    public LogKind Kind { get; }
    // 이 인스턴스가 쓰는 테이블. 경로마다 인스턴스를 따로 만든다.
    public string TableName => Kind == LogKind.Anonymous ? AnonymousTable : Table;
    private string ColumnList => Kind == LogKind.Anonymous ? AnonymousColumns : Columns;

    public MySqlLogStore(ServerConfig config, ILogger<MySqlLogStore> logger, LogKind kind = LogKind.Main)
    {
        this.logger = logger;
        Kind = kind;
        var m = config.Mysql;
        var builder = string.IsNullOrEmpty(m.ConnectionOverride) ? new MySqlConnectionStringBuilder
        {
            Server = m.Host,
            Port = m.Port,
            UserID = m.User,
            Password = m.Password,
            Database = m.Database,
            SslMode = m.Tls ? MySqlSslMode.VerifyFull : MySqlSslMode.Disabled
        } : new MySqlConnectionStringBuilder(m.ConnectionOverride);
        if (string.IsNullOrWhiteSpace(builder.Database) || builder.Database.Length > 64 ||
            builder.Database.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new InvalidOperationException("DB 이름은 64자 이하 영문/숫자/밑줄로 지정하세요.");
        // 로그인·익명 저장소는 연결 문자열이 같아 풀 하나를 함께 쓴다.
        // 경로마다 DB 시도는 최대 db_writers + 1(복구)개이므로 두 경로 합계에 시작·점검용 여유 2개를 더한다.
        builder.MaximumPoolSize = (uint)(2 * (config.DbWriters + 1) + 2);
        builder.ConnectionTimeout = 5;
        builder.DefaultCommandTimeout = (uint)Math.Max(1, (config.DbTimeoutMs + 999L) / 1000);
        builder.ConnectionLifeTime = 180;
        builder.DateTimeKind = MySqlDateTimeKind.Utc;
        builder.AllowUserVariables = false;
        Database = builder.Database;
        connectionString = builder.ConnectionString;
    }

    public MySqlConnection CreateConnection() => new(connectionString);

    // 기존 DB/테이블은 변경하지 않는다. DB 자체가 없다는 1049 오류일 때만 DB를 생성한다.
    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var connection = CreateConnection();
        try { await connection.OpenAsync(ct); }
        catch (MySqlException ex) when (ex.Number == 1049)
        {
            var builder = new MySqlConnectionStringBuilder(connectionString) { Database = "", Pooling = false };
            await using var admin = new MySqlConnection(builder.ConnectionString);
            await admin.OpenAsync(ct);
            await admin.ExecuteAsync(new CommandDefinition($"CREATE DATABASE IF NOT EXISTS `{Database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", cancellationToken: ct));
            await connection.OpenAsync(ct);
            logger.LogInformation("데이터베이스 생성 완료 database={Database}", Database);
        }
        var table = TableName;
        var exists = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@database AND TABLE_NAME=@table",
            new { database = Database, table }, cancellationToken: ct));
        if (exists == 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(Kind == LogKind.Anonymous ? AnonymousSchemaSql() : SchemaSql(), cancellationToken: ct));
            logger.LogInformation("로그 테이블 생성 완료: table={Table} 고정 주차 파티션 1~53", table);
        }
        // 필수 컬럼 호환성은 시작 전에 확인하되 공유 테이블의 인덱스/파티션은 자동 수정하지 않는다.
        // 익명 테이블은 app_id INT(부호 있음)와 anon_id CHAR(32)를 확인한다. user_id 컬럼은 없다.
        var idColumns = await connection.ExecuteScalarAsync<long>(new CommandDefinition(Kind == LogKind.Anonymous
            ? "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@database AND TABLE_NAME=@table AND ((COLUMN_NAME='app_id' AND DATA_TYPE='int' AND COLUMN_TYPE NOT LIKE '%unsigned%') OR (COLUMN_NAME='anon_id' AND DATA_TYPE='char' AND CHARACTER_MAXIMUM_LENGTH=32))"
            : "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@database AND TABLE_NAME=@table AND ((COLUMN_NAME='app_id' AND DATA_TYPE='int') OR (COLUMN_NAME='user_id' AND DATA_TYPE='bigint')) AND COLUMN_TYPE NOT LIKE '%unsigned%'",
            new { database = Database, table }, cancellationToken: ct));
        if (idColumns != 2)
        {
            if (Kind == LogKind.Anonymous)
            {
                logger.LogError("{Table}에 app_id INT, anon_id CHAR(32) 컬럼이 필요합니다. 테이블 구조는 자동 변경하지 않습니다.", table);
                throw new InvalidOperationException("익명 로그 테이블 스키마 확인 필요");
            }
            logger.LogError("app_id INT, user_id BIGINT 컬럼이 필요합니다. 서버 정지 및 DB·스풀 백업 후 공유 테이블의 타입과 데이터 범위를 확인하세요. 테이블 구조는 자동 변경하지 않습니다.");
            throw new InvalidOperationException("숫자 ID 스키마 이관 필요");
        }
        await connection.ExecuteAsync(new CommandDefinition("SELECT " + ColumnList + " FROM " + table + " LIMIT 0", cancellationToken: ct));
        var method = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT PARTITION_METHOD FROM information_schema.PARTITIONS WHERE TABLE_SCHEMA=@database AND TABLE_NAME=@table LIMIT 1",
            new { database = Database, table }, cancellationToken: ct));
        logger.LogInformation("공유 로그 테이블 준비 database={Database} table={Table} partition={Partition}", Database, table, method ?? "NONE");
        if (method != "LIST") logger.LogWarning("기존 파티션 방식을 유지합니다. 고정 주차 LIST로의 변경은 별도 마이그레이션이 필요합니다.");
    }

    public const string Columns = "app_id,event_id,request_id,user_id,event_type,session_id,client_time,received_at,payload,server_id,seq";
    public const string AnonymousColumns = "app_id,event_id,request_id,anon_id,event_type,session_id,client_time,received_at,payload,server_id,seq";

    // Dapper에 리스트를 넘겨 개별 INSERT를 반복하지 않고 하나의 다중 VALUES SQL을 만든다.
    public async Task SaveAsync(IReadOnlyList<StoredLog> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        await using var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // 패킷 크기와 파라미터 개수를 제한하되, 요청 전체의 원자성은 같은 트랜잭션으로 보장한다.
        for (var start = 0; start < rows.Count; start += 100)
        {
            var count = Math.Min(100, rows.Count - start);
            var sql = new StringBuilder("INSERT INTO " + TableName + " (" + ColumnList + ") VALUES ");
            var parameters = new DynamicParameters();
            for (var i = 0; i < count; i++)
            {
                if (i > 0) sql.Append(',');
                sql.Append('(').AppendJoin(',', Enumerable.Range(0, 11).Select(j => $"@p{i}_{j}")).Append(')');
                var r = rows[start + i];
                // 다른 경로의 행이 섞여 들어오면 저장하지 않는다. 데이터 오류로 분류되어 스풀 blocked로 격리된다.
                if (Kind == LogKind.Anonymous ? r.UserId != 0 || !Wire.IsId(r.AnonId) : r.AnonId is not null)
                    throw new LogDataException("로그인·익명 행이 다른 테이블로 들어왔습니다.");
                object?[] values = [r.AppId, r.EventId, r.RequestId, Kind == LogKind.Anonymous ? r.AnonId : r.UserId, r.Type, r.SessionId ?? "",
                    r.ClientTime?.UtcDateTime, r.ReceivedAt.UtcDateTime, r.Payload.GetRawText(),
                    r.ServerId, r.Seq];
                for (var j = 0; j < values.Length; j++) parameters.Add($"p{i}_{j}", values[j], j == 10 ? DbType.UInt64 : null);
            }
            await connection.ExecuteAsync(new CommandDefinition(sql.ToString(), parameters, transaction, cancellationToken: ct));
        }
        // 커밋 결과가 네트워크 장애로 불명확하면 스풀 재시도로 중복될 수 있다. eventId로 구분한다.
        await transaction.CommitAsync(ct);
    }

    public static string SchemaSql() => """
        CREATE TABLE IF NOT EXISTS game_event_log (
          id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT COMMENT '로그 행 순번',
          app_id INT NOT NULL COMMENT '앱 식별 번호 - JWT app_id와 일치하는 양수 정수',
          event_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL COMMENT '개별 로그 이벤트 식별자 - 다른 요청 묶음으로 재전송해도 유지',
          request_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL COMMENT '클라이언트 HTTP 요청의 로그 묶음 식별자 - DB 저장 배치와 별개',
          user_id BIGINT NOT NULL COMMENT '사용자 식별 번호 - JWT sub를 양수 정수로 변환',
          event_type VARCHAR(64) NOT NULL COMMENT '로그 이벤트 종류',
          session_id VARCHAR(64) NOT NULL DEFAULT '' COMMENT '클라이언트 게임 세션 식별자',
          client_time DATETIME(3) NULL COMMENT '클라이언트 이벤트 발생 시각 UTC',
          received_at DATETIME(3) NOT NULL COMMENT '서버 요청 수신 시각 UTC - 주차 파티션 기준',
          payload JSON NOT NULL COMMENT '이벤트 상세 데이터 JSON',
          server_id VARCHAR(64) NOT NULL COMMENT '수신 프로세스 실행 식별자 - 실행마다 생성한 32자리 GUID, 이전 로그 ID도 보존',
          seq BIGINT UNSIGNED NOT NULL COMMENT '서버 실행 중 요청 수신 순번 - 재시작 시 초기화',
          PRIMARY KEY(id,received_at),
          KEY ix_user_time(app_id,user_id,received_at),
          KEY ix_type_time(app_id,event_type,received_at),
          KEY ix_ingest(server_id,seq)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        PARTITION BY LIST (YEARWEEK(received_at,3) % 100) (
        """ + string.Join(",\n", Enumerable.Range(1, 53).Select(w => $"PARTITION p{w:00} VALUES IN ({w})")) + ")";

    // 비로그인 익명 로그. 로그인 테이블과 같은 주차 파티션이고 user_id 대신 anon_id(SDK 설치별 익명 ID)를 둔다.
    public static string AnonymousSchemaSql() => """
        CREATE TABLE IF NOT EXISTS game_event_log_anon (
          id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT COMMENT '로그 행 순번',
          app_id INT NOT NULL COMMENT '앱 식별 번호 - 게임 DB app_tenants.id, 본문 app_key를 서버가 변환',
          event_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL COMMENT '개별 로그 이벤트 식별자 - 다른 요청 묶음으로 재전송해도 유지',
          request_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL COMMENT '클라이언트 HTTP 요청의 로그 묶음 식별자 - DB 저장 배치와 별개',
          anon_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL COMMENT 'SDK가 설치마다 만든 익명 식별자 - 클라이언트 주장값이며 인증되지 않음',
          event_type VARCHAR(64) NOT NULL COMMENT '로그 이벤트 종류',
          session_id VARCHAR(64) NOT NULL DEFAULT '' COMMENT '클라이언트 게임 세션 식별자',
          client_time DATETIME(3) NULL COMMENT '클라이언트 이벤트 발생 시각 UTC',
          received_at DATETIME(3) NOT NULL COMMENT '서버 요청 수신 시각 UTC - 주차 파티션 기준',
          payload JSON NOT NULL COMMENT '이벤트 상세 데이터 JSON',
          server_id VARCHAR(64) NOT NULL COMMENT '수신 프로세스 실행 식별자 - 실행마다 생성한 32자리 GUID',
          seq BIGINT UNSIGNED NOT NULL COMMENT '서버 실행 중 요청 수신 순번 - 로그인 경로와 같은 카운터, 재시작 시 초기화',
          PRIMARY KEY(id,received_at),
          KEY ix_anon_time(app_id,anon_id,received_at),
          KEY ix_type_time(app_id,event_type,received_at),
          KEY ix_ingest(server_id,seq)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        PARTITION BY LIST (YEARWEEK(received_at,3) % 100) (
        """ + string.Join(",\n", Enumerable.Range(1, 53).Select(w => $"PARTITION p{w:00} VALUES IN ({w})")) + ")";
}
