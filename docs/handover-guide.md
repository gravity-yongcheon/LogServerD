# LogServerD 설치·개발·운영 절차

기준일: 2026-09-17  

설정, API 연동, 배포 및 장애 대응 절차를 설명합니다. 로컬 실행 예제는 [처음 사용하기](getting-started.md)를 참고하세요.

이 문서는 현재 C# 구현을 기준으로 합니다. 경로·주소·계정 예시는 수신 팀 환경에 맞게 변경해야 하며, 성능 수치나 무손실을 보장하는 계약서는 아닙니다.

## 1. 먼저 알아야 할 사항

1. 이 서버는 **게임 이벤트 로그 수집기**입니다. 로그인·결제·아이템 처리 자체를 수행하지 않습니다.
2. 인증은 Game API에서 발급한 HS256 JWT로 매 요청 검증합니다. Redis는 필요하지 않습니다.
3. **202는 MySQL 저장 또는 영속 스풀 파일 보관 완료**입니다. DB 조회에 즉시 나타나지 않을 수 있습니다.
4. 중복 저장은 허용합니다. 재전송 시 동일 이벤트의 eventId를 유지하며, 정확히 한 번 저장은 보장하지 않습니다.
5. 스풀은 복구할 원본 데이터입니다. 운영 로그 파일처럼 지우거나 서버와 함께 폐기하면 안 됩니다.
6. 서버 종료는 미완료 작업 정리를 위해 60초를 넘을 수 있습니다. 강제 종료·디스크 유실까지 보호하지 않습니다.
7. 실제 Aurora·ALB·장시간 부하는 수신 팀의 배포 환경에서 승인 테스트를 해야 합니다.

클라이언트가 보낸 로그는 조작될 수 있습니다. 재화·결제의 확정 원장으로 사용하지 말고, 필요하면 Game API가 확인한 이벤트를 별도로 기록하세요.

## 2. 전달 범위와 담당 업무

| 구성 | 용도 | 운영 서버에 필요 |
|---|---|---|
| src/LogServerD | 로그 수집 서버 | publish 산출물 필요 |
| log4net.config | 서버 콘솔·파일 로그 설정 | 필요, publish에 포함 |
| appsettings.json / appsettings.dev.json | 로컬 / 개발 독립 설정 | 선택할 파일을 별도 배치 |
| tools/LogTestClient | 로컬 웹 테스트·부하 테스트 도구 | 불필요, 외부 공개 금지 |
| tests/LogServerD.Tests | 실행형 회귀·통합 테스트 | 불필요 |
| docs | 연동·운영·메타베이스 문서 | 담당자에게 전달 |

서버 설정 JSON은 Git 제외 대상일 수 있습니다. 전달본에 있는지 확인하고, 기존 팀의 비밀번호·JWT 키·ops_token은 전달용 값으로 교체하거나 제거하세요. 실제 비밀값은 별도 보안 채널로 관리합니다. bin/obj, 실제 spool, 운영 logs를 일반 소스 전달 ZIP에 섞지 않습니다. 서비스 이관용 스풀은 별도 통제된 절차로 전달합니다.

수신 팀이 정할 항목:

- 앱 ID, JWT 발급자·대상·키, 토큰 수명, 키 교체 절차
- 이벤트 이름과 payload 필드, 개인정보 제외·보관 기준
- DB/계정/TLS, ALB 주소와 보안 그룹, CORS Origin
- 인스턴스별 영속 스풀 볼륨, 경보 수신자, 백업·복구·축소 절차
- 목표 사용자 수가 아닌 **실제 초당 요청/이벤트 수**, 배치 크기와 허용 지연

## 3. 구조와 저장 보장 범위

```text
클라이언트 → HTTPS / ALB → LogServerD
  → 수신 가능 상태 확인
  → SemaphoreSlim 처리 슬롯 확보
  → JWT · 사용자 요청 속도 · 본문 검증
  → Channel 저장 큐
  → 배치 워커 → MySQL 트랜잭션
                 ├ 성공 → 202
                 └ 실패 → spool 정책: 파일 보관 성공 시 202, 실패 시 503
                           reject 정책: 파일 없이 503
```

세마포어 슬롯은 검증부터 DB/파일 처리 완료까지 점유합니다. 저장 큐는 Channel이며 이벤트가 아닌 HTTP 요청 묶음을 담습니다. 큐에 들어간 작업은 HTTP 연결이 끊겨도 저장을 계속합니다.

응답이 유실되거나 응답 대기 시간이 초과하면, 클라이언트는 실패로 판단했어도 서버에는 저장될 수 있습니다. DB 커밋 결과가 불명확한 경우 스풀 복구로 중복이 생길 수도 있습니다.

서버 시작에는 DB 연결과 스풀 준비가 필요합니다. **spool 정책도 DB가 없는 상태에서 새 프로세스를 기동하는 기능은 아닙니다.**

## 4. 로컬 설치와 첫 실행

필수: .NET 10 SDK, 연결 가능한 MySQL, 스풀·로그 폴더 쓰기 권한.

```powershell
cd C:\LogServerD
dotnet --info
dotnet build LogServerD.sln -c Release
dotnet run --project src\LogServerD -- --config C:\LogServerD\appsettings.json
```

별도 터미널에서 확인합니다.

```powershell
Invoke-RestMethod http://127.0.0.1:8093/healthz
Invoke-RestMethod http://127.0.0.1:8093/readyz
```

- healthz: 프로세스 생존 확인
- readyz: 현재 수신 가능 판단. DB·디스크의 실시간 성공 보장은 아님
- 종료: Ctrl+C. 즉시 창을 강제 종료하지 말고 정리를 기다립니다.

DB/테이블이 없으면 생성합니다. 기존 테이블은 자동 마이그레이션하지 않습니다. 초기 생성 계정에는 CREATE 권한이 필요하고, 기존 테이블 사용에는 SELECT/INSERT 및 연결·메타데이터 조회가 가능해야 합니다. 운영은 root 대신 전용 계정을 사용하세요.

## 5. 설정 파일

### 5.1 선택 규칙

- 기본: 현재 작업 디렉터리의 appsettings.json
- 개발: `--config /절대경로/appsettings.dev.json`
- 두 파일은 독립 설정입니다. 누락 항목은 코드 기본값을 사용하며 다른 파일 값으로 보충하지 않습니다.
- ASPNETCORE_ENVIRONMENT만 변경해도 appsettings.dev.json이 선택되는 것은 아닙니다.
- 변경 후 서버를 재시작합니다.
- 서버 설정 키는 snake_case, Kestrel·Logging은 아래 예시 구조를 따릅니다.

### 5.2 배포용 설정 작성 예시

아래 예시는 로컬 HTTP 확인용이며 JSON 안에 주석을 넣지 않습니다. 실제 운영에서는 DB TLS와 외부 HTTPS를 설정하세요. 빈 JWT 키는 환경 변수로 공급하지 않으면 시작이 거절됩니다.

```json
{
  "mysql": {
    "host": "127.0.0.1",
    "port": 3306,
    "user": "log_writer",
    "password": "",
    "database": "game_logs",
    "tls": false
  },
  "spool_dir": "./spool",
  "jwt_secret": "",
  "jwt_issuer": "game-api",
  "jwt_audience": "game-log",
  "allowed_origins": [],
  "inflight": 500,
  "waiters": 500,
  "acquire_ms": 1000,
  "db_writers": 4,
  "batch_events": 300,
  "flush_ms": 100,
  "db_timeout_ms": 5000,
  "recovery_seconds": 30,
  "max_body_bytes": 262144,
  "max_events": 100,
  "rate_per_second": 5,
  "rate_burst": 10,
  "db_failure_policy": "spool",
  "db_retry_seconds": 10,
  "storage_stall_ms": 15000,
  "response_timeout_ms": 15000,
  "monitor_seconds": 5,
  "recovery_max_files": 100,
  "spool_min_free_bytes": 268435456,
  "ops_token": "",
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://127.0.0.1:8093" }
    }
  },
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "LogServerD": "Information",
      "Microsoft.Hosting.Lifetime": "Information"
    }
  }
}
```

로그 서버별 설정에 server_id를 넣지 않습니다. 실행마다 자동 생성되는 GUID입니다.

### 5.3 비밀값과 경로

| 항목 | 적용 방식 |
|---|---|
| LOGSERVER_MYSQL_CONNECTION_STRING | .NET MySqlConnector 연결 문자열, JSON mysql보다 우선 |
| LOGSERVER_GAME_DB_CONNECTION_STRING | 게임 DB(app_tenants, users) 읽기 전용 연결 문자열, game_db.connection_string보다 우선. 비면 신형 토큰 401 |
| LOGSERVER_JWT_SECRET | HS256 키의 원문 UTF-8, jwt_secret보다 우선 |
| LOGSERVER_OPS_TOKEN | 운영 상태 API 키, ops_token보다 우선 |
| Kestrel__… | Kestrel 환경 변수 덮어쓰기 |
| Logging__LogLevel__Default 등 | 선택한 파일의 Logging보다 우선, 해당 Logging 실행 인자가 있으면 인자 우선 |
| spool_dir 상대 경로 | 선택한 JSON 파일의 폴더 기준 |
| 인증서 상대 경로 | 선택한 JSON 파일의 폴더 기준 |
| logs/logserver.log | 프로세스 작업 디렉터리 기준 |

나머지 서버 설정이 모두 일반 환경 변수로 덮어써지는 것은 아닙니다. 연결 문자열 예시 형식은 `Server=DB_HOST;Port=3306;User ID=log_writer;Password=SECRET;Database=game_logs;SslMode=VerifyFull`입니다. 실제 비밀값을 명령 이력·티켓·소스에 남기지 마세요. Aurora CA 신뢰 설정은 배포 환경에 맞게 준비합니다.

연결 문자열을 사용해도 코드가 연결 풀 최대 4, 연결 제한 5초 등의 값을 다시 적용합니다. 상세 주석은 [Config.cs](../src/LogServerD/Config.cs), 연결 설정은 [MySqlLogStore.cs](../src/LogServerD/MySqlLogStore.cs)를 확인하세요.

### 5.4 제한값 해석

| 설정 | 코드 기본값 | 의미 |
|---|---:|---|
| inflight | 500 | 저장 완료까지 점유하는 요청 슬롯 |
| waiters | 500 | 슬롯 확보 전 대기 요청 상한, 가득 차면 즉시 503 |
| acquire_ms | 1,000ms | 슬롯 확보와 Channel 입력 각각의 대기 제한 |
| db_writers | 4 | DB 병렬 저장 워커 수(경로별). 큐 용량은 inflight와 같음 |
| batch_events / flush_ms | 300 / 100ms | 배치 목표 이벤트 수 / 수집 대기 시간 |
| db_timeout_ms | 5,000ms | DB 작업 대기 제한 |
| response_timeout_ms | 15,000ms | 큐 입력 이후 HTTP 응답 대기 제한 |
| rate_per_second / rate_burst | 5 / 10 | 앱·사용자별 요청 토큰 보충량 / 순간 허용량 |
| recovery_seconds / recovery_max_files | 30초 / 100 | 복구 검사 주기 / 회차별 파일 수 제한 |
| spool_min_free_bytes | 256MiB | 파일 쓰기 전 남겨 둘 최소 디스크 여유 |

세마포어, 큐, 배치 크기를 모두 크게 올리는 것이 성능 향상을 뜻하지는 않습니다. 메모리와 응답 지연이 늘 수 있습니다. 사용자별 제한은 **인스턴스 로컬**이고 여러 서버의 전역 제한이나 DDoS 방어가 아닙니다.

## 6. Game API의 JWT 발급 계약

Game API가 HS256으로 서명하고 클라이언트는 받은 토큰만 전송합니다. **서명 비밀키를 H5/게임 클라이언트에 배포하지 마세요.**

| 항목 | 요구사항 |
|---|---|
| alg | HS256만 지원 |
| iss / aud | 서버 설정과 일치, aud는 문자열 또는 해당 값이 포함된 배열 |
| sub | users.external_user_id. 소문자 hex 36자 UUID(`Guid.NewGuid().ToString()` 형식) |
| app_id | app_tenants.app_key JSON 문자열(소문자·숫자·`-`·`_` 2~32자, 첫 글자 문자·숫자), 요청 본문 appId와 문자열로 일치 |
| scope | 공백 구분 목록에 log:write 포함 |
| exp | 미래의 Unix 초, 필수 |
| nbf | 선택, 있으면 현재 시각 이전 또는 동일 |

JWT에는 DB 내부 번호를 싣지 않습니다. 로그 서버가 게임 DB(game_db.connection_string, SELECT 전용)에서 `app_tenants.id`(app_key, is_active=1)와 `users.id`(app_id + external_user_id)를 조회해 저장용 내부 번호로 바꿉니다. 저장 테이블과 스풀 형식은 그대로입니다. 형식이 틀린 토큰은 DB를 조회하지 않고 401, 게임 DB에 없는 테넌트·유저도 401, 게임 DB 조회 실패는 503입니다.

**구형 토큰 유예(2026-10-29까지).** 숫자 app_id(양수 INT) + 십진 문자열 sub(양수 BIGINT) 토큰도 지금처럼 받으며 게임 DB를 조회하지 않습니다. 본문 appId는 JSON 정수·문자열 모두 받아 문자열로 바꾼 뒤 토큰 app_id와 Ordinal 비교합니다(본문 `"7"` + 토큰 `7`도 통과).

운영 키는 32바이트 이상의 충분히 무작위인 값으로 정하고 발급/검증 서버에 같은 원문을 공급합니다. jwt_public_key는 지원하지 않습니다. 만료 전 강제 폐기나 다중 키 롤링은 현재 별도 기능이 없으므로 짧은 토큰 수명과 키 교체 계획을 협의하세요.

토큰은 최초 연결 때만 확인하는 것이 아니라 모든 HTTP 요청에서 확인합니다.

## 7. 클라이언트 연동

### 7.1 요청

`POST /v1/logs`

```http
Authorization: Bearer <GAME_API_TOKEN>
Content-Type: application/json
```

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "appId": "test-game",
  "events": [
    {
      "eventId": "abcdef0123456789abcdef0123456789",
      "type": "item_acquire",
      "clientTime": "2026-09-17T03:00:00Z",
      "sessionId": "session-001",
      "payload": {
        "item_id": 1001,
        "quantity": 3,
        "source": "stage_reward"
      }
    }
  ]
}
```

필드명 대소문자를 그대로 사용하세요. 예제 ID는 설명용입니다. 실제로는 새 요청/이벤트마다 새 ID를 생성합니다. C#은 `Guid.NewGuid().ToString("N")`, 브라우저는 `crypto.randomUUID().replaceAll("-", "")`를 사용할 수 있습니다.

| 입력 | 제한 |
|---|---|
| requestId / eventId | 하이픈 없는 32자리 hex, 저장 시 소문자 |
| events | 기본 최대 100개, 빈 배열 금지 |
| 본문 | 기본 256KiB, gzip 전송 크기와 해제 크기에 각각 적용 |
| payload | 이벤트별 16KiB 이하 JSON 객체 |
| type | 공백 아닌 UTF-8 64바이트 이하 |
| sessionId | 선택/null 허용, UTF-8 64바이트 이하 |
| clientTime | 선택/null 허용, 입력 시 날짜·오프셋 포함 권장, UTC 연도 1000 이상 |

gzip 사용 시 실제 압축된 본문과 `Content-Encoding: gzip`을 함께 보냅니다. 문자열에 헤더만 추가하면 안 됩니다. 본문에 userId를 넣어 사용자를 변경할 수 없으며, 저장 user_id는 JWT sub에서 가져옵니다.

H5에서 직접 호출한다면 정확한 페이지 Origin을 allowed_origins에 등록하고 실제 브라우저로 CORS를 확인하세요. C# 웹 테스트 프록시 성공만으로 CORS 검증을 대신할 수 없습니다.

### 7.2 성공 응답

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "accepted": 1,
  "serverId": "a28c572a9c224a3995d56b7d315d465e",
  "seq": 1
}
```

HTTP 상태는 202입니다. accepted는 요청 수가 아니라 이벤트 수입니다. 응답만으로 DB 저장과 스풀 보관을 구분하지 않습니다.

serverId + seq는 서버 실행 내 수신 묶음 추적용입니다. 재시작마다 serverId가 바뀌고 seq는 초기화됩니다. 전역 순서·DB 커밋 순서·중복 방지를 보장하지 않습니다. JS에서 seq 등 큰 정수의 정밀도에도 주의하세요.

### 7.3 실패와 재전송

| 상태 | 처리 지침 |
|---|---|
| 400 | 본문 오류 수정. 동일한 잘못된 요청을 무한 재시도하지 않음 |
| 401 | 토큰 만료·서명·클레임 확인, Game API에서 갱신. 게임 DB에 없는 테넌트·유저도 401 |
| 403 | 토큰 app_id와 요청 appId 확인 |
| 413 / 415 | 크기·압축·Content-Type 수정 |
| 429 | Retry-After를 고려해 지연 후 재시도 |
| 503 | server_busy / storage_unavailable / identity_unavailable(게임 DB 조회 실패) 확인, 지연 후 재시도 |
| 500 | traceId와 시각을 운영팀에 전달, 제한된 재시도 |
| 응답 유실·타임아웃 | 저장 여부 불명확. 동일 ID로 제한된 재시도 |

권장 클라이언트 정책은 게임 플레이와 전송을 분리하고, 재시도에 지수 백오프·지터·횟수/보관량 제한을 두는 것입니다. 이 정책은 서버가 대신 구현하지 않습니다. 허용 유실 수준에 따라 클라이언트 영속 보관 여부도 프로젝트에서 정해야 합니다.

- 같은 묶음을 재전송할 때 requestId와 eventId를 유지합니다.
- 묶음을 나눠 새 요청을 만들더라도 동일 이벤트의 eventId는 유지합니다.
- 202를 받은 묶음은 정상 처리로 보고 클라이언트 대기 목록에서 제거할 수 있습니다.
- 서버는 eventId 중복을 자동 제거하지 않습니다. 분석 시 필요하면 app_id와 event_id 기준으로 구분하세요.

## 8. DB와 조회

기본 DB는 game_logs, 테이블은 game_event_log입니다. DB 이름은 설정 가능하지만 테이블 이름은 코드에 고정돼 있습니다. 여러 인스턴스가 같은 호환 테이블을 사용할 수 있습니다.

- 자동 생성은 DB/테이블이 없을 때만 수행합니다.
- 기존 컬럼의 SELECT 가능 여부를 확인하지만 타입·인덱스·파티션의 완전한 호환성 검증은 아닙니다.
- 파티션은 UTC received_at 기준 `YEARWEEK(received_at,3) % 100`의 1~53입니다.
- 연도가 바뀌어도 같은 파티션에 데이터가 쌓입니다. 자동 만료·삭제는 없습니다.
- 주차 파티션을 지우면 여러 연도의 해당 주 데이터가 함께 삭제될 수 있으므로 임의 TRUNCATE/DROP을 하지 마세요.
- 백업·보관 기간·복구 목표는 운영팀에서 별도로 정합니다.

조회 도구는 Metabase를 사용합니다. 쓰기 계정과 분리한 읽기 전용 MySQL 연결을 만들고 [메타베이스 안내](metabase-test-guide.md), [SQL 예제 6종](metabase-test-queries.sql)을 사용하세요. 질문·대시보드 자동 설치 기능은 없습니다. 예제 SQL의 게임·실행 ID·시간 필터는 필수로 좁혀 사용합니다.

테스트 payload의 is_test와 test_run_id로 운영 데이터와 구분합니다. 전체 행 수가 같다고 누락이 없다고 단정하지 말고 수락된 eventId가 DB에 있는지 대조하세요.

## 9. Linux 배포 예시

### 9.1 빌드 산출물 준비

아래는 프레임워크 종속 배포 예시입니다. 빌드 머신은 .NET 10 SDK, 실행 머신은 ASP.NET Core Runtime 10이 필요합니다. [Microsoft 배포 안내](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/linux-nginx?view=aspnetcore-10.0)를 참고하세요.

```bash
dotnet publish src/LogServerD/LogServerD.csproj -c Release --self-contained false -o ./publish
```

publish 전체를 /opt/logserverd에 배치합니다. DLL 하나만 복사하지 마세요. log4net.config가 포함됐는지 확인하고, 서버 JSON과 비밀값은 별도로 /etc/logserverd에 배치합니다.

예시 경로:

```text
/opt/logserverd/                  실행 파일·의존 라이브러리·log4net.config
/etc/logserverd/appsettings.json  배포 환경 설정
/etc/logserverd/logserverd.env    보호된 환경 변수 파일
/var/lib/logserverd/              프로세스 작업 디렉터리
/var/lib/logserverd/logs/         운영 진단 로그
/var/lib/logserverd/spool/        해당 인스턴스의 영속 볼륨
```

spool_dir는 운영에서 `/var/lib/logserverd/spool`처럼 절대 경로 사용을 권장합니다. 디렉터리를 만들기 전에 영속 볼륨의 마운트를 구성하세요. 별도 서비스 계정 logserverd가 실행 파일과 설정을 읽고, 작업 디렉터리/logs/spool에 필요한 쓰기 권한을 가져야 합니다. 실행 파일은 서비스 계정이 수정하지 못하도록 관리하세요.

```bash
dotnet --list-runtimes
findmnt -T /var/lib/logserverd/spool
df -h /var/lib/logserverd/spool
```

출력이 의도한 볼륨인지 확인하세요. 디렉터리가 있다는 사실만으로 영속 볼륨이 마운트됐다고 판단하지 않습니다.

### 9.2 systemd 서비스 예시

서비스 계정·경로·환경 파일을 먼저 준비하고 다음 내용을 /etc/systemd/system/logserverd.service로 등록합니다. dotnet의 실제 위치는 `command -v dotnet`으로 확인하세요.

```ini
[Unit]
Description=LogServerD game log collector
Wants=network-online.target
After=network-online.target
RequiresMountsFor=/var/lib/logserverd/spool

[Service]
Type=simple
User=logserverd
Group=logserverd
WorkingDirectory=/var/lib/logserverd
ExecStart=/usr/bin/dotnet /opt/logserverd/LogServerD.dll --config /etc/logserverd/appsettings.json
EnvironmentFile=/etc/logserverd/logserverd.env
Restart=on-failure
RestartSec=5
TimeoutStopSec=infinity
UMask=0077
NoNewPrivileges=true

[Install]
WantedBy=multi-user.target
```

이 예시는 **미완료 저장 보존을 우선**해 systemd 자동 강제 종료 시간을 무제한으로 둡니다. 디스크 IO가 멈추면 서비스 종료도 계속 기다릴 수 있으므로 중지 지연 경보와 수동 대응 담당자가 필요합니다. 조직 정책상 유한한 TimeoutStopSec을 쓰면 제한 초과 시 미완료 데이터 위험을 수용하고 사전에 스풀을 보존해야 합니다. 컨테이너·배포 에이전트·인스턴스 종료 제한도 별도로 확인하세요. [systemd 종료 시간 설정](https://github.com/systemd/systemd/blob/main/man/systemd.service.xml)을 참고하세요.

환경 파일에는 LOGSERVER_JWT_SECRET, LOGSERVER_MYSQL_CONNECTION_STRING, LOGSERVER_GAME_DB_CONNECTION_STRING, 필요 시 LOGSERVER_OPS_TOKEN을 넣습니다. 실제 키는 예제 문서에 적지 않으며 파일 권한을 제한합니다. systemd 환경 파일은 쉘 스크립트가 아니므로 export나 명령 치환을 사용하지 않습니다.

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now logserverd
sudo systemctl status logserverd
sudo journalctl -u logserverd -n 100 --no-pager
curl --fail http://127.0.0.1:8093/healthz
curl --fail http://127.0.0.1:8093/readyz
```

이 명령은 가이드 예시이며 작성 과정에서 대상 서버에 실행하지 않았습니다.

### 9.3 HTTPS·ALB

권장 구성은 외부 HTTPS → ALB TLS 종료 → 제한된 내부 HTTP → Kestrel입니다.

- ALB 뒤에서는 Kestrel 주소를 `http://*:8093` 등 인스턴스에서 수신 가능한 주소로 설정합니다.
- 인스턴스 보안 그룹은 해당 포트를 ALB에서만 접근하도록 제한합니다.
- ALB Target Group에 인스턴스와 포트를 등록하고 HTTP GET /readyz, 성공 코드 200으로 헬스체크를 설정합니다. 단순 생존 확인은 /healthz입니다. /health는 구현돼 있지 않습니다.
- 모든 타깃이 비정상이면 ALB가 fail-open으로 요청을 보낼 수 있으므로 헬스체크만으로 차단을 보장하지 않습니다. [AWS 헬스체크 문서](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/target-group-health-checks.html)
- ops/status는 외부에 공개하지 말고 내부 접근과 운영 키로 제한합니다.
- 요청 타임아웃·등록 해제 지연은 앱 응답 대기와 종료 유예를 고려해 설정합니다. 원본 클라이언트 IP나 Forwarded Headers에 의존하는 기능을 추가할 때는 신뢰할 프록시 설정을 별도로 검토하세요.

직접 HTTPS를 제공하려면 Kestrel에 HTTPS Endpoint와 개인키 포함 PFX 인증서를 설정합니다. 로컬 개발 인증서를 운영 인증서로 사용하지 마세요. 자세한 설정은 [README](../README.md)를 참고하세요.

## 10. 상태 확인과 알림

| API | 인증 | 용도 |
|---|---|---|
| GET /healthz | 없음 | 프로세스 생존 |
| GET /readyz | 없음 | 현재 수신 가능 상태, 200/503 |
| GET /ops/status | X-Ops-Token | 상세 상태, 키 미설정 시 404 |

ops/status에서 확인할 항목:

- stopping, ready, batchWorkerRunning
- activeRequests, waitingRequests, queueCount
- dbFailures, spoolFailures, workerFailures, diagnosticLoggingFailures
- detachedDbOperations, lateDbCompletions, lateDbFailures
- lastDbSuccessUnixMs, lastSpoolSuccessUnixMs, lastDbDurationMs
- spool의 pendingFiles/pendingBytes/corruptFiles/blockedFiles/diskFreeBytes/sampledAt

상태 API에는 운영 토큰을 URL 쿼리가 아닌 헤더로 보내세요. 상태 값은 프로세스 재시작 시 초기화되거나 주기 표본일 수 있습니다. DB 실패 후 spool 보관이 가능하면 ready가 true일 수 있고 디스크 부족이 즉시 반영되지 않을 수도 있습니다.

권장 알림: 503 증가, 최근 저장 성공 중단, 스풀 적체 증가, corrupt/blocked 발생, 디스크 부족·inode 부족, 표본 시각 갱신 중단, detachedDbOperations 장기 지속, 배포 종료 지연. 외부 알림 연동은 수신 팀 작업입니다.

## 11. 파일 로그와 스풀

운영 진단 로그는 logs/logserver.log이며 10MB마다 분리하고 백업 5개를 유지합니다. 로그 수준은 선택한 JSON의 Logging과 log4net.config 필터를 함께 적용합니다. 서버 ID·시각·오류 단계로 추적합니다.

```text
spool/
  .lock       프로세스 간 중복 소유 방지용 파일 잠금
  pending/
    *.tmp     기록 중 또는 미완료 파일
    *.ready   복구 대상
    *.done    DB 반영 후 정리 대상
  corrupt/    체크섬·형식 손상 격리
  blocked/    DB 데이터 오류 격리
```

- 파일 하나당 직렬화 data 목표 상한은 16MiB, 읽기 상한은 128MiB입니다.
- 파일/체크섬을 임의로 수정하거나 확장자를 일괄 변경하지 마세요.
- .lock 파일의 존재 자체가 실행 중임을 뜻하지는 않습니다. 활성 프로세스의 잠금을 우회하려고 파일을 삭제하지 마세요.
- 시작 및 주기 검사에서 정상 tmp를 ready로 승격하고 done을 정리합니다.
- ready는 DB 저장 후 완료 표시·삭제합니다.
- corrupt/blocked는 자동 삭제·자동 재처리하지 않습니다. 202를 받았던 데이터도 이후 격리되면 수동 확인이 필요합니다.
- 스풀 경로는 인스턴스마다 분리합니다. 여러 프로세스가 하나의 폴더를 동시에 복구하면 안 됩니다.

## 12. 장애 대응과 배포 교체

### DB 장애

1. 로그, DB 연결·권한·용량, ops/status를 확인합니다.
2. spool 정책이면 새 로그가 파일에 보관되는지와 디스크 여유를 확인합니다.
3. DB 복구 후 주기 복구가 진행되고 pending이 줄어드는지 확인합니다.
4. eventId 대조로 반영을 확인합니다. 파일 개수 감소만으로 모든 데이터 정상 반영을 단정하지 않습니다.

### 디스크 부족·파일 쓰기 실패

1. 신규 요청이 503을 받을 수 있음을 확인하고 운영 알림을 보냅니다.
2. 볼륨·마운트·권한·inode·읽기 전용 상태를 확인합니다.
3. 스풀을 삭제해 공간을 확보하지 마세요. 저장소 확장 또는 통제된 보존/이관을 수행합니다.
4. 장애 해소 후 ready/저장 성공/복구 진행을 다시 확인합니다.

### corrupt / blocked

원본을 보존하고 오류 원인을 먼저 해결합니다. 재처리는 서버 정지·백업·체크섬/형식 확인 후 수행하며, 임의로 ready로 이름만 바꾸지 않습니다. 상세 설명은 [README의 복구 절차](../README.md)를 참고하세요.

### 서버 교체·축소·롤백

1. ALB 등록 해제 등으로 새 트래픽을 줄이고 진행 중 요청을 정리합니다.
2. 정상 종료 신호를 보내고 프로세스가 실제 종료됐는지 확인합니다.
3. 종료 때 새로 생긴 스풀까지 포함해 **전체 스풀 디렉터리를 보존**합니다.
4. 가능하면 같은 영속 볼륨을 후속 인스턴스 하나에 연결해 동일 경로에서 복구합니다. 원본 인스턴스는 동시에 실행하지 않습니다.
5. 새 인스턴스에서 DB·스풀 복구·격리 파일을 확인한 뒤 이전 볼륨 폐기 여부를 결정합니다.
6. 롤백은 이전 바이너리가 현재 DB/스풀 형식과 호환되는지 먼저 확인합니다.

ASG 축소나 EC2 삭제 시 볼륨도 함께 삭제되면 스풀은 사라집니다. 볼륨 보존 설정과 수동/자동 복구 책임자를 정하세요. 서버 ID가 바뀌어도 기존 파일 안의 ID와 순번은 유지됩니다.

## 13. 웹 테스트와 인수 검증

```powershell
cd C:\LogServerD
dotnet run --project tools\LogTestClient
```

브라우저에서 http://127.0.0.1:8083 에 접속합니다. 다른 설정으로 테스트하려면 `--TestClient:LogServerConfig=C:\LogServerD\appsettings.dev.json`을 추가하고 대상 URL·AllowedTargetHosts도 맞춥니다.

웹 도구는 JSON으로 개발 JWT를 만듭니다. 서버가 환경 변수 JWT 키를 사용한다면 JSON 개발 키와 일치하지 않을 수 있습니다. 운영 비밀키를 테스트 도구에 배포하는 대신 개발 전용 키/환경을 사용하세요.

부하 설정 해석:

- 전체 목표 요청/초는 사용자 수에 곱하지 않습니다.
- 명목 요청 수 = min(전체 요청/초 × 전송 시간, 최대 요청 수)
- 명목 로그 수 = 요청 수 × 요청당 이벤트 수
- 동시 요청 상한이면 전송 기회를 건너뛰며 나중에 몰아 보내지 않습니다.
- 종료 후 기본 10초(1~120초 설정)의 응답 유예를 두며 drain_timeout과 실제 통신 오류를 구분합니다.
- HTML 결과는 종료 전에 다운로드할 수도 있지만 중간 결과입니다. 다음 실행·프로세스 종료 전에 저장하세요.

예제 7종은 게임 상황의 로그 표본입니다. 실제 아이템 지급·로그인·메일 수령은 수행하지 않습니다. 로그 파일은 웹 도구 ContentRoot 아래 logs/testclient.log입니다. 자세한 설명은 [웹 테스트 도구 가이드](../tools/LogTestClient/README.md)를 참고하세요.

회귀 테스트:

```powershell
dotnet run --project tests\LogServerD.Tests -c Release
```

실제 MySQL 통합 테스트는 **전용 테스트 DB**에서만 실행합니다.

```powershell
dotnet run --project tests\LogServerD.Tests -c Release -- --mysql-config C:\LogServerD\appsettings.dev.json
```

통합 테스트는 테스트 행·난수 테이블을 생성하고 정리합니다. SELECT/INSERT/DELETE/CREATE/DROP/UPDATE 권한이 필요하고, 중간 실패 시 잔여 데이터가 남을 수 있습니다. 없는 기본 DB/테이블도 초기화 과정에서 생성될 수 있습니다.

## 14. 운영 승인 체크리스트

- [ ] 담당자·앱 ID·JWT 발급 계약·이벤트 스키마 확정
- [ ] 전달본의 이전 비밀값 제거, 새 환경 비밀값 배치
- [ ] DB 계정 권한·TLS·기존 테이블 호환성 확인
- [ ] 실제 H5 브라우저의 HTTPS/CORS/인증/재전송 확인
- [ ] ALB 경로·보안 그룹·헬스체크 확인
- [ ] 영속 볼륨 마운트 및 인스턴스 삭제 시 보존 설정 확인
- [ ] 정상 요청의 수락 eventId와 DB 반영 대조
- [ ] DB 장애 → 스풀 저장 → DB 복구 → 재반영 확인
- [ ] 정상 종료·재시작·배포 교체 후 스풀 복구 확인
- [ ] corrupt/blocked·디스크 부족·저장 지연 알림 확인
- [ ] 예상 부하 및 장시간 실행 검증, 실제 전송량 확인
- [ ] 백업·보관 기간·복구 및 롤백 담당자 확정

개발 시 기존 회귀 테스트 101개와 종료 경합·설정 적용 추가 검증을 통과했습니다. 이는 운영 Aurora 장애 전환, Linux/EBS 전원 장애, 실제 볼륨 유실, 장시간 최대 부하를 모두 검증했다는 뜻은 아닙니다. 로컬 부하 도구가 목표 속도를 달성하지 못한 결과를 서버 최대 성능으로 해석하지 마세요.

## 15. 문의 시 전달할 정보

실행 버전/소스 기준, 시각과 시간대, serverId, requestId/eventId, 테스트 runId, HTTP 상태·오류 코드·traceId, 비밀값을 제거한 로그, ops/status 표본, 재현 순서를 전달하세요. JWT 원문·서명키·DB 비밀번호·사용자 개인정보는 전달하지 않습니다.
