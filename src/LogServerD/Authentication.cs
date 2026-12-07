using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LogServerD;

// 저장용 내부 키. game_event_log.user_id / app_id 에 그대로 들어간다. 응답·로그로 내보내지 않는다.
public sealed record LogIdentity(long UserId, int AppId);

// 서명 검증을 통과한 토큰의 식별자. AppId는 본문 appId와 문자열로 Ordinal 대조한다.
// 신형: AppId = app_key, Subject = external_user_id(UUID). 내부 키 변환은 IdentityResolver가 한다.
// TODO(2026-10-29): 구형 토큰 유예 종료 후 Legacy(숫자 sub/app_id)를 제거한다.
public sealed record TokenIdentity(string AppId, string Subject, LogIdentity? Legacy);

// 기존 개발 키와 호환되는 HS256 전용 검증기. 알고리즘 자동 선택이나 unsigned 토큰은 허용하지 않는다.
public sealed class TokenVerifier(ServerConfig config)
{
    private readonly byte[] key = Encoding.UTF8.GetBytes(config.JwtSecret);
    public TokenIdentity? Verify(string authorization)
    {
        if (authorization.Length > 8192 || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = authorization[7..].Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var header = JsonDocument.Parse(Decode(parts[0]));
            if (!UniqueObject(header.RootElement) || header.RootElement.GetProperty("alg").GetString() != "HS256" ||
                header.RootElement.TryGetProperty("crit", out _) || header.RootElement.TryGetProperty("b64", out _)) return null;
            var signature = Decode(parts[2]);
            var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(signature, expected)) return null;
            using var payload = JsonDocument.Parse(Decode(parts[1]));
            var p = payload.RootElement;
            if (!UniqueObject(p) || p.GetProperty("iss").GetString() != config.JwtIssuer) return null;
            var aud = p.GetProperty("aud");
            if (!(aud.ValueKind == JsonValueKind.String ? aud.GetString() == config.JwtAudience :
                aud.ValueKind == JsonValueKind.Array && aud.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == config.JwtAudience))) return null;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!p.GetProperty("exp").TryGetInt64(out var exp) || now >= exp) return null;
            if (p.TryGetProperty("nbf", out var nbf) && (!nbf.TryGetInt64(out var notBefore) || now < notBefore)) return null;
            var sub = p.GetProperty("sub").GetString();
            var appClaim = p.GetProperty("app_id");
            if (!(p.GetProperty("scope").GetString() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("log:write")) return null;
            // 신형: 문자열 app_key + UUID sub. 게임 DB 조회 전에 형식을 엄격히 걸러 쓰레기 값이 DB로 가지 않게 한다.
            if (appClaim.ValueKind == JsonValueKind.String)
            {
                var appKey = appClaim.GetString();
                return Wire.IsAppKey(appKey) && Wire.IsExternalUserId(sub) ? new TokenIdentity(appKey!, sub!, null) : null;
            }
            // TODO(2026-10-29): 구형 토큰(숫자 app_id + 십진 문자열 sub) 유예 종료 후 이 경로를 제거한다.
            if (!Wire.TryUserId(sub, out var userId) || !appClaim.TryGetInt32(out var app) || app <= 0) return null;
            return new TokenIdentity(app.ToString(System.Globalization.CultureInfo.InvariantCulture), sub!, new LogIdentity(userId, app));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or OverflowException or ArgumentException)
        { return null; }
    }

    private static bool UniqueObject(JsonElement element) => element.ValueKind == JsonValueKind.Object &&
        element.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == element.EnumerateObject().Count();
    private static byte[] Decode(string value)
    {
        if (value.Length == 0 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) throw new FormatException();
        return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
    }
}

public sealed class UserRateLimiter(ServerConfig config)
{
    private sealed class Bucket { public double Tokens; public long Updated; }
    private readonly Dictionary<(int, long), Bucket> buckets = [];
    private readonly object sync = new();
    private long lastSweep;
    public bool Allow(LogIdentity identity)
    {
        // 단조 시계를 사용해 시스템 시각 변경으로 토큰이 과다 발급되는 것을 막는다.
        var now = Environment.TickCount64;
        lock (sync)
        {
            if (now - lastSweep > 60000)
            {
                foreach (var key in buckets.Where(p => now - p.Value.Updated > 300000).Select(p => p.Key).ToArray()) buckets.Remove(key);
                lastSweep = now;
            }
            var id = (identity.AppId, identity.UserId);
            if (!buckets.TryGetValue(id, out var bucket))
            {
                if (buckets.Count >= 100000) return false;
                buckets[id] = bucket = new Bucket { Tokens = config.RateBurst, Updated = now };
            }
            bucket.Tokens = Math.Min(config.RateBurst, bucket.Tokens + (now - bucket.Updated) * config.RatePerSecond / 1000);
            bucket.Updated = now;
            if (bucket.Tokens < 1) return false;
            bucket.Tokens--;
            return true;
        }
    }
}
