// 예외 메시지에 URL이나 입력값이 섞일 수 있어 예외 종류와 발생 위치만 기록한다.
public static class TestDiagnostics
{
    public static void Failure(ILogger logger, Exception exception, string stage, string id, string target = "—")
    {
        var types = new List<string>();
        for (Exception? e = exception; e is not null && types.Count < 8; e = e.InnerException)
            types.Add(e.GetType().FullName ?? e.GetType().Name);
        logger.LogWarning("테스트 클라이언트 오류 stage={Stage} request_id={RequestId} target={Target} exception_types={Types} stack={Stack}",
            stage, id, target, string.Join(" -> ", types), exception.StackTrace);
    }
}
