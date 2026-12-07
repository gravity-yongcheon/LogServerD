# LogServerD — C# 로그 서버

Docker 예제는 **로컬 개발·테스트용**입니다. appsettings.docker.json을 읽기 전용으로 연결하고, 준비된 호스트 스풀·로그 폴더를 사용합니다. 실행 UID/GID 기본값은 1000:1000이며 폴더 소유자가 다를 때만 USER_ID/GROUP_ID로 덮어씁니다. 데이터 경로는 SPOOL_DIR/LOG_DIR로 지정할 수 있습니다(기본 ./spool, ./logs). 스풀 폴더와 하위 폴더의 소유자는 실행 UID와 같아야 합니다. WSL 데이터 경로는 Linux 파일시스템을 사용하세요. [가이드 2.4절](docs/guide.md)에 따라 설정한 뒤 `docker compose -f compose.local.yaml up -d --build`로 실행합니다. 같은 8093 포트의 서버는 먼저 정상 종료하세요. 단일 EC2 서비스에서는 EBS 보존·백업·복구와 운영용 포트·재시작 정책을 별도로 준비합니다.

JWT에는 DB 내부 번호를 싣지 않습니다. JWT `app_id`는 게임 API의 `app_key` 문자열, `sub`는 `external_user_id`(UUID)이며, 로그 서버가 게임 DB(`game_db.connection_string`, SELECT 전용)를 읽어 DB의 `app_id INT`(app_tenants.id)·`user_id BIGINT`(users.id)로 바꿔 저장합니다. 구형 숫자 토큰(양수 정수 `app_id` + 십진 문자열 `sub`)은 2026-10-29까지 그대로 받습니다. 테이블이 없으면 MySqlLogStore.SchemaSql 정의로 생성하며, 테이블 구조를 자동 변경하지는 않습니다. 호환되지 않는 DB는 서버 정지·백업 후 스키마를 검토하세요. 문자 ID를 해시 등으로 임의 변환하지 않고 게임 DB 조회로만 내부 번호를 얻습니다.

브라우저용 **[설치·개발·운영 가이드 (HTML)](docs/guide.html)**는 파일을 더블클릭해 열 수 있습니다. 인터넷 연결 없이 목차 이동, 코드 복사, 인쇄/PDF 저장을 사용할 수 있습니다. 통합 원본인 **[docs/guide.md](docs/guide.md)** 변경 후 프로젝트 루트에서 `node tools/build-guide.mjs`로 다시 생성합니다(Node.js 필요, 추가 패키지 불필요). 문서 열람에는 Node.js가 필요하지 않습니다.

가이드는 개요 → 설치·실행 → 설정 → 클라이언트 연동 → 테스트·조회 → 배포·운영 순서입니다. 기존 개별 문서는 보존하지만 HTML에 중복 합치지 않습니다. 가이드 수정은 docs/guide.md에 반영하세요.

ASP.NET Core / .NET 10 기반 C# 로그 서버입니다. MySQL 접근은 Dapper + MySqlConnector이며 개발은 MySQL, 운영 대상은 Aurora MySQL입니다. Aurora 실환경 검증은 별도로 필요합니다.

## 실행

`.NET 10 SDK`와 MySQL이 필요합니다.

설정은 프로젝트 루트의 두 파일로 구분합니다.

| 파일 | 용도 | 실행 시 선택 |
|---|---|---|
| `appsettings.json` | 로컬. 기존 로컬 DB/JWT/포트/스풀 설정 유지 | 기본값 또는 `--config appsettings.json` |
| `appsettings.dev.json` | 개발 서버. DB/JWT 등 실제 개발 환경 값을 입력할 독립 설정 | `--config appsettings.dev.json` |

두 파일은 각각 완전한 설정이며 서로 병합하지 않습니다. 파일명은 appsettings 형식을 사용하지만 선택한 파일을 기존 설정 로더로 읽습니다. `ASPNETCORE_ENVIRONMENT=dev`나 `--environment dev`만으로 개발 설정을 선택하지 않습니다. 개발 파일의 현재 접속 정보는 예제이며 개발 서버를 구성한 것이 아닙니다. `spool_dir=./spool-dev`로 로컬 스풀과 분리했습니다. `server_id`는 설정하지 않고 실행마다 자동 생성합니다. 비밀값이 포함될 수 있어 두 파일 모두 Git 추적 제외 대상으로 지정했습니다. 이미 Git에서 추적 중이면 별도 제거가 필요합니다.

```powershell
cd C:\LogServerD
dotnet build LogServerD.sln
dotnet run --project src\LogServerD -- --config C:\LogServerD\appsettings.json
```

개발 서버 설정으로 실행:

```powershell
dotnet run --project src\LogServerD -- --config C:\LogServerD\appsettings.dev.json
```

로컬 HTTP 호출 주소: `http://127.0.0.1:8093`. 실제 바인딩 주소는 JSON의 `Kestrel.Endpoints`에 따릅니다. HTTPS 엔드포인트가 설정되어 있으면 시작 전에 개발 인증서 또는 PFX도 준비해야 합니다. 종료: `Ctrl+C`. `GET /healthz`는 생존 확인이며 DB/디스크 가용성 보증은 아닙니다.

`appsettings.json`에 DB 접속 정보와 JWT 설정을 입력합니다. 서버 ID는 로컬·개발 모두 실행 시 자동 생성하므로 설정 파일에 넣지 않습니다. 개발 예제의 HTTP 포트는 `8093`, HTTPS 포트는 `8443`입니다. 설정 설명은 `src/LogServerD/Config.cs`의 `ServerConfig`와 `MySqlSettings` 한글 주석을 참고하세요. 변경 후 재시작합니다. 개발 설정으로 로컬 설정을 덮어쓰지 마세요.

`--config`를 생략하면 현재 작업 디렉터리의 `appsettings.json`을 읽습니다. `spool_dir`와 인증서 상대 경로는 설정 JSON의 폴더 기준입니다. 서버 설정은 snake_case이며 JWT 키 이름은 `jwt_secret`입니다. `jwt_public_key`는 지원하지 않습니다.

서버는 `LOGSERVER_MYSQL_CONNECTION_STRING`, `LOGSERVER_GAME_DB_CONNECTION_STRING`, `LOGSERVER_JWT_SECRET`, `LOGSERVER_OPS_TOKEN` 환경 변수를 지원합니다. `game_db.connection_string`(또는 `LOGSERVER_GAME_DB_CONNECTION_STRING`)이 비어 있으면 시작 시 경고를 남기고 신형 토큰은 401, 구형 숫자 토큰만 동작합니다. DB 연결 문자열이 지정되어도 연결 풀 최대 `2 × (db_writers + 1) + 2`개(로그인·익명 공유, 기본 12개), 접속 제한 5초, 명령 제한(`db_timeout_ms`를 초 단위로 올림), 연결 수명 180초 등의 코드 설정은 다시 적용됩니다. 모든 서버 설정을 일반 환경 변수로 덮어쓰는 방식은 아닙니다. `Kestrel` 섹션은 별도로 환경 변수의 `__` 구분자를 지원합니다.

## 웹 테스트 클라이언트

별도 터미널에서 실행한 후 `http://127.0.0.1:8083`에 접속합니다.

```powershell
cd C:\LogServerD
dotnet run --project tools\LogTestClient
```

웹 테스트 도구도 기본으로 루트의 `appsettings.json`을 읽습니다. 개발용 토큰 발급은 다음처럼 **같은 개발 설정 파일을 명시**합니다. 전송 URL도 화면에서 실제 개발 서버 주소로 변경하고 `TestClient.AllowedTargetHosts`에 해당 호스트를 등록해야 합니다. 웹 도구 자신의 `tools/LogTestClient/appsettings.json`은 서버 설정과 별개입니다.

```powershell
dotnet run --project tools\LogTestClient -- --TestClient:LogServerConfig=C:\LogServerD\appsettings.dev.json
```

사용자/앱 ID 입력 → 개발 토큰 발급 → 로그 생성 → 전송 순으로 확인합니다. gzip 및 동일 ID 재전송도 지원합니다. 기본 대상은 C# API `8093`입니다. 토큰은 `appsettings.json`의 HS256 설정으로 생성하며 키를 브라우저에 반환하지 않습니다. **웹 도구의 토큰 발급기는 `LOGSERVER_JWT_SECRET` 환경 변수를 읽지 않습니다.** 서버에서 키를 환경 변수로 바꾸면 JSON 기반 개발 토큰과 일치하지 않을 수 있습니다.

브라우저 → 웹 도구의 C# 전송 프록시 → 로그 API 순서로 호출하므로 이 경로는 브라우저의 로그 API 직접 호출/CORS 검증과 다릅니다. 대상 호스트는 `tools/LogTestClient/appsettings.json`의 `TestClient.AllowedTargetHosts`에 있어야 합니다. HTTPS 개발 인증서 사용 시 `https://localhost:8443/v1/logs`처럼 인증서 호스트명과 맞추고 인증서를 신뢰해야 합니다. 인증서 검증을 우회하지 않습니다. 로컬 개발 전용이며 외부에 공개하지 마세요. 자동 재전송은 하지 않습니다. 단일 요청 경로는 한 번에 한 요청만 허용하며, 별도 부하 테스트 탭에서는 설정한 동시 요청 수를 적용합니다. 인증·로그인·아이템·메일 등 7종 예제, 실행 제한, 중지, 결과 HTML 다운로드를 제공합니다. 자세한 사용법은 [웹 테스트 도구](tools/LogTestClient/README.md)를 참고하세요. 테스트 실행별 DB 조회는 [메타베이스 안내](docs/metabase-test-guide.md)와 [SQL 6종](docs/metabase-test-queries.sql)을 사용합니다.

## 서버 운영 파일 로그 (log4net)

설정 파일 파싱·검증 단계의 시작 실패도 `LogServerD.Startup` 범주로 기록하고 종료 코드 1을 반환합니다. 비밀값 노출을 막기 위해 오류 원문 대신 단계·예외 종류·스택·JSON 위치를 남깁니다. log4net 설정 또는 파일 권한에 문제가 있으면 파일 기록은 보장할 수 없으며 표준 오류도 확인하세요.

`Logging`은 `--config`로 선택한 파일에서 읽습니다. 로컬/개발 JSON의 로그 규칙을 서로 병합하지 않습니다. 환경 변수(`Logging__LogLevel__Default`)와 실행 인자가 선택 파일보다 우선하며, log4net XML 수준 필터도 함께 적용됩니다.

기존 `ILogger<T>` 호출을 log4net으로 연결해 콘솔과 `logs/logserver.log`에 함께 기록합니다. DB에 저장하는 게임 로그 및 복구용 `spool` 파일과는 별개입니다. 로그에는 시각, 수준, 범주, 실행별 server_id, 메시지와 예외가 포함됩니다.

- 기본은 WARN 이상이며 `LogServerD`와 `Microsoft.Hosting.Lifetime`은 INFO 이상으로 주요 진행 상황도 기록합니다. 요청 본문이나 JWT를 운영 로그에 추가하지 마세요.
- 루트 `log4net.config`에서 출력 수준과 파일 분리 설정을 변경하고 서버를 재시작합니다. ASP.NET Core의 `Logging:LogLevel` 필터도 함께 적용되므로 그 필터에서 제외한 로그는 파일에도 남지 않습니다.
- 10MB 기준으로 분리하며 현재 파일과 백업 5개(`logserver.log.1` 등)를 보관합니다. 약 60MB 수준이지만 마지막 로그 한 건의 크기만큼 초과할 수 있습니다. 날짜별 보관은 적용하지 않습니다.
- 로그 폴더는 **실행 작업 디렉터리 기준**입니다. 루트에서 실행하면 `C:\LogServerD\logs`입니다. Linux 서비스는 WorkingDirectory와 쓰기 권한을 지정하세요. 별도 인스턴스는 작업 디렉터리도 분리하세요.
- XML은 작업 디렉터리에서 먼저 찾고 없으면 실행 파일 디렉터리에서 찾습니다. 빌드·publish 시 XML을 함께 복사합니다.
- 파일 기록 실패 시 log4net 내부 진단이 표준 오류에 나올 수 있습니다. 이 파일은 진단용이지 유실 없는 보관을 보장하는 저장소가 아닙니다. 파일 IO가 OS 수준에서 멈추는 문제는 별도 운영 대응이 필요합니다.

[log4net 파일 분리 설정](https://logging.apache.org/log4net/manual/configuration/appenders/rollingfileappender.html)

## 구현 범위

### 정상 종료와 미완료 요청

종료 신호를 받으면 readiness를 실패 상태로 바꾸고 저장 큐 입력을 닫습니다. `spool` 정책에서는 남은 큐를 DB 재시도 대신 영속 스풀에 기록합니다. 이미 시작한 DB 작업은 기존 타임아웃/실패 정책에 따라 마무리합니다. 파일 저장에 실패하면 성공으로 처리하지 않습니다. `reject` 정책은 종료 시에도 스풀을 만들지 않고 기존 DB 저장/실패 처리를 유지합니다.

배치/복구 워커가 파일을 사용하는 동안 스풀 잠금과 세마포어를 먼저 해제하지 않습니다. 호스트의 60초 종료 제한이 끝나도 이 워커의 정리는 기다리므로 전체 종료 시간이 60초를 넘을 수 있습니다. **systemd/컨테이너/배포 도구의 강제 종료 유예도 충분히 확보해야 합니다.** 파일 IO가 영구 정지하면 안전한 강제 중단은 불가능하며 종료도 지연됩니다. OS 강제 종료·디스크 유실·저장 실패까지 무손실을 보장하지 않습니다. 성공 응답을 받지 못한 요청은 동일 이벤트 ID로 재시도해야 합니다.

- `POST /v1/logs`: JWT 검증, 입력 검사, gzip, CORS.
- `SemaphoreSlim`: 처리 수/대기 수 제한, 시간 초과 503.
- 사용자별 토큰 버킷: 초과 시 429, 인스턴스별 로컬 제한.
- `Channel<T>` + `BackgroundService`: 이벤트 수/시간 기준 배치 저장.
- Dapper 파라미터 SQL: 최대 100행씩 다중 VALUES, 한 배치는 동일 트랜잭션.
- DB 실패 파일 기록, 체크섬, 재시작/주기 복구, 손상 파일 격리.
- 자동 DB/테이블 초기화, 서버 ID/수신 순번 저장.
- 한글 주석, 웹 테스트 클라이언트, 실행형 자동 검증 프로젝트.

SQLite 선행 저장은 사용하지 않습니다. Redis 번호 발급, SQS, 다중 서버 전역 속도 제한은 현재 구현 범위가 아닙니다.

## 저장 흐름

```text
HTTP / HTTPS(Kestrel 직접 TLS 또는 ALB에서 TLS 종료)
  → readiness 확인 → 처리 슬롯 대기 → JWT/속도 제한/본문 검증
  → 서버 ID + 순번 + 로그 데이터
  → bounded Channel → 배치 워커 → MySQL 트랜잭션
                                    ├─ 커밋 성공 → 202
                                    └─ 실패 또는 DB 재시도 대기
                                         ├─ reject → 503
                                         └─ spool → 로컬 파일 + fsync
                                                      ├─ 성공 → 202
                                                      └─ 실패 → 503
```

위 성공 응답은 응답 대기 제한 안에 저장이 끝난 경우입니다. `response_timeout_ms`를 넘기면 저장이 진행 중이어도 503을 반환할 수 있습니다. 큐 투입만으로 `202`를 보내지 않습니다. 메모리 대기 중 강제 종료되면 성공 응답을 받지 못한 클라이언트가 **동일 requestId/eventId로 재시도**해야 합니다. 응답 유실/커밋 결과 불명확으로 중복 행이 생길 수 있으며 중복은 허용합니다. 정확히 한 번 저장을 보장하지 않습니다.

큐가 받은 요청은 HTTP 취소와 별개로 저장하며 DB 저장 또는 실패 정책 처리가 끝날 때까지 요청 슬롯을 점유합니다. DB 제한 시간 이후에도 종료되지 않은 실제 DB 작업은 별도 슬롯으로 최대 2개까지 격리합니다. 정상 종료는 큐를 닫고 잔여 배치를 처리합니다. 호스트의 60초 종료 제한이 지나도 배치·복구 워커의 정리는 기다립니다. 파일 IO 정지로 종료가 지연될 수 있으며 OS 강제 종료까지 무손실을 보장하지는 않습니다. 운영에는 영속 볼륨, 디스크 여유, 스풀 적체/오류 모니터링이 필요합니다.

## MySQL과 파티션

기본 저장 대상은 `game_logs.game_event_log`입니다. `game_logs`는 설정 가능한 DB 이름, `game_event_log`는 코드에 고정된 테이블 이름입니다. 비로그인 익명 로그는 같은 DB의 고정 테이블 `game_event_log_anon`에 따로 저장합니다(아래 DDL, [익명 로그](#비로그인-익명-로그-post-v1logsanonymous) 참고). 여러 로그 서버가 같은 테이블을 사용할 수 있지만 모두 현재 컬럼 구조와 호환되어야 합니다. eventId에 UNIQUE 제약은 추가하지 않았습니다. PK는 `(id, received_at)`입니다.

시작 시 DB/테이블이 없으면 생성합니다. 기존 테이블의 필수 컬럼 SELECT 가능 여부를 확인하지만 컬럼 타입·인덱스까지 완전히 비교하지 않으며 파티션·데이터·인덱스를 자동 변경하지 않습니다. 기존 테이블 사용은 SELECT/INSERT, 최초 생성은 CREATE 권한이 필요합니다. 인증/네트워크 오류는 DB 없음으로 취급하지 않고 원인을 로그에 남겨 시작을 중단합니다. `spool` 정책도 DB 연결 없이 시작하는 기능은 아닙니다. DB·스풀 준비에는 30초 취소 제한을 전달하지만 동기 파일 IO까지 강제로 끊는 제한은 아닙니다.

신규 테이블은 `LIST`, 53개 파티션으로 생성합니다. 다음은 코드의 생성 기준이며 기존 DB가 반드시 이 구조라는 의미는 아닙니다. 서버는 기존 테이블의 파티션을 자동 변경하지 않습니다.

```sql
PARTITION BY LIST (YEARWEEK(received_at, 3) % 100)
-- p01 VALUES IN (1) ... p53 VALUES IN (53)
```

익명 테이블도 시작 시 없으면 `MySqlLogStore.AnonymousSchemaSql()`로 만들고, `app_id INT`·`anon_id CHAR(32)` 컬럼과 필수 컬럼 SELECT를 확인합니다. user_id 컬럼은 없습니다.

```sql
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
  PARTITION p01 VALUES IN (1), /* ... */ PARTITION p53 VALUES IN (53)
);
```

UTC 수신 시각 `received_at`의 ISO 주차(월요일 시작, 1~53)입니다. 클라이언트 시각은 `client_time`에 별도 저장합니다. 매년 같은 파티션을 재사용하고 연도별 데이터가 섞이므로 주차 추가 작업은 없습니다. 자동 보관기한/삭제는 없고 백업은 별도 운영합니다. 기존 테이블 변경은 백업과 점검 시간을 정한 별도 마이그레이션이 필요합니다.

날짜 조건만으로 함수 기반 파티션 pruning이 된다고 가정하지 않습니다. 신규 고정 주차 테이블 조회 예:

```sql
SELECT * FROM game_event_log PARTITION (p01)
WHERE received_at >= '2026-01-01' AND received_at < '2026-01-05'
  AND app_id = 1
ORDER BY received_at, id;
```

위 `p01` 예는 기존 RANGE 테이블에는 적용되지 않습니다. 여러 연도가 섞이므로 날짜 범위도 넣습니다. [MySQL 파티션 함수 문서](https://dev.mysql.com/doc/refman/8.0/en/partitioning-limitations-functions.html) 참고.

## 인증과 요청

Game API 토큰을 **매 HTTP 요청의 `Authorization: Bearer ...`**로 보냅니다. 최초 연결의 인증 상태에 의존하지 않으며 Redis 없이 HS256 서명/클레임을 매번 검증합니다. 만료 전 강제 폐기는 별도 차단 목록 또는 짧은 토큰 수명이 필요합니다.

필수 JWT: `alg=HS256`, `iss`, `aud`, `exp`, `sub`(소문자 36자 UUID = users.external_user_id), `app_id`(app_key 문자열: 소문자·숫자·`-`·`_` 2~32자, 첫 글자 문자·숫자), `scope`에 `log:write`. 형식이 틀리면 게임 DB를 조회하지 않고 401, 게임 DB에 없는(비활성) 테넌트·유저도 401, 게임 DB 조회 실패는 503 `identity_unavailable`입니다. 변환 결과는 메모리 캐시(최대 10만 건)하며 없는 유저는 캐시하지 않습니다. 본문 `appId`는 JSON 문자열(또는 구형 SDK의 JSON 정수)이며 문자열로 바꿔 토큰 `app_id`와 Ordinal 비교합니다(본문 `"7"` + 구형 토큰 `7` 통과, 다르면 403). `nbf`가 있으면 검증합니다. 비밀키는 원문 UTF-8이며 운영은 32바이트 이상 무작위 키를 권장합니다. 기존 짧은 개발 키와 호환되도록 BCL HMACSHA256 전용 검증기를 사용합니다. 다른 알고리즘/unsigned/crit 또는 b64 확장 헤더는 허용하지 않습니다.

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "appId": "test-game",
  "events": [{
    "eventId": "abcdef0123456789abcdef0123456789",
    "type": "stage_clear",
    "clientTime": "2026-09-15T00:00:00Z",
    "sessionId": "session-1",
    "payload": { "stage": 12, "result": "clear" }
  }]
}
```

ID는 UUID의 하이픈을 제외한 32자리 hex 형식이며 대문자도 입력할 수 있지만 저장 시 소문자로 바뀝니다. 새 이벤트는 새 eventId, 동일 요청 재전송은 기존 requestId/eventId를 씁니다. 다른 요청 묶음으로 재구성하더라도 같은 이벤트의 eventId는 유지합니다. `server_id + seq`는 검증 후 요청 단위로 발급하며 한 요청의 모든 이벤트가 같은 값을 갖습니다. 큐 투입 실패로 결번이 생길 수 있고 DB 커밋 순서나 전역 순서를 보장하지 않습니다. 재시작 시 seq는 초기화되지만 server_id가 새 GUID로 바뀝니다. boot_id와 event_index는 저장하지 않습니다. 응답의 `seq`는 JSON 숫자로 JS의 큰 정수 정밀도에 주의하세요.

성공 응답 예: `{"requestId":"0123456789abcdef0123456789abcdef","accepted":1,"serverId":"a28c572a9c224a3995d56b7d315d465e","seq":1}`. `accepted`는 이벤트 수이며 DB 저장인지 파일 보관인지 응답으로 구분하지 않습니다.

### 요청 및 동시 처리 제한

아래 값은 코드 기본값이며 실제 실행은 JSON 설정을 따릅니다.

| 항목 | 기본값 및 동작 |
|---|---|
| `max_events` | 요청당 1~100개 이벤트, 설정 상한 100 |
| `max_body_bytes` | 256KiB, gzip 전송 크기와 해제 크기 각각에 적용, 설정 상한 4MiB |
| 개별 `payload` | 16KiB 이하 JSON 객체, 설정으로 변경하지 않음 |
| 문자열 | `type`은 공백 아닌 UTF-8 64바이트 이하, `sessionId`는 생략/null/빈 문자열 허용 및 UTF-8 64바이트 이하, JWT `sub`는 UUID 36자(구형은 양수 BIGINT 십진 문자열) |
| `clientTime` | 생략/null 허용, 입력 시 UTC로 변환하여 저장하며 UTC 연도 1000 이상 검사 |
| `inflight` / `waiters` | 처리 500개 / 슬롯 대기 500개. 대기실까지 차면 즉시 503 |
| `acquire_ms` | 슬롯 확보와 채널 투입에 각각 1,000ms 제한. HTTP 전체 제한 시간이 아님 |
| `db_writers` | 경로(로그인·익명)마다 DB 병렬 저장 워커 4개, 설정 범위 1~32. 큐 용량은 `inflight`와 같음(이전 `queue_size`는 제거, 남아 있어도 무시) |
| `batch_events` / `flush_ms` | 목표 300개 / 수집 대기 100ms. HTTP 요청을 나누지 않아 목표를 넘을 수 있음 |
| `rate_per_second` / `rate_burst` | 앱·사용자별 초당 5토큰 보충 / 최대 10토큰. 요청 1회에 1토큰 사용 |

JSON 요청 필드명은 예제의 camelCase와 대소문자를 맞춰야 합니다. 전체 요청 JSON의 깊이는 32로 제한합니다. `Content-Type`은 JSON 형식이어야 하며 `Content-Encoding`은 미지정, `identity`, `gzip`만 처리합니다.

속도 제한은 인증 후 본문 검증 전에 적용하므로 이후 잘못된 입력으로 거절된 요청도 토큰을 사용합니다. 인스턴스별 메모리 제한이며 LB 뒤 여러 서버의 합산 제한이나 DDoS 방어가 아닙니다. 버킷은 최대 100,000개이며 한도 도달 시 새 사용자도 429가 될 수 있습니다. 요청 처리 중 60초 간격으로 5분 이상 사용하지 않은 항목을 정리합니다. `allowed_origins`는 브라우저 직접 호출 허용 목록이지 인증 또는 네트워크 방화벽이 아닙니다.

| 상태 | 의미 |
|---|---|
| 202 | DB 또는 실패 파일에 저장 완료 |
| 400 | 입력/JSON/gzip 오류 |
| 401 / 403 | 인증 실패 / 게임 불일치 |
| 413 / 415 | 크기 초과 / 콘텐츠 형식 미지원 |
| 429 | 사용자 요청 속도 제한 또는 속도 제한 버킷 수 상한 |
| 500 | 예상하지 못한 HTTP 처리 예외 (`internal_error`) |
| 503 | 처리/큐 대기 초과·큐 종료·저장 응답 대기 초과·저장 지연·reject 정책의 DB 장애·DB와 파일 모두 실패 등 |

429와 503에는 `Retry-After`를 반환합니다. 요청 취소 시 처리 코드에는 499 반환 경로도 있지만 연결이 이미 끊겼다면 클라이언트가 이 응답을 받는다고 보장할 수 없습니다. Kestrel 자체에서 거절한 요청은 프레임워크 상태 코드/응답 형식을 따를 수 있습니다.

## 비로그인 익명 로그 (`POST /v1/logs/anonymous`)

로그인 전 화면(타이틀·약관·튜토리얼 이탈 등)의 로그를 JWT 없이 받는 경로입니다. 게임의 `app_key`만으로 받고 **로그인 로그와 섞지 않습니다** — 테이블(`game_event_log_anon`), 처리 슬롯·대기실, 큐, 배치 워커, 실패 파일 디렉터리(`{spool_dir}/anonymous`), 복구 워커, DB 시도 슬롯이 모두 따로입니다. 익명 요청이 몰려도 로그인 경로(`/v1/logs`)의 슬롯·큐를 차지하지 않습니다. 공유하는 것은 DB 가용성·종료 상태(RuntimeState)와 수신 순번 카운터뿐이며 `serverId`·`seq` 의미는 로그인 경로와 같습니다(같은 카운터라 두 테이블에 걸쳐서도 `server_id + seq`가 겹치지 않습니다). 기존 `POST /v1/logs`는 그대로이며 토큰 없는 요청은 계속 401입니다.

`Authorization` 헤더는 필요 없고, 보내더라도 검증·사용하지 않습니다. 본문은 로그인 경로와 같은 camelCase JSON입니다.

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "appId": "test-game",
  "anonId": "fedcba9876543210fedcba9876543210",
  "events": [{
    "eventId": "abcdef0123456789abcdef0123456789",
    "type": "title_view",
    "clientTime": "2026-11-19T00:00:00Z",
    "sessionId": "session-1",
    "payload": { "screen": "title" }
  }]
}
```

- `appId`: app_key 문자열만 받습니다. 구형 숫자 appId(JSON 정수)와 형식이 틀린 값은 400입니다.
- `anonId`: 필수. SDK가 설치마다 만드는 32자리 hex(대문자 입력 가능, 소문자로 저장)입니다. **클라이언트가 주장하는 값일 뿐 인증되지 않습니다.** 유저 식별·보상 근거로 쓰지 마세요.
- 이벤트 규칙(eventId 32자리 hex, type·sessionId UTF-8 64바이트 이하, payload JSON 객체, clientTime 범위)은 로그인 경로와 같고 상한만 작습니다: 이벤트 `anon_max_events`(기본 20)개, payload `anon_max_payload_bytes`(기본 4096)바이트, 본문 `anon_max_body_bytes`(기본 64KiB, gzip 해제 크기에도 적용). `Content-Type`·`Content-Encoding` 처리는 로그인 경로와 같습니다.
- 성공은 로그인 경로와 같은 202 `{ requestId, accepted, serverId, seq }`입니다.

**게임별 허용.** 게임 DB `app_tenants`에 행이 있고 `is_active = 1`이며 `anonymous_log_enabled = 1`인 게임만 받습니다. 그 밖(없는 게임·비활성·미허용)은 모두 같은 403 `{"error":"anonymous_log_disabled"}`이라 게임 존재 여부가 드러나지 않습니다. 요청마다 DB를 조회하지 않습니다 — 서버가 `app_tenants` 전체를 메모리에 읽어 두고 `anon_tenant_refresh_seconds`(기본 30초)마다 통째로 바꿉니다. 그래서 허용 플래그를 바꾼 뒤 반영까지 최대 이 주기만큼 걸리고, 임의 appKey가 DB로 가지 않습니다. 다시 읽다 실패하면 직전 목록을 그대로 쓰고(경고 로그), 시작 후 한 번도 읽지 못했으면 익명 요청은 503 `identity_unavailable`입니다(첫 적재 전에는 5초마다 재시도). 게임 DB 연결 문자열이 비어 있으면 허용 게임이 없으므로 모두 403입니다.

**배포 순서.** `anonymous_log_enabled` 컬럼(`TINYINT(1) NOT NULL DEFAULT 0`)은 GameApiCore EF 마이그레이션이 만듭니다. LogServerD는 읽기만 합니다. **GameApiCore 마이그레이션을 먼저 배포한 뒤 이 빌드를 올리세요.** 컬럼이 없으면 시작 시 게임 DB 확인(`SELECT id, app_key, is_active, anonymous_log_enabled FROM app_tenants LIMIT 0`)이 경고를 남기고 익명 경로는 계속 503입니다. 로그인 경로는 이 컬럼을 쓰지 않아 영향이 없습니다.

**속도 제한.** IP별(`anon_ip_rate_per_second` 50 / `anon_ip_burst` 200)과 게임별(`anon_tenant_rate_per_second` 2000 / `anon_tenant_burst` 5000) 토큰 버킷이며 초과 시 429 + `Retry-After`입니다. **기본값은 내부 테스트용으로 넉넉하게 잡았습니다**(2026-11-19, 게임별로 켜고 끌 수 있어서) — 외부 공개 전에 예상 사용량에 맞춰 낮추고, 프록시 뒤라면 실제 클라이언트 IP 설정을 먼저 하세요. 요청은 저장이 끝날 때까지 슬롯을 쥐므로 `anon_inflight`(200)가 처리량 상한이 됩니다. IP 제한은 처리 슬롯을 잡기 전·본문을 읽기 전에 겁니다. 게임별 제한은 게임이 본문 `appId`에 있으므로 JSON 파싱과 허용 확인 직후, 나머지 본문 검증 전에 겁니다(이후 400이 되는 요청도 토큰을 씁니다). 인스턴스별 로컬 제한이며 전역 DDoS 방어가 아닙니다. IP 버킷은 최대 100,000개이고, 가득 찰 만큼 쉰 버킷(버킷이 꽉 차는 시간 이상, 최소 1초)을 10초마다 정리합니다. 상한에 닿으면 새 IP는 429입니다.

> **프록시 뒤 IP 주의.** IP는 `HttpContext.Connection.RemoteIpAddress`입니다. 이 서버에는 ForwardedHeaders 설정이 없으므로 **ALB·리버스 프록시 뒤에서는 모든 클라이언트가 프록시 IP로 보여** IP 제한(기본 초당 2회)이 전체 익명 트래픽에 걸립니다. 프록시 뒤에 둘 때는 신뢰할 프록시를 지정한 ForwardedHeaders 미들웨어를 따로 구성하거나 `anon_ip_*`를 그에 맞게 크게 잡고 상위 계층(WAF 등)에서 IP 제한을 하세요. 신뢰 범위 없이 `X-Forwarded-For`를 그대로 믿으면 클라이언트가 IP를 마음대로 바꿔 제한을 우회합니다.

| 상태 | 익명 경로 의미 |
|---|---|
| 202 | `game_event_log_anon` 또는 익명 실패 파일에 저장 완료 |
| 400 | JSON/gzip 오류, appId(숫자 포함)·anonId·이벤트 형식, 익명 상한 초과 |
| 403 | `anonymous_log_disabled` — 없는 게임·비활성·익명 미허용(구분하지 않음) |
| 413 / 415 | 본문 크기 초과 / 콘텐츠 형식 미지원 |
| 429 | IP별 또는 게임별 속도 제한 |
| 503 | `identity_unavailable`(게임 목록 미적재), `server_busy`(익명 슬롯·큐), `storage_unavailable` |

설정 키(코드 기본값 = 세 appsettings 값): `anon_max_events` 20, `anon_max_payload_bytes` 4096, `anon_max_body_bytes` 65536, `anon_inflight` 200, `anon_waiters` 200, `anon_tenant_refresh_seconds` 30, `anon_tenant_rate_per_second` 2000, `anon_tenant_burst` 5000, `anon_ip_rate_per_second` 50, `anon_ip_burst` 200. `anon_max_body_bytes`가 `max_body_bytes`(Kestrel 전체 상한)보다 크면 Kestrel 상한이 먼저 걸립니다. 익명 큐 길이는 `anon_inflight`와 같습니다(큐에 든 요청은 슬롯을 쥐고 있어 더 쌓이지 않습니다). 배치·DB 시간 제한·실패 정책·복구 주기는 로그인 경로 설정을 같이 씁니다. `/ops/status`의 `anonymous` 항목에 익명 큐·슬롯·워커·스풀·게임 목록 적재 시각이 따로 나옵니다. `/readyz`는 로그인 경로 기준입니다.

## 실패 파일

`spool_dir` 하위의 `pending`: `.tmp → .ready → .done → 삭제`, `corrupt`: 손상 격리, `blocked`: DB 데이터 오류 격리. 익명 경로는 `spool_dir/anonymous` 아래에 같은 구조(`pending`·`corrupt`·`blocked`·`.lock`)를 따로 둡니다. 로그인 스풀은 `anonymous` 디렉터리를 훑지 않고, 파일을 다른 경로 디렉터리로 옮겨도 읽기 검증(로그인 = 양수 user_id·anonId 없음, 익명 = user_id 0·anonId 있음)에서 `corrupt`로 격리되어 엉뚱한 테이블로 들어가지 않습니다. 기존 로그인 스풀 파일은 형식이 같아 그대로 `game_event_log`로 복구됩니다.

- 파일은 `version=1`, `data`, `sha256`을 포함한 JSON이며 체크섬은 data 원문 UTF-8 바이트 기준입니다. 읽기 시 128MiB 상한이 있습니다. 신규 쓰기는 직렬화된 data가 파일당 16MiB 이내가 되도록 HTTP 요청 경계에서 나눕니다. 모든 파일 기록이 끝나야 성공이며 한 요청은 여러 파일로 분할하지 않습니다. 중간 파일 쓰기 실패 시 앞서 완료된 파일은 보존하고 전체 호출은 실패 처리하므로 재시도에 따른 중복이 가능합니다. 이전 버전에서 이미 생성·격리된 128MiB 초과 파일은 자동으로 변환하지 않으며 원본을 보존한 별도 복구 작업이 필요합니다. 이전 필드명의 읽기 호환성은 아래 컬럼 설명을 참고하세요.
- 파일 `Flush(true)` 후 이름을 변경하고 Linux 디렉터리 `fsync`를 합니다.
- 시작 시 및 주기 검사에서 정상 `.tmp`는 복구 대상으로 승격, `.done`은 삭제합니다. 파일 기록과 유지보수는 잠금으로 직렬화합니다.
- `.ready`는 DB 커밋 후에만 완료 표시/삭제하며 파일 IO 오류를 임의로 손상 처리하지 않습니다.
- 복구 때 식별자를 재발급하지 않습니다.
- 이 서버의 프로세스 간 중복 소유를 `.lock` 파일 잠금으로 막습니다. 서버 인스턴스마다 별도 스풀 경로를 사용하며 외부 프로그램과 같은 디렉터리에 동시 기록하지 마세요.

기존 스풀 이동은 해당 서버 정지/백업 후 수행하세요. 자동 이동하지 않습니다. Windows는 디렉터리 fsync를 생략합니다. Linux/EBS 전원 장애 실험은 별도 필요하며 스풀은 디스크 자체 유실까지 보호하지 않습니다.

## 개발자용 회귀·통합 테스트

서버 코드를 수정한 뒤 검증하는 절차입니다. 설치·운영 확인은 [가이드](docs/guide.html)의 단건 전송·DB 저장·장애 복구 절차를 사용하세요. 아래 통합 테스트는 반드시 별도 테스트 DB에서 실행합니다.

Ubuntu / WSL에서는 프로젝트 루트에서 실행합니다. appsettings.dev.json의 DB가 테스트 전용인지 먼저 확인하세요.

```bash
dotnet run --project tests/LogServerD.Tests -c Release
dotnet run --project tests/LogServerD.Tests -c Release -- --mysql-config /home/ubuntu/LogServerD/appsettings.dev.json
```

첫 명령은 DB 연동 인자 없이 회귀 검사를 실행하고, 두 번째는 실제 DB에 테스트 행·테이블을 생성하고 정리합니다. DB가 없으면 기본 DB/테이블도 생성될 수 있습니다. 필요한 권한과 정리 실패 시 주의사항은 아래를 확인하세요.

실행형 테스트이며 실패 시 0이 아닌 종료 코드를 반환합니다.

```powershell
dotnet run --project tests\LogServerD.Tests
dotnet run --project tests\LogServerD.Tests -- --mysql-config C:\LogServerD\appsettings.dev.json
```

통합 테스트는 지정한 DB에 난수 requestId 테스트 로그를 넣어 확인하고 **해당 실행의 테스트 행만 삭제**합니다. DDL은 난수 이름 테스트 테이블로 확인 후 삭제합니다. 단, 초기화도 호출하므로 DB나 기본 `game_event_log`가 없다면 생성하며 이 기본 DB/테이블은 삭제하지 않습니다. 테스트 계정은 SELECT/INSERT/DELETE/CREATE/DROP/UPDATE 권한이 필요하며 운영 계정으로 실행하지 마세요. 강제 종료나 DB 장애로 정리가 실패하면 테스트 행/테이블이 남을 수 있습니다. 파일 장애 시험의 임시 스풀은 출력된 임시 경로에 남습니다.

웹 도구는 브라우저에서 개발 토큰 발급, 단일 요청, 부하 테스트 결과와 파일 로그를 확인합니다.

## Linux / AWS

```bash
dotnet publish src/LogServerD -c Release -o ./publish
dotnet ./publish/LogServerD.dll --config /etc/logserverd/appsettings.json
```

권장 연결은 `HTTPS 클라이언트 → ALB(TLS 종료) → HTTP Kestrel → Aurora MySQL`입니다. ALB에서만 API 접근을 허용하고 Aurora는 전용 계정/TLS를 사용합니다. 직접 HTTPS는 `Kestrel.Endpoints`와 `Kestrel.Certificates`에서 설정합니다. 비밀키/인증서를 저장소에 넣지 마세요. 필요하면 AWS WAF 등 상위 계층 제한을 추가합니다.

## 로그 조회

로그 뷰어는 **Metabase**를 별도로 사용합니다. 실제 설정한 MySQL DB(기본 `game_logs`)에 읽기 전용 계정으로 연결하면 여러 인스턴스가 기록한 `game_event_log`를 조회할 수 있습니다. 이 프로젝트에는 Metabase 설치·실행·연동 자동화나 자체 로그 조회 API가 포함되어 있지 않습니다.

## 코드 구조

```text
src/LogServerD/
  Program.cs          시작 흐름 연결
  ServerSetup.cs      서비스 등록/Kestrel/CORS 구성
  ServerLifecycle.cs  DB·스풀 초기화/종료 처리
  KestrelSettings.cs  엔드포인트·인증서 설정 로드
  Config.cs           JSON/환경 변수
  Authentication.cs   HS256/속도 제한
  LogApi.cs           요청/응답 (/v1/logs, /v1/logs/anonymous)
  AnonymousLogs.cs    익명 경로: 게임 목록 사본/IP·게임별 속도 제한/전용 슬롯·큐·저장소
  Models.cs           모델/순번
  Ingestion.cs        세마포어/채널/워커
  StorageRuntime.cs   DB 재시도 제어/상태/저장 지연 감시
  ApiErrors.cs        공통 HTTP 오류 처리
  MySqlLogStore.cs    Dapper 저장/초기화/DDL
  FileSpool.cs        실패 파일/복구
tests/LogServerD.Tests/
tools/LogTestClient/
```

[Dapper 공식 문서](https://github.com/DapperLib/Dapper), [MySqlConnector 연동 안내](https://mysqlconnector.net/tutorials/dapper/)를 참고했습니다. 대량 부하 성능, Aurora 실환경, Linux 전원 장애는 별도 검증 대상입니다.

## 실행별 서버 ID

`server_id`는 프로세스 실행 시 한 번 생성하는 소문자 32자리 GUID입니다. EC2 이름·인스턴스 메타데이터·설정 JSON·환경 변수는 사용하지 않습니다. 같은 프로세스에서는 설정 객체를 다시 만들어도 동일하며 재시작이나 스케일 아웃으로 실행된 다른 프로세스에는 새 값이 생성됩니다.

- 설정 파일에서 `server_id`를 제거했습니다. 이전 설정 파일에 항목이 남아 있어도 무시합니다.
- 초기화 로그의 `server_id`, 로그 수신 응답의 `serverId`, `/ops/status`의 `serverId`에서 현재 실행 값을 확인합니다.
- GUID는 실행 구분용이며 클라이언트 재전송 식별에는 기존 eventId를 사용합니다.
- 기존 DB 행과 스풀의 serverId는 변경하지 않습니다. 이전 이름 형식과 이전 실행의 GUID도 파일 복구 시 그대로 저장합니다.
- 새 테이블의 컬럼 주석만 실행별 GUID 설명으로 변경합니다. 기존 테이블은 자동 ALTER하지 않습니다.

## 컬럼 간소화 반영

저장 컬럼은 `server_id`, `seq`이며 부팅 ID와 요청 내부 인덱스는 제거했습니다. HTTP 응답도 `serverId`, `seq`를 사용합니다. 기존 실패 파일의 `ingestServerId`, `ingestSeq`는 읽을 때 변환하므로 미처리 로그를 복구할 수 있습니다. 새 형식 파일을 구버전 서버로 되돌려 복구하는 것은 지원하지 않습니다.

모든 컬럼의 한글 설명은 `SchemaSql()`의 SQL `COMMENT`에 정의했습니다. 기존 테이블은 자동 ALTER하지 않으므로 이미 생성된 테이블의 컬럼 이름/주석은 별도로 맞춰야 합니다. 이전 컬럼명을 사용하는 프로그램은 현재 테이블과 함께 실행하기 전에 호환성을 확인해야 합니다.

## Kestrel 표준 설정

선택한 설정 JSON의 `Kestrel` 섹션을 직접 사용합니다. 기존 `listen`, `https` 항목은 지원하지 않습니다. `appsettings.dev.json`의 주소는 HTTP `http://localhost:8093`, HTTPS `https://localhost:8443`이며 둘 다 같은 로그 API를 제공합니다. 이는 코드의 고정 기본 주소가 아닙니다. 현재 `appsettings.json`에는 `http://:8093`, `https://:8443`처럼 호스트가 생략되어 있으므로 로컬 전용 바인딩으로 간주하지 마세요. 로컬 전용은 `localhost`, 전체 인터페이스는 `*`처럼 의도를 명확하게 지정하세요. 웹 테스트 도구는 HTTP 주소를 유지하며 HTTPS 시험 시 전송 대상을 바꾸세요.

로컬 HTTPS는 `dotnet dev-certs https --trust`로 개발 인증서를 준비합니다. 인증서가 없으면 HTTPS 엔드포인트 시작이 실패합니다. HTTP만 필요한 환경에서는 `Endpoints.Https`를 삭제하세요. 운영 ALB에서 TLS를 종료한다면 HTTP만 남길 수 있습니다.

인증서는 `Kestrel.Certificates.Default.Path`(개인키 포함 PFX)와 `Password`에 입력합니다. 둘을 비워두면 개발 인증서를 자동 선택합니다. 상대 경로는 JSON 위치 기준입니다. 운영 비밀번호는 `Kestrel__Certificates__Default__Password` 환경 변수를 권장합니다. 엔드포인트별 `Certificate` 설정도 지원합니다. 설정 변경 후 재시작하세요. `*`는 외부 인터페이스도 열므로 방화벽/보안 그룹을 확인하세요.

## 실행 중 안정성 보강

시작 실패는 파일·표준 오류에 기록하고 종료 코드 1을 반환합니다. 자동 재기동은 systemd 등 외부 관리자가 담당합니다. 메모리 고갈·OS 종료·영속 디스크 유실까지 복구를 보장하지 않습니다.

### DB 장애 정책

- `db_failure_policy=spool`(기본): DB 오류 시 파일 기록까지 성공하면 202. DB와 파일 모두 실패하면 503.
- `db_failure_policy=reject`: 신규 요청의 DB 저장이 실패하면 파일을 새로 만들지 않고 503. 이미 존재하는 스풀 파일은 계속 복구합니다.
- `db_retry_seconds=10`: DB 연결/스키마/권한 오류 후 이 시간 동안 실제 DB 호출을 건너뜁니다. 이후 저장 요청 한 개로 재확인합니다. 신규 저장과 파일 복구가 상태를 공유하며, 성공하면 정상 저장을 재개합니다.
- 위 재시도 상태는 프로세스 내부 상태이며 여러 서버가 공유하지 않습니다. 대기 시간이 지났다고 타이머만으로 DB를 확인하지는 않으며 다음 신규 저장 또는 파일 복구 시도에서 확인합니다.
- 데이터 오류로 여러 요청의 배치가 실패하면 HTTP 요청 단위로 분리하여 재시도합니다. 요청 내부는 분할하지 않습니다. 실패 요청은 정책에 따라 파일 보관 또는 503 처리합니다.
- DB 커밋 결과 불명확, 응답 유실, 재시도에 따른 중복 행은 허용합니다.

### DB 작업 시간 제한과 격리

- `db_timeout_ms=5000`: 실제 저장 구현에 취소를 요청하고 호출 워커의 대기도 제한합니다. 취소를 무시하거나 동기 구간에서 멈춘 DB 작업 때문에 배치·복구 워커가 계속 기다리지 않도록 분리 실행합니다.
- 종료되지 않은 실제 DB 작업까지 포함하여 프로세스당 최대 2개만 실행합니다. 두 작업이 계속 멈춰 있으면 추가 DB 호출을 만들지 않습니다. `spool` 정책은 파일 보관을 계속하며 `reject`는 실패 처리합니다. 진행 중인 작업을 강제로 종료하거나 무제한으로 새 작업을 만들지 않습니다.
- 원래 작업이 끝나면 실행 슬롯·취소 토큰 자원을 반환하고 다음 허용된 시도에서 DB 저장을 재개합니다. 뒤늦은 예외도 관찰하며 이전 작업의 완료가 더 새로운 장애 차단 상태를 해제하지 않게 합니다.
- 시간 초과 후 원래 DB 작업이 커밋에 성공할 수 있습니다. 파일 복구나 클라이언트 재전송과 중복될 수 있으며 기존 eventId로 구분합니다. 늦은 성공은 이미 반환한 응답을 바꾸지 않습니다.
- `/ops/status`의 `detachedDbOperations`는 대기를 끝냈지만 실제로 종료되지 않은 DB 작업 수입니다. `lateDbCompletions`는 그 작업들의 완료 수, `lateDbFailures`는 그중 실패 수입니다. 격리된 작업은 `activeOperations`가 아닌 이 별도 카운터로 확인합니다.
- `spool`에서는 격리된 DB 작업만으로 readiness를 막지 않습니다. `reject`에서는 재시도 대기 중이거나 격리 DB 작업 2개가 남아 있으면 수신 불가로 판단합니다. 정상 종료도 영구 정지한 DB 작업의 커밋 결과까지 기다려 보장하지는 않습니다.
- 두 DB 작업이 영구 정지하면 자동 DB 복귀까지 보장하지는 못합니다. 파일 보관과 경고를 유지하며 원인 조치가 필요합니다. 파일 IO 자체의 영구 정지는 안전한 강제 취소 대상이 아니므로 기존 지연 감지·수신 차단 방식을 유지합니다.

### 복구 및 파일 오류

- 파일 하나의 IO 실패는 파일을 보존하고 다른 파일을 계속 처리합니다. 공통 DB 장애 중에는 재시도 대기 상태가 실제 DB 호출을 억제합니다.
- `recovery_max_files=100`: 회차당 `.tmp/.done` 유지보수에 최대 100개, `.ready` 복구에 별도로 최대 100개를 선택합니다. 파일명 기준으로 순환하여 일부 실패 파일이 뒤의 파일을 계속 막지 않게 합니다. 엄격한 시간순 처리는 아니며 파일 선택과 상태 집계의 디렉터리 스캔 자체를 100개로 제한하지는 않습니다. 복구는 시작 직후 시도하고 `recovery_seconds`(기본 30초, 허용 범위 1~3600초) 주기로 반복합니다.
- `corrupt`: 형식/체크섬 손상 파일. `blocked`: DB 데이터 오류로 자동 재시도가 해결하지 못한 파일. **삭제하지 않으며 자동 재처리하지 않습니다.** 운영자가 원인과 파일 내용을 확인해야 합니다. 파일 전체가 보존되므로 같은 파일의 정상 레코드도 포함될 수 있습니다.
- 현재 DB 데이터 오류 분류는 MySQL 오류 번호 `1048`, `1264`, `1292`, `1366`, `1406`, `3140`입니다. 나머지 DB 오류를 모두 영구 데이터 오류로 간주하지 않습니다. 파일 보관으로 202를 받은 로그도 이후 `blocked` 또는 `corrupt`로 격리되면 DB 반영에 수동 조치가 필요합니다.
- blocked 파일은 원인 해결 후 서버를 정지하고 백업한 다음 고유한 `.ready` 파일명으로 pending에 옮겨 재처리할 수 있습니다. 내용을 수정한다면 data 체크섬도 재계산해야 합니다. corrupt 파일은 무조건 ready로 바꾸지 마세요.
- `spool_min_free_bytes=268435456`: 각 파일 기록 전 디스크 여유에서 직렬화된 data 크기와 부가 정보 여유분 1KiB를 뺀 값이 256MiB 이상인지 검사합니다. 파일 전체의 부가 정보·동시 디스크 사용까지 예약하는 기능은 아닙니다. Linux에서는 실제 기록 대상인 `spool_dir/pending` 경로를 `DriveInfo`에 전달하여 해당 경로가 속한 파일시스템의 사용 가능한 공간을 조회합니다. 별도 마운트와 심볼릭 링크 대상도 반영하며 루트(`/`) 디스크 값으로 대체하지 않습니다. 쓰기 전 검사와 `/ops/status`의 `diskFreeBytes` 표본은 같은 조회 함수를 사용합니다. 조회 실패 시 쓰기를 실패 처리하며 상태 집계 실패 시 이전 표본이 남으므로 `sampledAt`도 확인하세요. Windows는 기존 드라이브 기준 동작을 유지합니다.
- 이 검사는 현재 경로의 여유 공간을 확인하는 기능이지 지정 EBS 볼륨이 마운트되었음을 보증하는 기능은 아닙니다. 마운트 누락으로 경로가 루트 파일시스템에 만들어지는 상황은 배포 시 별도로 확인해야 합니다. inode·쿼터·쓰기 권한·읽기 전용 상태 및 동시 사용으로 실제 쓰기가 실패할 가능성도 남아 있습니다.
- `.tmp` 재점검은 기록 작업과 같은 잠금을 사용합니다. 새 파일을 쓰는 도중 복구 루프가 가져가지 않습니다.
- 진단 로그 출력 자체의 예외는 저장 루프와 분리하고 횟수를 기록합니다. 치명적 프로세스 오류를 무조건 무시하지는 않습니다.

### 응답·상태 확인

- `response_timeout_ms=15000`: 큐 투입 후 응답 대기 상한. 초과하면 503이나 **이미 큐에 받은 저장은 계속**합니다. 클라이언트는 같은 ID로 재시도해야 합니다.
- `storage_stall_ms=15000`: 저장/복구/파일 검사 작업이 이 이상 지연되면 readiness 실패 및 신규 요청 503 처리. 진행 중인 파일 IO를 강제 종료하거나 동시 쓰기로 대체하지 않습니다. 작업이 끝나면 상태를 회복합니다.
- `monitor_seconds=5`: 활성 작업 지연 및 종료되지 않은 격리 DB 작업의 경고 주기. 스풀 적체/격리 파일은 복구 회차에서 상태 갱신 및 경고를 남깁니다.
- `GET /healthz`: 프로세스 생존 확인.
- `GET /readyz`: 배치 워커 실행 여부, 저장 작업 지연, reject 정책의 DB 재시도 대기 상태를 반영해 200/503 반환. 디스크 전체 및 DB 실시간 접속을 모두 검사하는 기능은 아닙니다.
- 재시도 대기 시간이 지나면 DB 재접속 확인 전에도 readiness가 회복될 수 있습니다. `spool` 정책에서는 DB 장애만으로 readiness를 실패 처리하지 않으며 디스크 부족도 즉시 readiness에 반영되는 것은 아닙니다. readiness 200을 DB·파일 저장 성공 보증으로 사용하지 마세요.
- `GET /ops/status`: `X-Ops-Token` 헤더 필요. `ops_token`이 비어 있으면 404로 비활성화합니다. 운영은 `LOGSERVER_OPS_TOKEN` 환경 변수로 충분히 긴 무작위 키를 설정하고 HTTPS 또는 제한된 내부망에서만 사용하세요.
- 상세 상태: 실행/대기 요청 수, 채널에 남은 요청 수, 최근 DB/파일 저장 성공 시각, 최근 DB 대기 시간(실패·시간 초과 포함), 실패 횟수, 활성 작업과 경과 시간, 스풀 파일 수/바이트/디스크 여유/표본 시각. DB·파일 성공 시각은 Unix 밀리초이며 해당 프로세스에서 성공한 적이 없으면 0입니다. `oldestPendingAt`은 `.ready` 파일의 가장 오래된 수정 시각이지 이벤트 발생 시각이 아닙니다. DB 실패 수는 실제 저장 시도의 실패·대기 시간 초과를 세며 재시도 대기로 생략된 호출은 포함하지 않습니다. 파일 저장 실패 수는 신규 스풀 쓰기 실패이며 모든 복구 IO 오류의 합계가 아닙니다.
- 상세 상태의 디스크 수치는 주기 표본입니다. 표본이 오래되면 검사 자체의 지연 여부도 확인하세요. 외부 알림 시스템 연동은 별도 운영 작업입니다.
- 503 오류 코드: `server_busy` 또는 `storage_unavailable`. 예상 밖의 HTTP 예외는 상세 내용을 노출하지 않고 500 `internal_error`와 `traceId`를 반환합니다.

### 검증 범위

자동 장애 주입으로 DB 장애/회복, 파일 IO 실패, 디스크 여유 기준 미달, 진단 로그 출력 실패, 문제 파일 격리, 회차 순환, 지연 상태와 응답 시간 제한을 검증합니다. 로컬 MySQL 통합 테스트는 실제 데이터 오류 분류와 분할 INSERT의 전체 트랜잭션 롤백도 검사합니다. 테스트 임시 서버는 종료하고 테스트가 만든 DB 행/테이블만 정리합니다.

Linux 별도 마운트 검증은 아래처럼 독립 실행합니다. `.NET 10 SDK`와 GNU `df`, 루트보다 사용 가능한 공간이 32MiB 이상 적은 쓰기 가능한 별도 파일시스템이 필요합니다. 예제의 `/dev/shm`은 검증용 tmpfs이며 운영 영속 스풀 경로로 사용하지 않습니다. 기존 파일이나 마운트 설정을 변경하지 않고 고유한 테스트 하위 폴더와 임시 심볼릭 링크만 생성·정리합니다. DB와 HTTP 서버는 사용하지 않습니다.

```bash
dotnet run --project tests/LogServerD.Tests -c Release -- --spool-mount /dev/shm
```

Ubuntu/WSL에서 별도 마운트 하위 경로와 심볼릭 링크를 대상으로 상태 값의 `df` 일치, 대상 볼륨 기준 쓰기 거절, 정상 저장, 경로 조회 실패 처리 등 8개 검증을 통과했습니다. [사용한 .NET 디스크 조회 구현](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.IO.FileSystem.DriveInfo/src/System/IO/DriveInfo.Unix.cs)은 전달된 경로로 운영체제 파일시스템 공간 정보를 조회합니다.

장시간 부하, 운영 Aurora 장애 전환, Linux/EBS 전원 장애 및 실제 디스크 고갈은 아직 별도 실환경 검증이 필요합니다. 파일 IO가 OS 수준에서 영구 정지하면 감지/신규 요청 제한은 가능하지만 애플리케이션만으로 안전하게 강제 복구할 수는 없습니다.

**부하 측정(2026-11-19, 개발 PC 한 대).** 한 인스턴스·한 경로가 초당 이벤트 약 7,000건(요청당 10건이면 약 700요청/초)까지 받고, 넘치면 503 `server_busy` 로 거절하며 받은 건은 전부 저장했습니다. 운영 용량이 아닙니다 — 결과·해석·다시 재는 법은 [docs/load-test-results.md](docs/load-test-results.md), 스크립트는 [tools/load-bench](tools/load-bench/README.md).
