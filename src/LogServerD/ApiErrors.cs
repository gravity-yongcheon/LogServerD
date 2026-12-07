namespace LogServerD;

public static class ApiErrors
{
    // 내부 예외/DB 정보는 응답하지 않는다. 추적 ID로 운영 로그와 연결한다.
    public static void UseLogErrors(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { context.Abort(); }
            catch (IOException) when (context.RequestAborted.IsCancellationRequested) { context.Abort(); }
            catch (Exception ex) when (FailureHandling.Recoverable(ex))
            {
                var state = context.RequestServices.GetRequiredService<RuntimeState>();
                FailureHandling.Report(app.Logger, state, ex, "HTTP 처리 예외 traceId=" + context.TraceIdentifier);
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                try { await context.Response.WriteAsJsonAsync(new { error = "internal_error", traceId = context.TraceIdentifier }, context.RequestAborted); }
                catch (Exception sendError) when (FailureHandling.Recoverable(sendError)) { context.Abort(); }
            }
        });
    }
}
