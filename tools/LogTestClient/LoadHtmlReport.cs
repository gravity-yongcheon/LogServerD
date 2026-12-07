using System.Net;
using System.Text;
using System.Text.Json;

// 외부 리소스와 스크립트 없이 저장한 파일만으로 열리는 보고서를 만든다.
public static class LoadHtmlReport
{
    private static string FailureLabel(string kind) => kind switch
    {
        "transport_error" => "통신 오류",
        "timeout" => "HTTP 시간 초과",
        "drain_timeout" => "종료 대기 초과 · 저장 여부 미확인",
        "shutdown_cancelled" => "도구 종료 취소",
        _ => $"HTTP {kind}"
    };
    public static string Render(object report)
    {
        var root = JsonSerializer.SerializeToElement(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var s = root.GetProperty("summary");
        // 사용자 입력과 오류 문자열도 반드시 인코딩해 HTML 실행을 막는다.
        static string H(object? value) => WebUtility.HtmlEncode(value?.ToString() ?? "—");
        string V(string key) => H(s.GetProperty(key));
        string N(string key) => s.GetProperty(key).GetDouble().ToString("N1", System.Globalization.CultureInfo.InvariantCulture);
        var b = new StringBuilder("""
<!doctype html><html lang="ko"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
<title>로그 서버 부하 테스트 결과</title>
<style>
body{font:15px/1.6 system-ui,sans-serif;background:#f3f5f9;color:#182235;margin:0;padding:32px}
main{max-width:1200px;margin:auto}h1{margin-bottom:4px}h2{margin-top:30px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px}
.card,section{background:white;border:1px solid #dce2ec;border-radius:10px;padding:18px;margin:12px 0}
.card strong{display:block;font-size:25px;color:#194eb2}.muted{color:#536175}
.scroll{overflow:auto}table{width:100%;border-collapse:collapse}th,td{text-align:left;padding:9px;border-bottom:1px solid #e3e8ef;vertical-align:top}
th{background:#edf2fa}td{overflow-wrap:anywhere}code{font-size:12px}.bad{color:#b42318}.good{color:#187047}
@media print{body{padding:0;background:white}section,.card{break-inside:avoid}.scroll{overflow:visible}}
</style></head><body><main><h1>로그 서버 부하 테스트 결과</h1>
""");
        var phase = s.GetProperty("phase").GetString() switch { "running" => "실행 중 · 중간 결과", "draining" => "종료 중 · 응답 대기", "finished" => "종료", _ => "아직 실행하지 않음" };
        b.Append($"<p class='muted'>보고서 생성: {H(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"))}</p>");
        b.Append($"<section><b>{H(phase)}</b><p>실행 ID: <code>{V("runId")}</code><br>종료 사유: {V("reason")}</p></section><div class='cards'>");
        void Card(string label, string value) => b.Append($"<div class='card'>{H(label)}<strong>{value}</strong></div>");
        Card("완료 요청", V("completed")); Card("수락 요청 (202)", V("accepted"));
        Card("수락 이벤트", V("acceptedEvents")); Card("완료 요청/초", N("actualRate"));
        Card("실제 전송 요청/초", N("sentRate")); Card("발생기 지연으로 미전송", V("schedulerSkipped"));
        Card("평균 지연 (ms)", N("averageMs")); Card("p95 / p99 (ms)", $"{N("p95Ms")} / {N("p99Ms")}");
        b.Append($"</div><p>전체 경과 {N("seconds")}초 · 전송 구간 {N("sendingSeconds")}초 · 진행 중 {V("active")}요청 · 동시 요청 상한으로 미전송 {V("skipped")}회</p>");
        b.Append("<p class='muted'>202는 DB 저장 또는 스풀 보관입니다. DB 반영 완료를 의미하지 않습니다. 지연은 실패·취소 요청도 포함합니다. 실행 중 다운로드한 보고서는 해당 시점의 결과이며 자동 갱신되지 않습니다.</p>");
        b.Append("<h2>응답별 집계</h2><section><table><thead><tr><th>응답</th><th>요청 수</th></tr></thead><tbody>");
        foreach (var status in s.GetProperty("statuses").EnumerateObject())
            b.Append($"<tr><td>{H(FailureLabel(status.Name))}</td><td>{H(status.Value)}</td></tr>");
        b.Append("</tbody></table></section><h2>실행 설정</h2><section><table><tbody>");
        var options = s.GetProperty("options");
        if (options.ValueKind == JsonValueKind.Object)
        {
            var labels = new Dictionary<string,string> { ["drainSeconds"]="종료 유예 시간 (초)", ["target"]="대상 URL", ["app_id"]="앱 ID", ["users"]="가상 사용자 수", ["rate"]="목표 요청/초", ["concurrency"]="최대 동시 요청", ["durationSeconds"]="시간 제한 (초)", ["maxRequests"]="최대 요청 수", ["eventsPerRequest"]="요청당 이벤트", ["example"]="예제", ["gzip"]="gzip", ["auth"]="인증 모드", ["stopAfterErrors"]="연속 오류 중지 한도" };
            foreach (var x in options.EnumerateObject()) b.Append($"<tr><th>{H(labels.GetValueOrDefault(x.Name, x.Name))}</th><td>{H(x.Value)}</td></tr>");
        }
        b.Append("</tbody></table></section><h2>요청별 결과</h2><p class='muted'>완료 순서입니다. 이벤트 ID를 펼쳐 DB와 대조할 수 있습니다. 토큰과 비밀키는 포함하지 않습니다.</p><div class='scroll'><table><thead><tr><th>#</th><th>요청 ID / 사용자</th><th>응답</th><th>지연 (ms)</th><th>이벤트</th><th>오류</th></tr></thead><tbody>");
        int index = 0;
        foreach (var r in root.GetProperty("requests").EnumerateArray())
        {
            var status = r.GetProperty("status");
            var accepted = status.ValueKind == JsonValueKind.Number && status.GetInt32() == 202;
            var ids = r.GetProperty("eventIds");
            b.Append($"<tr><td>{++index}</td><td><code>{H(r.GetProperty("requestId"))}<br>{H(r.GetProperty("userId"))}</code></td><td class='{(accepted ? "good" : "bad")}'>{(status.ValueKind == JsonValueKind.Null ? H(FailureLabel(r.TryGetProperty("failureKind", out var kind) ? kind.GetString() ?? "transport_error" : "transport_error")) : H(status))}</td><td>{r.GetProperty("elapsedMs").GetDouble().ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}</td><td><details><summary>{ids.GetArrayLength()}개</summary><code>");
            foreach (var id in ids.EnumerateArray()) b.Append($"{H(id)}<br>");
            b.Append($"</code></details></td><td>{H(r.GetProperty("error"))}</td></tr>");
        }
        if (index == 0) b.Append("<tr><td colspan='6'>완료된 요청이 없습니다.</td></tr>");
        return b.Append("</tbody></table></div></main></body></html>").ToString();
    }
}
