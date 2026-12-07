using System.Text.Json;

// 실제 게임 기능을 실행하지 않는 로그 표본. Metabase에서 같은 필드를 추출할 수 있도록 이름을 고정한다.
public static class LogExamples
{
    // 선택 키와 실제 이벤트 종류를 분리하여 강화 성공/실패를 같은 통계로 집계합니다.
    public sealed record Example(string Key, string Name, object Payload, string? Type = null)
    {
        public string EventType => Type ?? Key;
    }
    public static readonly Example[] All =
    [
        new("auth_success", "인증 성공", new { auth_provider = "guest", result = "success", reason = "token_verified" }),
        new("login", "로그인", new { login_method = "guest", result = "success", platform = "h5", character_level = 12 }),
        new("item_acquire", "아이템 획득", new { item_id = 1001, item_name = "강화석", quantity = 3, source = "stage_reward", balance_after = 23 }),
        new("item_enhance", "아이템 강화", new { item_id = 2001, item_name = "초보자 검", level_before = 3, level_after = 4, result = "success", cost_currency = "gold", cost_amount = 1000 }),
        new("item_delete", "아이템 삭제", new { item_id = 1001, item_name = "강화석", quantity = 1, reason = "user_delete", balance_after = 22 }),
        new("mail_receive", "메일 보상 수령", new { mail_id = "sample-mail-001", reward_item_id = 1001, reward_quantity = 5, result = "success" }),
        new("stage_clear", "스테이지 완료", new { stage_id = 12, result = "success", duration_seconds = 85, reward_gold = 100 }),
        // total_price는 quantity 전체의 가격입니다. 실제 결제/아이템 지급은 수행하지 않습니다.
        new("item_purchase", "상점 아이템 구매", new { transaction_id = "sample-order", item_id = 1001, quantity = 3, currency = "gold", total_price = 300, result = "success" }),
        new("item_enhance_failure", "아이템 강화 실패", new { item_id = 2001, item_name = "초보자 검", level_before = 3, level_after = 3, result = "failure", cost_currency = "gold", cost_amount = 1000 }, "item_enhance")
    ];
    public static object Request(string key, int app_id, string requestId, string[] eventIds, string sessionId, string? runId = null)
    {
        var selected = key == "mixed" ? null : All.Single(x => x.Key == key);
        return new { requestId, app_id, events = eventIds.Select((id, i) =>
        {
            var example = selected ?? All[i % All.Length];
            var payload = JsonSerializer.SerializeToElement(example.Payload).EnumerateObject()
                .ToDictionary(x => x.Name, x => (object?)x.Value.Clone());
            payload["is_test"] = true;
            payload["test_run_id"] = runId ?? "manual";
            // 동일 eventId로 다시 만들면 거래 ID도 동일하게 유지하여 재전송 시험이 가능합니다.
            if (example.EventType == "item_purchase") payload["transaction_id"] = "test-order-" + id;
            return new { eventId = id, type = example.EventType, clientTime = DateTimeOffset.UtcNow, sessionId, payload };
        }).ToArray() };
    }
}
