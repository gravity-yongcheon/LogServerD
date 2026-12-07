using System.Text;

namespace LogServerD;

public static class ServerLifecycle
{
    // 수신을 시작하기 전에 DB와 실패 파일을 준비한다. 실패하면 서버를 실행하지 않는다.
    public static async Task<bool> InitializeLogServerAsync(this WebApplication app, ServerConfig config)
    {
        try
        {
            app.Logger.LogInformation("로그 서버 실행 ID server_id={ServerId}", config.ServerId);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await app.Services.GetRequiredService<MySqlLogStore>().InitializeAsync(startup.Token);
            await app.Services.GetRequiredService<FileSpool>().PrepareAsync(startup.Token);
            // 익명 테이블(game_event_log_anon)과 익명 스풀({spool_dir}/anonymous)도 수신 전에 준비한다.
            var anonymous = app.Services.GetRequiredService<AnonymousStorage>();
            await anonymous.Database.InitializeAsync(startup.Token);
            await anonymous.Spool.PrepareAsync(startup.Token);
        }
        catch (Exception ex)
        {
            app.Logger.LogCritical(ex, "로그 서버 초기화 실패. DB 권한·테이블·스풀 경로를 확인하세요.");
            return false;
        }
        // 게임 DB는 신형 토큰 해석에만 쓴다. 없거나 접속이 안 돼도 서버는 뜨고 구형 숫자 토큰은 계속 받는다.
        var gameDb = app.Services.GetRequiredService<MySqlGameIdentityStore>();
        if (!gameDb.Enabled)
            app.Logger.LogWarning("game_db.connection_string(LOGSERVER_GAME_DB_CONNECTION_STRING)이 비어 있습니다. 신형 토큰(app_key/external_user_id)은 모두 401로 거절됩니다.");
        else
        {
            try
            {
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await gameDb.ProbeAsync(probe.Token);
            }
            catch (Exception ex) when (FailureHandling.Recoverable(ex))
            { app.Logger.LogWarning(ex, "게임 DB 조회 확인 실패. 신형 토큰 요청은 복구될 때까지 503입니다. 연결 문자열과 SELECT 권한, app_tenants.anonymous_log_enabled 컬럼(GameApiCore 마이그레이션)을 확인하세요."); }
        }
        // 익명 로그 허용 게임 목록을 미리 읽는다. 실패하면 갱신 워커가 다시 시도하고, 그 전까지 익명 요청은 503이다.
        // 내부 조회 제한(10초)이 먼저 걸리도록 바깥 제한은 넉넉히 둔다. 어느 쪽이든 시작을 막지 않는다.
        var directory = app.Services.GetRequiredService<AnonymousTenantDirectory>();
        try
        {
            using var tenants = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (await directory.RefreshAsync(tenants.Token))
                app.Logger.LogInformation("익명 로그 허용 게임 {Count}개", directory.EnabledTenants);
        }
        catch (OperationCanceledException) { app.Logger.LogWarning("익명 로그 게임 목록 첫 조회 시간 초과. 갱신 워커가 다시 시도합니다."); }
        if (Encoding.UTF8.GetByteCount(config.JwtSecret) < 32)
            app.Logger.LogWarning("개발용 JWT 키가 32바이트 미만입니다. 운영에서는 충분히 긴 무작위 키로 교체하세요.");
        return true;
    }

    // 종료 신호 시 새 큐 입력을 닫는다. 이미 받은 요청은 기존 배치 워커가 끝까지 처리한다.
    public static CancellationTokenRegistration RegisterLogServerShutdown(this WebApplication app) =>
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            app.Services.GetRequiredService<RuntimeState>().BeginShutdown();
            app.Services.GetRequiredService<IngestionQueue>().Complete();
            app.Services.GetRequiredService<AnonymousPipeline>().Queue.Complete();
        });
}
