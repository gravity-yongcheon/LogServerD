using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServerD;

// 숫자 식별자 범위, JWT 문자열 sub, 이전 스풀의 안전한 숫자 변환을 검증한다.
static class AppIdChecks
{
    // app_id/sub 값과 JSON 타입을 그대로 실은 테스트 토큰.
    public static string Token(ServerConfig config, object? app, object? sub)
    {
        static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
        var head = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256" }));
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(new { iss=config.JwtIssuer, aud=config.JwtAudience,
            sub, app_id=app, scope="log:write", exp=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() }));
        return "Bearer " + head + "." + body + "." + B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(config.JwtSecret), Encoding.ASCII.GetBytes(head + "." + body)));
    }

    public static async Task Run(ServerConfig config, string root, Action<bool, string> check)
    {
        check(Wire.TryUserId("9223372036854775807", out var max) && max == long.MaxValue, "user_id BIGINT 최댓값 정밀도 보존");
        check(new string?[] { null, "", "0", "-1", "+1", "1.0", "1e3", " 1", "1 ", "user", "9223372036854775808" }.All(v => !Wire.TryUserId(v, out _)), "사용자 ID 잘못된 형식/범위 거절");
        // 본문 appId: 구형 SDK는 JSON 정수, 신형 SDK는 JSON 문자열. 둘 다 문자열로 읽어 토큰과 대조한다.
        var request = new LogRequest { RequestId = Wire.NewId(), AppId = "2147483647", Events = [new LogEvent
        { EventId = Wire.NewId(), Type = "login", Payload = JsonSerializer.SerializeToElement(new { ok = true }) }] };
        var json = JsonSerializer.Serialize(request, Wire.Json).Replace("\"appId\":\"2147483647\"", "\"appId\":2147483647");
        var numeric = JsonSerializer.Deserialize<LogRequest>(json, Wire.Json)!;
        check(json.Contains("\"appId\":2147483647") && numeric.AppId == "2147483647" && numeric.Validate(config) is null, "구형 본문 appId INT 최댓값 JSON 숫자 수신");
        var text = JsonSerializer.Deserialize<LogRequest>(json.Replace("2147483647", "\"7\""), Wire.Json)!;
        check(text.AppId == "7" && text.Validate(config) is null, "구형 토큰을 든 신형 SDK의 문자열 숫자 appId 수신");
        var keyed = JsonSerializer.Deserialize<LogRequest>(json.Replace("2147483647", "\"test-game\""), Wire.Json)!;
        check(keyed.AppId == "test-game" && keyed.Validate(config) is null, "신형 본문 app_key 문자열 수신");
        check(JsonDocument.Parse(JsonSerializer.Serialize(keyed, Wire.Json)).RootElement.GetProperty("appId").GetString() == "test-game", "appId 문자열 직렬화 왕복");
        foreach (var bad in new[] { "0", "-1", "", "a", "Test-Game", "-game", "game key", new string('a', 33) })
        { request.AppId = bad; check(request.Validate(config) is not null, "본문 appId 형식 거절: " + bad); }
        foreach (var value in new[] { "2147483648", "null", "1.5", "true", "{}" })
        {
            var rejected = false;
            try { JsonSerializer.Deserialize<LogRequest>(json.Replace("2147483647", value), Wire.Json); } catch (JsonException) { rejected = true; }
            check(rejected, "appId 잘못된 JSON 값 거절: " + value);
        }
        var verifier = new TokenVerifier(config);
        var identity = verifier.Verify(Token(config, int.MaxValue, "9223372036854775807"));
        check(identity?.Legacy?.AppId == int.MaxValue && identity.Legacy.UserId == long.MaxValue && identity.AppId == "2147483647", "구형 JWT INT app_id 및 BIGINT 문자열 sub 검증");
        check(verifier.Verify(Token(config, "1", "1")) is null && verifier.Verify(Token(config, 2147483648L,"1")) is null && verifier.Verify(Token(config, 0,"1")) is null, "JWT 문자열 숫자/초과/0 app_id 거절");
        check(verifier.Verify(Token(config, 1, 1)) is null && verifier.Verify(Token(config, 1,"user")) is null && verifier.Verify(Token(config, 1,"9223372036854775808")) is null, "구형 JWT sub는 유효 BIGINT 문자열만 허용");
        const string uuid = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
        var modern = verifier.Verify(Token(config, "test-game", uuid));
        check(modern is { AppId: "test-game", Subject: uuid, Legacy: null }, "신형 JWT app_key + UUID sub 검증");
        check(new[] { "3F2504E0-4F89-41D3-9A0C-0305E82C3301", "3f2504e04f8941d39a0c0305e82c3301", "{3f2504e0-4f89-41d3-9a0c-0305e82c3301}",
            "3f2504e0-4f89-41d3-9a0c-0305e82c330g", "1001", "" }.All(s => verifier.Verify(Token(config, "test-game", s)) is null), "신형 JWT sub UUID 형식 외 거절");
        check(new[] { "Test-Game", "-game", "g", new string('a', 33), "game key", "게임" }.All(a => verifier.Verify(Token(config, a, uuid)) is null), "신형 JWT app_key 형식 외 거절");
        check(verifier.Verify(Token(config, 1, uuid)) is null && verifier.Verify(Token(config, "test-game", "1001")) is null, "구형·신형 식별자 혼합 거절");
        var data = JsonSerializer.Serialize(new RecordFactory(config).Create(keyed, new LogIdentity(long.MaxValue, 1)), Wire.Json);
        async Task<StoredLog[]> Read(string raw)
        {
            var file = Path.Combine(root,"numeric-"+Wire.NewId()+".json");
            var hash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
            try { await File.WriteAllTextAsync(file,"{\"version\":1,\"data\":"+raw+",\"sha256\":\""+hash+"\"}"); return await FileSpool.ReadAsync(file); }
            finally { File.Delete(file); }
        }
        check((await Read(data))[0].UserId == long.MaxValue, "새 스풀 BIGINT 최댓값 복구");
        var old = JsonNode.Parse(data)!.AsArray();
        old[0]!["app_id"]="1"; old[0]!["userId"]="9223372036854775807";
        var recovered=await Read(old.ToJsonString());
        check(recovered[0].AppId==1 && recovered[0].UserId==long.MaxValue, "구형 숫자 문자열 스풀 무손실 변환");
        old[0]!.AsObject().Remove("app_id"); old[0]!["gameId"]=2;
        check((await Read(old.ToJsonString()))[0].AppId==2, "구형 gameId 스풀 INT 범위 복구");
        foreach(var field in new[]{"app_id","userId"})
        {
            var invalid=JsonNode.Parse(data)!.AsArray(); invalid[0]![field]="not-a-number";
            var rejected=false; try { await Read(invalid.ToJsonString()); } catch(InvalidDataException) { rejected=true; }
            check(rejected,"변환 불가능 스풀 ID를 임의 번호로 치환하지 않음: "+field);
        }
        check(MySqlLogStore.SchemaSql().Contains("app_id INT NOT NULL") && MySqlLogStore.SchemaSql().Contains("user_id BIGINT NOT NULL"), "DDL INT/BIGINT 컬럼 일치");
    }
}
