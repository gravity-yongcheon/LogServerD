using System.Text;
using System.Text.Json;

namespace LogServerD;

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };
    public static string NewId() => Guid.NewGuid().ToString("N");
    public static bool IsId(string? value) => value is { Length: 32 } && value.All(Uri.IsHexDigit);
    public static int Bytes(string value) => Encoding.UTF8.GetByteCount(value);
    // JWT sub는 문자열 형식을 유지하되, DB의 양수 BIGINT 범위로 엄격히 해석한다.
    public static bool TryUserId(string? value, out long userId)
    {
        userId = 0;
        return !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit) &&
            long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out userId) && userId > 0;
    }
    // 게임 API의 app_tenants.app_key 규칙: 소문자·숫자·-·_ 2~32자, 첫 글자는 문자나 숫자.
    public static bool IsAppKey(string? value) => value is { Length: >= 2 and <= 32 } &&
        (char.IsAsciiLetterLower(value[0]) || char.IsAsciiDigit(value[0])) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');
    // users.external_user_id: Guid.ToString() 형식(소문자 hex, 하이픈 포함 36자)만 허용한다.
    public static bool IsExternalUserId(string? value) => value is { Length: 36 } &&
        value.Select((c, i) => i is 8 or 13 or 18 or 23 ? c == '-' : char.IsAsciiDigit(c) || c is >= 'a' and <= 'f').All(x => x);
    // 구형 숫자 app_id의 십진 문자열 정규형(1~2147483647, 선행 0·부호 없음).
    public static bool IsAppNumber(string? value) => !string.IsNullOrEmpty(value) && value[0] != '0' && value.All(char.IsAsciiDigit) &&
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0;
}

// 본문 appId는 구형 SDK의 JSON 정수와 신형 SDK의 JSON 문자열(app_key, 또는 구형 토큰을 든 신형 SDK의 "7")을 모두 받는다.
// 숫자는 십진 문자열로 바꿔 토큰 app_id와 Ordinal 비교한다. INT 범위 밖·소수·null·기타 타입은 기존처럼 JSON 오류(400)다.
public sealed class AppIdTextConverter : System.Text.Json.Serialization.JsonConverter<string>
{
    public override bool HandleNull => true;
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        // TODO(2026-10-29): 구형 SDK 유예 종료 후 숫자 본문 허용을 제거한다.
        JsonTokenType.Number when reader.TryGetInt32(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonTokenType.String => reader.GetString()!,
        _ => throw new JsonException("appId는 JSON 정수 또는 문자열이어야 합니다.")
    };
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public class LogEvent
{
    public string EventId { get; set; } = "";
    public string Type { get; set; } = "";
    public DateTimeOffset? ClientTime { get; set; }
    public string? SessionId { get; set; }
    public JsonElement Payload { get; set; }

    // 로그인·익명 요청이 같은 이벤트 규칙을 쓴다. 개수·payload 상한만 경로별로 다르다.
    public static string? ValidateAll(List<LogEvent>? events, int maxEvents, int maxPayloadBytes, string payloadError)
    {
        if (events is null || events.Count < 1 || events.Count > maxEvents) return "events 개수가 허용 범위를 벗어났습니다.";
        foreach (var e in events)
        {
            if (e is null || !Wire.IsId(e.EventId) || string.IsNullOrWhiteSpace(e.Type) || Wire.Bytes(e.Type) > 64 ||
                (e.SessionId is not null && Wire.Bytes(e.SessionId) > 64)) return "eventId, type, sessionId를 확인하세요.";
            if (e.Payload.ValueKind != JsonValueKind.Object || Wire.Bytes(e.Payload.GetRawText()) > maxPayloadBytes)
                return payloadError;
            if (e.ClientTime is { } date && date.UtcDateTime.Year < 1000) return "clientTime은 MySQL DATETIME 범위여야 합니다.";
        }
        return null;
    }
}

public sealed class LogRequest
{
    public string RequestId { get; set; } = "";
    // 와이어 이름은 appId. 토큰 app_id와 대조만 하고 저장에는 쓰지 않는다(저장은 토큰에서 확정한 내부 키).
    [System.Text.Json.Serialization.JsonConverter(typeof(AppIdTextConverter))]
    public string AppId { get; set; } = "";
    public List<LogEvent> Events { get; set; } = [];

    // DB가 실패한 것과 잘못된 입력을 구분하여 독성 로그가 스풀에 계속 쌓이지 않게 한다.
    public string? Validate(ServerConfig config)
    {
        if (!Wire.IsId(RequestId) || !(Wire.IsAppKey(AppId) || Wire.IsAppNumber(AppId)))
            return "requestId(32자리 hex), appId(app_key 또는 1~2147483647)를 확인하세요.";
        return LogEvent.ValidateAll(Events, config.MaxEvents, 16384, "payload는 16KiB 이하 JSON 객체여야 합니다.");
    }
}

// 비로그인 익명 로그 요청. 로그인 요청(LogRequest)과 모델·검증·저장 테이블을 섞지 않는다.
// appId는 app_key 문자열만 받는다(구형 숫자 변환기 미적용 — JSON 숫자는 역직렬화 단계에서 400).
// anonId는 SDK가 설치마다 만든 값이라 클라이언트 주장일 뿐이다. 유저 식별·인증 근거로 쓰지 않는다.
public sealed class AnonymousLogRequest
{
    public string RequestId { get; set; } = "";
    public string AppId { get; set; } = "";
    public string AnonId { get; set; } = "";
    public List<LogEvent> Events { get; set; } = [];

    public string? Validate(ServerConfig config)
    {
        if (!Wire.IsId(RequestId) || !Wire.IsAppKey(AppId) || !Wire.IsId(AnonId))
            return "requestId(32자리 hex), appId(app_key), anonId(32자리 hex)를 확인하세요.";
        return LogEvent.ValidateAll(Events, config.AnonMaxEvents, config.AnonMaxPayloadBytes,
            $"payload는 {config.AnonMaxPayloadBytes}바이트 이하 JSON 객체여야 합니다.");
    }
}

public sealed class StoredLog : LogEvent
{
    public string RequestId { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("app_id")]
    public int AppId { get; set; }
    // 로그인 행은 양수, 익명 행은 0이다.
    public long UserId { get; set; }
    // 익명 행에만 있다(소문자 32자리 hex). 로그인 행은 null이고 직렬화하지 않아 기존 스풀 형식이 그대로다.
    public string? AnonId { get; set; }
    public string ServerId { get; set; } = "";
    public ulong Seq { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}

public sealed class RecordFactory(ServerConfig config)
{
    private long sequence;

    // 순번은 요청 단위로 증가하며 재시작하면 초기화된다. 새 실행은 serverId가 바뀌며 재전송 식별에는 eventId를 쓴다.
    // 저장 행의 app_id/user_id는 본문이 아니라 토큰에서 확정한 내부 키를 쓴다.
    public StoredLog[] Create(LogRequest request, LogIdentity identity)
    {
        var seq = checked((ulong)Interlocked.Increment(ref sequence));
        var now = DateTimeOffset.UtcNow;
        return request.Events.Select(e => new StoredLog
        {
            EventId = e.EventId.ToLowerInvariant(),
            Type = e.Type,
            ClientTime = e.ClientTime,
            SessionId = e.SessionId,
            Payload = e.Payload.Clone(),
            RequestId = request.RequestId.ToLowerInvariant(),
            AppId = identity.AppId,
            UserId = identity.UserId,
            ServerId = config.ServerId,
            Seq = seq,
            ReceivedAt = now
        }).ToArray();
    }

    // 익명 행. app_id는 테넌트 목록에서 확정한 내부 키이고 user_id 없이 anon_id만 싣는다.
    // 순번은 로그인 경로와 같은 카운터를 써서 (server_id, seq)가 두 테이블에 걸쳐서도 겹치지 않는다.
    public StoredLog[] CreateAnonymous(AnonymousLogRequest request, int appId)
    {
        var seq = checked((ulong)Interlocked.Increment(ref sequence));
        var now = DateTimeOffset.UtcNow;
        var anonId = request.AnonId.ToLowerInvariant();
        return request.Events.Select(e => new StoredLog
        {
            EventId = e.EventId.ToLowerInvariant(),
            Type = e.Type,
            ClientTime = e.ClientTime,
            SessionId = e.SessionId,
            Payload = e.Payload.Clone(),
            RequestId = request.RequestId.ToLowerInvariant(),
            AppId = appId,
            UserId = 0,
            AnonId = anonId,
            ServerId = config.ServerId,
            Seq = seq,
            ReceivedAt = now
        }).ToArray();
    }
}

// 로그 경로 구분. 테이블·스풀 디렉터리·큐가 경로별로 따로 있고 서로의 행을 받지 않는다.
public enum LogKind { Main, Anonymous }
