# 로그서버 안내

설치·개발·운영 절차 · 기준일: 2026-09-22

Ubuntu를 기본 예시로 설명하고 Windows 명령은 별도 참고로 제공합니다. 경로·주소·계정은 실제 환경에 맞게 바꾸세요.

## 1. 서버 개요

LogServerD는 게임 이벤트를 받아 저장하는 C# / ASP.NET Core .NET 10 서버입니다. DB 접근은 Dapper + MySqlConnector이며 개발은 MySQL, 운영 대상은 Aurora MySQL입니다. 로그인·결제·아이템 지급 자체를 수행하지 않습니다.

```text
클라이언트 → HTTPS / ALB → 로그 서버
  → 수신 가능 상태 확인 → 처리 슬롯 확보
  → JWT · 요청 속도 · 본문 검증 → Channel 저장 큐
  → 배치 워커 → MySQL
                 └ DB 실패 → 정책에 따라 스풀 보관 또는 오류 응답
```

- **202**: DB 저장 또는 영속 스풀 파일 보관 완료입니다. 즉시 DB에서 조회되지 않을 수 있습니다.
- **스풀(spool)**: DB에 반영하지 못한 게임 로그의 복구용 원본입니다. 서버 자체의 오류를 남기는 운영 로그와 다릅니다.
- 큐에 들어간 작업은 클라이언트 연결이 끊겨도 저장을 계속합니다. 응답 유실·DB 결과 불명확·재전송에 따른 중복은 허용합니다.
- 프로세스 강제 종료·메모리 고갈·영속 디스크 유실까지 무손실을 보장하지 않습니다. 저장 중 파일 IO가 영구 정지하면 수신을 제한할 수 있지만 안전한 강제 복구는 보장하지 않습니다.
- 클라이언트 로그는 조작될 수 있으므로 재화·결제의 확정 원장으로 사용하지 않습니다.
- 로그인 전 로그는 JWT 없이 `POST /v1/logs/anonymous`로 받습니다. 별도 테이블(game_event_log_anon)·슬롯·큐·워커·스풀을 쓰며 로그인 로그와 섞지 않습니다([4.5절](#guide-section-4)).

처리 제한은 [설정](#guide-section-3), 요청 규격은 [클라이언트 연동](#guide-section-4), 스풀 복구는 [배포·운영](#guide-section-6)에서 설명합니다.

## 2. 설치·실행

직접 실행은 2.1~2.3, Docker 실행은 **2.4 Docker로 서버 실행**을 따릅니다. 로그 서버만 Docker로 실행할 때는 호스트의 .NET SDK/런타임이 필요하지 않습니다. 5.1절의 웹 테스트 도구를 소스로 실행할 컴퓨터에는 .NET 10 SDK가 필요합니다.

최초 확인 순서: 실행 방식 선택 → 설정 JSON 작성 → 서버 시작 → healthz/readyz 확인 → 5.1절에서 같은 설정으로 테스트 토큰 발급 → 로그 한 건 전송 → 5.3절에서 requestId로 DB 조회. Metabase는 단건 저장 확인 이후 선택적으로 설치합니다.

### 2.1 준비

| 용도 | 필요한 구성 |
|---|---|
| 소스 개발·빌드 | .NET 10 SDK, 프로젝트 소스 |
| 배포 파일 실행 | ASP.NET Core Runtime 10, publish 전체 파일 |
| 로그 저장 | 연결 가능한 MySQL 또는 Aurora MySQL, 전용 DB 계정 |
| 파일 저장 | 스풀과 운영 로그 폴더의 쓰기 권한 |

Ubuntu 24.04의 SDK 설치 예시입니다. 다른 버전이거나 기존 패키지 저장소를 사용 중이면 [Microsoft Ubuntu 설치 안내](https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu-install)를 먼저 확인하세요.

```bash
sudo apt-get update
sudo apt-get install -y dotnet-sdk-10.0
dotnet --list-sdks
dotnet --list-runtimes
```

실행 전용 머신은 SDK 대신 aspnetcore-runtime-10.0을 설치합니다. SDK에는 해당 런타임이 포함됩니다. DB 서버는 별도로 준비해야 하며 로그 서버 실행이 MySQL 자체를 설치하지는 않습니다.

DB/테이블이 없으면 로그 서버가 생성합니다. 초기 생성에는 CREATE 권한, 기존 테이블 사용에는 SELECT/INSERT 및 연결·메타데이터 조회 권한이 필요합니다. 운영 root 계정 사용은 피하세요. 기존 테이블은 자동 마이그레이션하지 않습니다.

### 2.2 Ubuntu에서 실행

소스가 /home/ubuntu/LogServerD에 있다고 가정합니다. 실제 압축 해제 경로에 맞게 변경하고 LogServerD.sln이 있는 폴더에서 실행합니다.

1. [설정](#guide-section-3)의 JSON 예시로 프로젝트 루트에 appsettings.json을 만듭니다.
2. DB 접속 정보와 JWT 키를 입력합니다. 개발 키는 무작위 32바이트 이상으로 준비하고 실제 게임의 발급 서버와 일치시킵니다. 테스트는 운영 DB/키와 분리합니다.
3. 다음 명령으로 빌드하고 실행합니다.

```bash
cd /home/ubuntu/LogServerD
dotnet build LogServerD.sln -c Release
dotnet run --project src/LogServerD -- --config /home/ubuntu/LogServerD/appsettings.json
```

서버 시작에는 DB 연결과 스풀 준비가 필요합니다. spool 정책도 DB 없이 새 프로세스를 기동하는 기능은 아닙니다. 시작 오류가 나오면 다음 단계로 넘어가지 말고 [장애 대응](#guide-section-6)에서 원인을 확인하세요.

실행 터미널은 유지하고 다른 터미널에서 확인합니다.

```bash
curl --fail http://127.0.0.1:8093/healthz
curl --fail http://127.0.0.1:8093/readyz
```

둘 다 정상 응답한 뒤 [테스트·조회](#guide-section-5)에서 실제 로그 저장을 확인합니다. 주소의 127.0.0.1은 명령을 실행하는 컴퓨터 자신이며 포트는 선택한 설정과 일치해야 합니다.

종료는 Ctrl+C로 요청하고 명령 프롬프트가 돌아올 때까지 기다립니다. 저장 정리 중에는 창을 강제로 닫지 않습니다. 상시 서비스 실행은 [배포·운영](#guide-section-6)의 systemd를 사용합니다.

### 2.3 Windows 참고

소스가 C:\LogServerD에 있을 때 PowerShell에서 실행합니다. 설치 구성·설정·확인 기준은 Ubuntu와 같습니다.

```powershell
cd C:\LogServerD
dotnet build LogServerD.sln -c Release
dotnet run --project src\LogServerD -- --config C:\LogServerD\appsettings.json
```

DLL 배포 파일만 있다면 dotnet run 대신 다음을 사용합니다.

```powershell
dotnet .\publish\LogServerD.dll --config C:\LogServerD\appsettings.json
```

같은 포트로 소스 실행과 DLL 실행을 동시에 하지 않습니다.

### 2.4 Docker로 서버 실행 (로컬 개발·테스트)

이 예제는 **WSL(Ubuntu)에 Docker Engine과 Compose가 설치되어 있고, Docker 데몬이 실행 중이며 현재 사용자에게 Docker 명령 실행 권한이 있는 상태**를 가정합니다. 설치 과정은 다루지 않습니다. Windows의 **C:\LogServerD**는 WSL에서 **/mnt/c/LogServerD**입니다. 서비스 배포 예제가 아니며 실제 서비스 구성은 프로젝트에서 결정합니다. 호스트 .NET 런타임은 필요하지 않습니다.

이 Compose는 로그 서버를 실행하며, MySQL은 별도로 준비합니다.
예제를 실행하면 설정에 지정된 DB에 실제 로그가 쌓이므로 테스트 DB인지 확인하세요.

#### 최초 준비

WSL Ubuntu 터미널에서 실행합니다. 기존에 8093 포트로 실행 중인 로그 서버가 있다면 Ctrl+C 등으로 정상 종료한 후 진행합니다.

전달받은 프로젝트 루트에 Dockerfile, .dockerignore, compose.local.yaml, log4net.config, src/LogServerD 폴더가 필요합니다. 웹 테스트에는 tools/LogTestClient 폴더도 필요합니다. 설정 JSON은 배포 대상 환경의 값으로 직접 작성하며 다른 환경의 비밀번호·JWT 비밀키를 그대로 사용하지 않습니다.

데이터 폴더가 없다면 WSL의 Linux 홈 폴더 아래에 다음처럼 준비할 수 있습니다. 이 명령은 새 경로 준비용이며, 미처리 스풀이 있는 서버의 저장 위치를 임의로 바꾸면 안 됩니다. root가 아닌 일반 사용자 터미널에서 실행하세요.

```bash
export SPOOL_DIR="$HOME/logserver-data/spool"
export LOG_DIR="$HOME/logserver-data/logs"
mkdir -p "$SPOOL_DIR" "$LOG_DIR"
chmod 700 "$SPOOL_DIR" "$LOG_DIR"
export USER_ID=$(id -u)
export GROUP_ID=$(id -g)
```

이미 폴더가 준비되어 있다면 위 명령 대신 해당 폴더의 절대 경로와 소유자 UID/GID를 사용합니다. 아래 확인부터 시작하며, 새 터미널에서도 같은 값을 사용하려면 Compose 폴더의 .env에 실제 숫자와 절대 경로를 기록하세요. .env에는 셸 명령이나 $HOME 대신 확정된 값을 넣습니다.

```bash
cd /mnt/c/LogServerD
docker version
docker compose version
# SPOOL_DIR/LOG_DIR와 필요한 UID/GID를 준비한 같은 터미널에서 확인합니다.
test -d "$SPOOL_DIR" && test -d "$LOG_DIR"
stat -c '%u:%g %a %n' "$SPOOL_DIR" "$LOG_DIR"
```

폴더가 없다는 오류가 나오거나 UID/GID가 실행 사용자와 다르면 다음 단계로 진행하지 말고 경로·소유권부터 확인하세요.

Compose는 **appsettings.docker.json을 /config/appsettings.json에 읽기 전용으로 연결**합니다. 아래 항목은 appsettings.docker.json에서 설정합니다.

파일이 없으면 프로젝트 루트에 다음 최소 JSON을 저장하고 DB 접속 정보와 JWT 3개 값을 실제 테스트 환경 값으로 바꾸세요. 기본 제한값은 코드 기본값을 사용합니다. host.docker.internal은 같은 Docker 호스트에 게시한 MySQL에 연결하는 예시입니다. 원격 DB는 실제 주소, 같은 Docker 네트워크의 DB는 서비스 이름을 사용합니다. 게시 포트가 3306:3306이면 이 예시의 port는 3307입니다.

```json
{
  "mysql": {
    "host": "host.docker.internal",
    "port": 3306,
    "user": "log_writer",
    "password": "REPLACE_WITH_DB_PASSWORD",
    "database": "game_logs",
    "tls": false
  },
  "spool_dir": "./spool",
  "jwt_secret": "REPLACE_WITH_RANDOM_SECRET_AT_LEAST_32_BYTES",
  "jwt_issuer": "game-api",
  "jwt_audience": "game-log",
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://*:8093", "Protocols": "Http1" }
    }
  }
}
```

REPLACE_WITH_*는 사용할 비밀번호나 키가 아닙니다. jwt_secret은 API 서버와 일치하는 무작위 비밀키로 바꿉니다. DB 계정은 미리 준비해야 하며 서버가 DB 계정을 생성하지는 않습니다. 이 예시는 로컬 HTTP 테스트용입니다.

| 항목 | 연결한 JSON에서 확인할 값 |
|---|---|
| DB 계정·비밀번호·DB 이름 | 연결한 JSON의 mysql 항목에 대상 DB 정보 설정 |
| DB 주소 | 컨테이너에서 접근 가능한 MySQL IP 또는 DNS 이름 |
| JWT 3개 설정 | API 서버와 동일한 jwt_secret·jwt_issuer·jwt_audience |
| 서버 주소 | Kestrel.Endpoints.Http.Url을 http://*:8081로 설정 |
| spool_dir | ./spool (아래 Compose 마운트 기준) |
| 스풀·운영 로그 | SPOOL_DIR·LOG_DIR의 호스트 폴더에 보관 |

호스트의 환경 변수는 컨테이너에 자동 전달되지 않으므로 JSON에 개발용 DB/JWT 설정이 필요합니다. DB 접속 실패 시 MySQL 실행 상태·바인딩·계정 접속 허용·방화벽을 확인하고, DB를 인터넷 전체에 공개하지 마세요.

**로컬 Docker 테스트는 HTTP만 사용합니다.** appsettings.docker.json의 Kestrel 섹션을 다음과 같이 설정합니다. mysql·JWT·spool_dir는 같은 JSON의 별도 항목입니다.

```json
"Kestrel": {
  "Endpoints": {
    "Http": {
      "Url": "http://*:8093",
      "Protocols": "Http1"
    }
  }
}
```

위 코드는 JSON 객체 안에 넣는 섹션입니다. 앞뒤 항목 사이의 쉼표도 확인하세요. HTTP 전용 설정에는 Https 엔드포인트를 넣지 않습니다.

시작 로그에 `Unable to configure HTTPS endpoint`와 `No server certificate was specified`가 나오면, HTTPS 엔드포인트는 설정되어 있으나 컨테이너가 사용할 인증서가 없다는 뜻입니다. Windows의 개발 인증서는 컨테이너에 자동 전달되지 않으며, 호스트에서 dotnet dev-certs https를 실행하는 것만으로 해결되지 않습니다.

최초 실행은 아래 '빌드·실행·확인'에서 진행합니다. 실행한 뒤 설정을 바꾼 경우에는 '종료와 다시 빌드' 절차를 따릅니다. 설정 변경만으로는 이미지 재빌드가 필요하지 않지만 서버 재생성이 필요합니다.

컨테이너가 직접 HTTPS를 제공해야 한다면 인증서 파일 마운트·컨테이너 내부 인증서 경로·포트 게시를 별도로 구성합니다(3절 참고). Compose 예제는 8081만 게시합니다. 서비스에서 ALB가 HTTPS를 종료하고 내부 연결은 HTTP로 구성한다면 서버에는 이 HTTP 설정을 사용할 수 있습니다. ALB 접근용 포트와 보안 그룹은 별도로 설정합니다.

컨테이너의 127.0.0.1/localhost는 컨테이너 자신이므로 호스트 MySQL 주소로 사용할 수 없습니다. Windows에서 MySQL을 실행한다면 컨테이너에서 접근 가능한 Windows 호스트 주소를 입력합니다. 원격 DB라면 해당 DB 주소를 사용합니다.

호스트 폴더가 준비되어 있다는 전제입니다. Compose의 user는 `${USER_ID:-1000}:${GROUP_ID:-1000}`이며, 변수를 생략하거나 빈 값으로 두면 각각 1000을 사용합니다. 폴더를 생성하거나 소유권을 자동 변경하지 않습니다. 호스트 데이터 폴더 소유자가 1000:1000이면 USER_ID/GROUP_ID를 따로 지정할 필요가 없습니다. 셸 환경 변수나 .env에 값이 있으면 그 값으로 실행하므로 확인하세요.

소유자가 다르면 Compose 폴더의 .env 또는 환경 변수로 실제 숫자 UID/GID를 지정합니다. root(0)는 사용하지 않습니다. 예를 들어 로그인 사용자가 데이터 폴더 소유자라면 다음을 실행합니다.

```bash
export USER_ID=$(id -u)
export GROUP_ID=$(id -g)
```

SPOOL_DIR/LOG_DIR 절대 경로도 .env에 기록할 수 있습니다. 모든 실행·종료·업데이트 명령에 동일한 사용자와 데이터 경로 설정을 사용하세요.

스풀 루트와 pending/corrupt/blocked 하위 폴더는 실행 UID가 소유해야 합니다. 서버가 0700으로 권한을 제한하므로 그룹 쓰기 권한만으로는 충분하지 않습니다. 저장 파일에도 해당 사용자의 읽기·쓰기 권한이 필요합니다. 로그 폴더는 쓰기 가능해야 하며 설정 JSON은 읽기 가능해야 합니다. 권한이 맞지 않으면 호스트에서 준비한 후 실행합니다. create_host_path=false이므로 데이터 폴더가 없으면 자동 생성하지 않고 오류를 냅니다.

WSL에서는 데이터 폴더를 /mnt/c 같은 Windows 공유 경로가 아닌 Linux 파일시스템에 준비하세요. 프로젝트와 설정 JSON은 /mnt/c/LogServerD에 두어도 됩니다. 서버의 chmod·fsync 검사는 유지합니다. rootless Docker나 사용자 네임스페이스 환경은 ID 매핑을 별도로 확인해야 합니다.

미처리 스풀이 있는 볼륨은 복구를 완료하기 전 삭제하지 않습니다. 저장소 교체 시에는 서버를 정상 종료하고 전체 스풀을 보존한 뒤 후속 서버 하나에서 복구합니다.

권한 오류는 `docker compose -f compose.local.yaml logs logserver`와 호스트의 stat 결과를 대조합니다. 실행 중인 서버의 데이터 폴더 권한을 변경하지 말고 먼저 정상 종료하세요.

#### 빌드·실행·확인

```bash
cd /mnt/c/LogServerD
docker compose -f compose.local.yaml config --quiet
docker compose -f compose.local.yaml up -d --build
docker compose -f compose.local.yaml ps
docker compose -f compose.local.yaml logs --tail 100 logserver
curl -fsS http://localhost:8093/healthz
curl -fsS http://localhost:8093/readyz
```

compose.local.yaml은 파일 위치 기준 상대 경로를 사용합니다. 파일명 자동 검색에 의존하지 않고 항상 -f compose.local.yaml을 붙입니다. WSL에서 localhost 접근이 실패하면 docker compose ps와 logs로 컨테이너 실행 상태·포트 게시·시작 오류를 확인하세요. WSL에서는 정상인데 Windows 테스트 클라이언트에서 접속하지 못하면 WSL 네트워크·localhost 전달·방화벽 설정을 확인하세요.

웹 테스트 클라이언트는 PC에서 실행하고, 대상은 **http://127.0.0.1:8093/v1/logs**로 사용합니다. 테스트 화면 자체의 주소는 http://127.0.0.1:8083 입니다. healthz 응답만으로 DB 저장이 확인되는 것은 아니므로 5절의 단건 전송도 확인하세요.

#### 파일 위치

| 호스트 경로 | 컨테이너 경로·용도 |
|---|---|
| C:\LogServerD\appsettings.docker.json | /config/appsettings.json에 읽기 전용 연결 |
| SPOOL_DIR (생략 시 Compose 폴더의 ./spool) | /config/spool: 미처리 로그 및 복구 파일 |
| LOG_DIR (생략 시 Compose 폴더의 ./logs) | /data/logs: 서버 운영 로그 |

spool_dir=./spool은 설정 파일 위치 기준 /config/spool입니다. 운영 로그는 작업 디렉터리 기준 /data/logs에 기록됩니다. 각각 지정한 호스트 폴더에 보존합니다. spool_dir를 바꾸면 Compose의 스풀 target도 맞춰야 합니다. 호스트 경로는 서버 인스턴스별로 분리하고 Docker 외의 서버 프로세스와 같은 스풀을 동시에 사용하지 않습니다.

컨테이너를 삭제·재생성해도 호스트 데이터 폴더는 남습니다. 폴더 연결은 백업이 아니며 호스트 폴더나 저장 디스크를 삭제하면 데이터가 유실됩니다. EC2에서는 데이터 폴더가 저장되는 EBS의 종료 시 삭제 설정, 디스크 여유 공간, 백업과 서버 교체 시 복원 절차를 관리하세요. 데이터는 다른 EC2로 자동 이전되지 않습니다.

단일 EC2 서비스에도 이 저장 방식을 사용할 수 있지만 현재 compose.local.yaml은 로컬용입니다. 서비스 적용 시 restart 정책, ALB에서 접근 가능한 포트 바인딩·보안 그룹·HTTPS, EBS 보존을 따로 설정하고 검증하세요. 현재 예제의 localhost 포트 바인딩과 restart: "no"는 그대로 운영용으로 간주하지 않습니다.

장애 복구 검증 절차와 확인 기준은 아래 검증 현황을 참고하세요. 202 수신만으로 DB 저장 완료라고 판단하지 않습니다.

#### 종료와 다시 빌드

```bash
docker compose -f compose.local.yaml stop logserver
```

일반 종료는 최대 5분 후 강제 종료될 수 있습니다. 저장 정리가 끝날 때까지 기다려야 한다면 다음을 사용하고 별도 터미널에서 로그를 확인하세요. [Docker 종료 대기](https://docs.docker.com/reference/cli/docker/container/stop/)

```bash
local_log_container=$(docker compose -f compose.local.yaml ps -q logserver)
if [ -n "$local_log_container" ]; then
    docker stop --timeout -1 "$local_log_container"
fi
```

업데이트할 때는 이전 소스/이미지 버전과 설정 백업을 확보하고, 위 방법으로 서버를 정상 종료한 후 다음 명령을 실행합니다. 설정 파일의 비밀값은 소스 저장소에 올리지 마세요.

```bash
docker compose -f compose.local.yaml up -d --build --force-recreate
docker compose -f compose.local.yaml ps -a
docker compose -f compose.local.yaml logs --tail 100 logserver
curl -fsS http://localhost:8093/healthz
curl -fsS http://localhost:8093/readyz
```

logserver가 실행 상태인지 확인하고 단건 요청의 event_id를 DB에서 조회해 저장도 확인하세요. 동일한 호스트 데이터 경로와 UID/GID를 사용합니다. 데이터 폴더를 삭제하고 새로 만드는 방식으로 업데이트하지 않습니다. appsettings.docker.json만 바꿨다면 --build는 생략할 수 있습니다. 예제의 restart: "no"는 자동 재시작하지 않는 로컬 설정입니다.

#### 검증 현황과 인수 확인

2026-09-21 기준, 개발자가 자신의 WSL에서 Docker 실행 후 정상 동작을 확인했습니다. 아래에서 확인되지 않은 항목은 완료로 간주하지 않습니다.

| 항목 | 확인 상태 |
|---|---|
| WSL Docker 실행·기본 동작 | 개발자 환경에서 기본 UID/GID 1000:1000으로 정상 동작 확인. 배포 환경의 폴더 권한은 별도 확인 |
| DB 장애 중 스풀 저장·DB 복구 후 재저장 | 별도 확인 필요 |
| 컨테이너 재생성 후 기존 스풀 복구 | 별도 확인 필요 |
| EC2/EBS 운영·백업 복원·장시간 부하 | 별도 확인 필요 |

**장애 테스트는 격리된 테스트 DB와 테스트 서버에서만 수행합니다.** 공유/운영 DB를 중지하지 마세요. db_failure_policy=spool인지 확인한 뒤 다음 순서로 검증합니다.

1. DB가 정상인 상태에서 서버를 시작하고 단건 로그의 event_id와 DB 행을 대조합니다.
2. 테스트 DB를 일시 중지하거나 테스트 서버의 DB 연결만 차단합니다. 서버는 계속 실행한 상태에서 고유한 event_id로 로그를 전송합니다.
3. 202 응답, 스풀 pending의 .ready 파일, 저장 실패 후 스풀 보관 로그를 확인합니다. 시험에 사용한 event_id를 기록합니다.
4. 로그 서버를 정상 종료하고 실제 종료를 확인합니다. 같은 호스트 데이터 폴더를 유지합니다.
5. **DB를 먼저 복구한 뒤** 위 업데이트 명령으로 로그 서버 컨테이너를 재생성합니다. 현재 서버는 시작할 때 DB 초기 검사를 수행하므로 DB가 중지된 상태의 새 프로세스 기동은 지원하지 않습니다.
6. 복구 주기에 따라 pending이 처리되는지 확인하고, 기록한 모든 event_id의 DB 반영을 대조합니다. corrupt/blocked에 남은 데이터도 확인합니다. 재처리 중복은 허용되는 설계이므로 행 개수만으로 성공을 판단하지 않습니다.
7. 시험 일시·설정/이미지 버전·전송 및 반영 결과·남은 격리 파일을 기록합니다. 실제 결과를 확인한 항목만 위 표에서 완료로 바꿉니다.

스풀 파일 내용에는 사용자 로그가 포함될 수 있으므로 원문을 공유하지 않고 목록과 건수부터 확인합니다.

```bash
docker compose -f compose.local.yaml exec logserver ls -la /config/spool/pending /config/spool/corrupt /config/spool/blocked
docker compose -f compose.local.yaml exec logserver df -h /config/spool /data/logs
docker compose -f compose.local.yaml exec logserver id
stat -c '%u:%g %a %n' "$SPOOL_DIR" "$LOG_DIR"
```

파일 목록·디스크 여유・폴더 권한 확인만으로 실제 DB 복구나 EBS 백업 복원을 검증한 것은 아닙니다.

## 3. 설정

### 3.1 선택 규칙

- 기본: 현재 작업 디렉터리의 appsettings.json
- 개발: `--config /절대경로/appsettings.dev.json`
- 두 파일은 독립 설정입니다. 누락 항목은 코드 기본값을 사용하며 다른 파일 값으로 보충하지 않습니다.
- ASPNETCORE_ENVIRONMENT만 변경해도 appsettings.dev.json이 선택되는 것은 아닙니다.
- 변경 후 서버를 재시작합니다.
- 서버 설정 키는 snake_case, Kestrel·Logging은 아래 예시 구조를 따릅니다.

### 3.2 설정 작성 예시

아래 예시는 [설치·실행](#guide-section-2)의 로컬 HTTP 확인용이며 JSON 안에 주석을 넣지 않습니다. 실제 운영에서는 DB TLS와 외부 HTTPS를 설정하세요. 빈 JWT 키는 환경 변수로 공급하지 않으면 시작이 거절됩니다.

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
  "anon_max_events": 20,
  "anon_max_payload_bytes": 4096,
  "anon_max_body_bytes": 65536,
  "anon_inflight": 200,
  "anon_waiters": 200,
  "anon_tenant_refresh_seconds": 30,
  "anon_tenant_rate_per_second": 2000,
  "anon_tenant_burst": 5000,
  "anon_ip_rate_per_second": 50,
  "anon_ip_burst": 200,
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

### 3.3 비밀값과 경로

아래 기본값은 JSON에서 항목을 생략했을 때 적용되는 코드 값입니다. 예시의 `log_writer`, `game-api`, `game-log`는 직접 지정하는 값이며 코드 기본값이 아닙니다. JWT 3개 값과 Kestrel 엔드포인트는 반드시 준비하고, 나머지 처리 제한은 우선 기본값으로 시작하세요.

| 설정 | 코드 기본값 | 의미·주의사항 |
|---|---|---|
| mysql.host | 127.0.0.1 | MySQL 주소 또는 Aurora writer 엔드포인트. Docker의 127.0.0.1은 로그 서버 컨테이너 자신입니다. |
| mysql.port | 3306 | DB 접속 포트. 호스트를 경유하면 MySQL 컨테이너의 호스트 게시 포트를 사용합니다. |
| mysql.user | root | DB 접속 계정. 운영은 전용 계정을 사용하며 기존 테이블은 SELECT/INSERT, 최초 DB·테이블 생성은 CREATE 권한이 필요합니다. |
| mysql.password | 빈 문자열 | DB 비밀번호. 실제 비밀번호를 소스에 포함하지 않습니다. |
| mysql.database | game_logs | 저장할 데이터베이스 이름. 테이블 이름은 game_event_log이며 이 옵션으로 바꾸지 않습니다. |
| mysql.tls | false | false는 DB 연결 TLS 미사용, true는 VerifyFull로 인증서와 호스트명을 모두 검증합니다. Aurora 사용 시 CA 신뢰 설정이 필요합니다. HTTP/HTTPS 설정과는 별개입니다. |
| spool_dir | ./spool | DB 장애 시 로그를 보관하는 폴더. 선택한 JSON 폴더 기준이며 쓰기 권한·영속 저장 공간이 필요합니다. 여러 프로세스가 공유하지 않습니다. |
| game_db.connection_string | 빈 문자열 | 게임 API DB(app_tenants, users)의 .NET MySqlConnector 연결 문자열. SELECT 권한만 있는 계정을 씁니다. 신형 JWT의 app_key·external_user_id를 저장용 내부 번호로 바꿀 때, 그리고 익명 로그 허용 게임 목록(app_tenants 전체)을 주기마다 읽을 때 조회합니다. 비어 있으면 시작 시 경고를 남기고 신형 토큰은 401, 구형 숫자 토큰만 동작하며 익명 로그는 모두 403입니다. |
| jwt_secret | 빈 문자열 | 필수. API 서버와 같은 HS256 서명 키 원문. 32바이트 이상의 무작위 키를 권장합니다. |
| jwt_issuer | 빈 문자열 | 필수. API 서버 JWT의 iss와 같아야 합니다. |
| jwt_audience | 빈 문자열 | 필수. API 서버 JWT의 aud 문자열 또는 aud 배열에 포함되어야 합니다. |
| ops_token | 빈 문자열 | GET /ops/status에 보낼 X-Ops-Token 값. 비어 있으면 해당 API는 404로 비활성화됩니다. JWT 키와 별도로 관리합니다. |

환경 변수와 경로의 적용 기준은 다음과 같습니다.

| 항목 | 적용 방식 |
|---|---|
| LOGSERVER_MYSQL_CONNECTION_STRING | .NET MySqlConnector 연결 문자열, JSON mysql보다 우선 |
| LOGSERVER_GAME_DB_CONNECTION_STRING | 게임 DB 읽기 전용 연결 문자열, game_db.connection_string보다 우선 |
| LOGSERVER_JWT_SECRET | HS256 키의 원문 UTF-8, jwt_secret보다 우선 |
| LOGSERVER_OPS_TOKEN | 운영 상태 API 키, ops_token보다 우선 |
| Kestrel__… | Kestrel 환경 변수 덮어쓰기 |
| Logging__LogLevel__Default 등 | 선택한 파일의 Logging보다 우선, 해당 Logging 실행 인자가 있으면 인자 우선 |
| spool_dir 상대 경로 | 선택한 JSON 파일의 폴더 기준 |
| 인증서 상대 경로 | 선택한 JSON 파일의 폴더 기준 |
| logs/logserver.log | 프로세스 작업 디렉터리 기준 |

나머지 서버 설정이 모두 일반 환경 변수로 덮어써지는 것은 아닙니다. 연결 문자열 예시 형식은 `Server=DB_HOST;Port=3306;User ID=log_writer;Password=SECRET;Database=game_logs;SslMode=VerifyFull`입니다. 실제 비밀값을 명령 이력·티켓·소스에 남기지 마세요. Aurora CA 신뢰 설정은 배포 환경에 맞게 준비합니다.

연결 문자열을 사용해도 코드가 연결 풀 최대 2 × (db_writers + 1) + 2(기본 12), 연결 제한 5초 등의 값을 다시 적용합니다. 상세 주석은 [Config.cs](../src/LogServerD/Config.cs), 연결 설정은 [MySqlLogStore.cs](../src/LogServerD/MySqlLogStore.cs)를 확인하세요.

### 3.4 제한값 해석

| 설정 | 코드 기본값 | 허용 범위 | 의미·주의사항 |
|---|---:|---|---|
| inflight | 500 | 양의 정수 | 인증부터 저장 시도 완료까지 점유하는 동시 요청 슬롯. 스레드 수가 아니며 큐 입력 후 연결이 끊겨도 저장 시도 완료까지 점유합니다. |
| waiters | 500 | 0 이상 정수 | 슬롯 확보 전 대기 요청 상한. 0이면 대기하지 않습니다. 슬롯과 대기 인원이 모두 차면 즉시 503 + Retry-After: 1입니다. |
| acquire_ms | 1000 | 양의 정수, ms | 슬롯 확보와 Channel 입력 각각의 대기 제한. 초과 시 503입니다. |
| db_writers | 4 | 1~32 | 큐를 함께 읽어 DB에 병렬 저장하는 워커 수(로그인·익명 경로 각각). 경로마다 DB 연결을 최대 db_writers + 1(복구)개 씁니다. 1이면 이전 단일 워커와 같습니다. 큐 용량은 inflight와 같으며 별도 설정(이전 queue_size)은 없습니다. |
| batch_events | 300 | 1~3000 | 트랜잭션 목표 이벤트 수. 요청 묶음을 분할하지 않으므로 목표를 초과할 수 있고, 개별 INSERT는 최대 100행입니다. |
| flush_ms | 100 | 양의 정수, ms | 첫 요청을 배치에 넣은 뒤 추가 요청을 모으는 최대 시간. DB·파일 저장 시간은 별도입니다. |
| db_timeout_ms | 5000 | 양의 정수, ms | 신규 배치 또는 복구 파일 한 개의 DB 작업 대기 제한. 시간 초과가 실제 DB 작업의 즉시 종료를 보장하지 않습니다. |
| response_timeout_ms | 15000 | 양의 정수, ms | 큐 입력 이후 HTTP 응답 대기 제한. 초과해 503을 반환해도 이미 받은 저장 작업은 계속됩니다. |
| max_body_bytes | 262144 | 1~4194304, 바이트 | 요청 본문 크기 상한. 기본 256KiB, 최대 4MiB. gzip 전송 크기와 압축 해제 크기 각각에 적용하며 초과 시 413입니다. |
| max_events | 100 | 1~100 | HTTP 요청 한 개의 최대 이벤트 수. 빈 배열은 허용하지 않습니다. 이벤트별 payload는 이 설정과 별개로 16KiB 이하 JSON 객체입니다. |
| rate_per_second | 5 | 0보다 큰 유한한 숫자 | 앱·사용자별로 초당 보충할 요청 토큰 수. HTTP 요청 기준이며 이벤트 수가 아닙니다. |
| rate_burst | 10 | 양의 정수 | 앱·사용자별로 모아 둘 수 있는 요청 토큰 수. 토큰 부족 시 429와 Retry-After를 반환합니다. |
| recovery_seconds | 30 | 1~3600, 초 | 시작 직후 복구 시도 후 반복 검사 주기. |
| recovery_max_files | 100 | 1~10000 | 한 복구 회차에서 처리할 최대 파일 수. 신규 저장을 독점하지 않도록 제한합니다. |
| spool_min_free_bytes | 268435456 | 0 이상 정수, 바이트 | 파일 기록 전에 확인할 최소 디스크 여유. 기본 256MiB이며 0으로 낮춰도 디스크가 가득 차면 저장할 수 없습니다. |

JSON에는 단위나 쉼표 없이 숫자만 입력합니다. 예를 들어 1초는 `acquire_ms: 1000`, 30초는 `recovery_seconds: 30`입니다. 위 범위는 코드 검증 범위이며, 운영에서 감당 가능한 크기를 뜻하지는 않습니다.

세마포어, 큐, 배치 크기를 모두 크게 올리는 것이 성능 향상을 뜻하지는 않습니다. 메모리와 응답 지연이 늘 수 있습니다. 사용자별 제한은 **인스턴스 로컬**이고 여러 서버의 전역 제한이나 DDoS 방어가 아닙니다.

비로그인 익명 경로([4.5절](#guide-section-4)) 전용 설정입니다. 로그인 경로의 inflight·waiters·max_events·rate_*와 따로 적용합니다. 배치·DB 시간 제한·실패 정책·복구 주기는 위 로그인 경로 값을 같이 씁니다.

| 설정 | 코드 기본값 | 허용 범위 | 의미·주의사항 |
|---|---:|---|---|
| anon_max_events | 20 | 1~100 | 익명 요청 한 개의 최대 이벤트 수 |
| anon_max_payload_bytes | 4096 | 1~16384, 바이트 | 익명 이벤트별 payload 상한(JSON 원문 UTF-8 바이트) |
| anon_max_body_bytes | 65536 | 1~4194304, 바이트 | 익명 본문 상한. gzip 전송 크기와 해제 크기 각각에 적용. max_body_bytes(Kestrel 전체 상한)보다 크면 그 값이 먼저 걸립니다. |
| anon_inflight | 200 | 1~10000 | 익명 전용 처리 슬롯. 익명 큐 길이도 이 값입니다. 로그인 경로 슬롯과 공유하지 않습니다. |
| anon_waiters | 200 | 0~10000 | 익명 슬롯 대기 상한. 다 차면 503 server_busy |
| anon_tenant_refresh_seconds | 30 | 1~3600, 초 | 게임 DB app_tenants 목록을 메모리로 다시 읽는 주기. 허용 플래그 변경은 최대 이 시간 뒤 반영됩니다. |
| anon_tenant_rate_per_second / anon_tenant_burst | 2000 / 5000 | 0보다 큰 수 / 양의 정수 | 게임별 토큰 버킷. 초과 시 429 |
| anon_ip_rate_per_second / anon_ip_burst | 50 / 200 | 0보다 큰 수 / 양의 정수 | 접속 IP별 토큰 버킷. 초과 시 429. 프록시 뒤 주의는 4.5절 참고 |

### 3.5 DB 장애 정책과 지연 감지

| 설정 | 코드 기본값 | 허용 범위 | 동작 |
|---|---|---|---|
| db_failure_policy | spool | spool 또는 reject | spool은 DB 실패 시 파일 기록 성공 후 202, reject는 신규 파일 없이 503을 반환합니다. 기존 스풀 복구는 두 정책 모두 수행합니다. |
| db_retry_seconds | 10 | 1~3600, 초 | DB 장애 후 실제 DB 호출을 잠시 억제하고 다음 저장·복구 시도로 재확인합니다. 신규 저장과 복구가 공유합니다. |
| storage_stall_ms | 15000 | 양의 정수, ms | 저장 지연 감지 기준. 작업을 강제 취소하지 않으며 readiness 실패와 수신 제한에 사용합니다. |
| monitor_seconds | 5 | 1~3600, 초 | 작업 지연과 종료되지 않은 DB 작업 경고 검사 주기입니다. |

슬롯 여유가 없으면 waiters 범위 내에서 acquire_ms 동안 기다립니다. 대기 인원까지 가득 차면 즉시 server_busy를 반환합니다. Channel이 가득 찬 경우에는 별도로 acquire_ms 동안 입력을 기다립니다. 두 대기는 전체 요청에 공유하는 하나의 타이머가 아닙니다.

DB 시간 초과 작업은 실제 실행이 뒤늦게 완료될 수 있습니다. 종료되지 않은 작업까지 포함해 실제 DB 작업을 최대 2개로 제한하며, 둘 다 영구 정지하면 원인 조치가 필요합니다. HTTP 응답 대기 시간 초과가 이미 수락한 저장을 취소하지는 않습니다.

### 3.6 HTTP·HTTPS 설정

Kestrel은 HTTP 요청을 받는 서버 설정입니다. 엔드포인트를 최소 하나 지정해야 하며, `Http`와 `Https`는 엔드포인트 이름입니다. 아래는 이 가이드에서 사용하는 항목입니다.

| 설정 경로 | 입력 예 | 의미·주의사항 |
|---|---|---|
| Kestrel.Endpoints.Http.Url | http://*:8093 | 수신 주소와 포트. 127.0.0.1은 로컬 전용, *는 전체 인터페이스입니다. Docker에서는 *로 수신하고 실제 외부 공개 범위는 포트 게시·방화벽으로 제한합니다. |
| Kestrel.Endpoints.Http.Protocols | Http1 | 일반 REST 호출용 HTTP/1.1. HTTPS에서 HTTP/2도 지원하려면 Http1AndHttp2로 지정할 수 있습니다. REST 로그 전송에 Http2 전용 설정은 필요하지 않습니다. |
| Kestrel.Endpoints.Https.Url | https://*:8443 | 직접 HTTPS를 받을 주소. 사용 가능한 서버 인증서가 필요합니다. |
| Kestrel.Certificates.Default.Path | /etc/logserverd/server.pfx | 개인키를 포함한 PFX 인증서 경로. 상대 경로는 선택한 JSON 폴더 기준이며 Docker에서는 컨테이너 내부 경로입니다. |
| Kestrel.Certificates.Default.Password | 빈 문자열 또는 인증서 비밀번호 | PFX 비밀번호. 환경 변수로 공급할 수 있습니다. 인증서 설정을 비워도 인증서가 생성되지는 않으며, Docker에는 로컬 개발 인증서가 자동으로 전달되지 않습니다. |

ALB에서 HTTPS를 종료한다면 내부 Kestrel에는 HTTP 엔드포인트만 두어도 됩니다. 직접 HTTPS를 제공할 경우 아래 구성을 기존 JSON의 Kestrel 섹션에 적용합니다.

```json
{
  "Kestrel": {
    "Endpoints": {
      "Https": { "Url": "https://*:8443" }
    },
    "Certificates": {
      "Default": { "Path": "/etc/logserverd/server.pfx", "Password": "" }
    }
  }
}
```

PFX에는 개인키가 있어야 합니다. 비밀번호는 Kestrel__Certificates__Default__Password 환경 변수로 공급할 수 있습니다. 운영에는 신뢰할 수 있는 인증서를 사용하며 개발 인증서나 인증서 검증 해제로 대체하지 않습니다. * 바인딩은 외부 인터페이스도 열기 때문에 보안 그룹과 방화벽을 함께 제한합니다.

### 3.7 서버 운영 로그 설정

`Logging.LogLevel`은 게임 이벤트 저장 수준이 아니라 서버의 오류·진행 상황 출력 수준을 정합니다. 다음 값은 3.2절 예시 값입니다.

| 설정 경로 | 예시 값 | 의미 |
|---|---|---|
| Logging.LogLevel.Default | Warning | 별도 지정하지 않은 범주의 최소 출력 수준. 경고와 오류 중심으로 출력합니다. |
| Logging.LogLevel.LogServerD | Information | 로그 서버 자체 범주. 주요 진행 상황과 경고·오류를 출력합니다. |
| Logging.LogLevel.Microsoft.Hosting.Lifetime | Information | 서버 시작·종료 등 호스트 수명 관련 메시지의 출력 수준입니다. |

수준은 `Trace → Debug → Information → Warning → Error → Critical` 순서이며 지정 수준 이상을 통과시킵니다. `None`은 출력을 끕니다. 개발 시 상세 확인에는 Debug를 사용할 수 있지만, 실제 출력에는 **log4net.config의 수준 필터도 함께 적용**되므로 해당 범주의 log4net 설정도 확인해야 합니다.

파일 경로·파일 크기·보관 개수는 appsettings가 아니라 `log4net.config`에서 관리합니다. 현재 파일은 `logs/logserver.log`이며 파일당 10MB, 백업 10개로 설정되어 있습니다. 운영 로그는 복구용 `spool_dir`의 게임 로그 파일과 다릅니다.

## 4. 클라이언트 연동

### 4.1 JWT 인증

실제로 읽는 설정 JSON에 다음 세 항목을 **필수로 설정**합니다. 일반 실행의 기본 파일은 appsettings.json, 현재 Docker 예제는 appsettings.docker.json입니다. 값은 **API 서버에서 토큰을 발급할 때 사용하는 설정과 일치**해야 합니다.

| 설정 | 의미 |
|---|---|
| jwt_secret | API 서버의 토큰 서명에 사용하는 비밀키 |
| jwt_issuer | API 서버가 토큰에 넣는 발급자 값 |
| jwt_audience | API 서버가 토큰에 넣는 대상 값 |

클라이언트는 API 서버에서 받은 토큰을 로그 요청에 함께 보냅니다. 로그 서버는 매 요청의 토큰을 검증합니다. 설정 3개가 같아도 필수 토큰 조건을 만족하지 않으면 401을 반환합니다. 유효한 토큰의 app_id와 요청 본문 appId가 다르면 403입니다.

JWT에는 DB 내부 번호를 싣지 않습니다. 게임 API는 공개 식별자(app_key, external_user_id)를 싣고, 로그 서버가 게임 DB를 읽어 저장용 내부 번호(app_tenants.id, users.id)로 바꿉니다. 저장 테이블(app_id INT, user_id BIGINT)은 그대로입니다.

| JWT 항목 | 필수 조건 |
|---|---|
| 헤더 alg | HS256 |
| iss / aud | jwt_issuer와 일치 / jwt_audience 문자열 또는 이를 포함한 배열 |
| exp | 미래 만료 시각, Unix 초 단위 정수 |
| sub | users.external_user_id. 소문자 hex와 하이픈의 36자 UUID(`Guid.NewGuid().ToString()` 형식) |
| app_id | app_tenants.app_key **JSON 문자열**. 소문자·숫자·`-`·`_` 2~32자, 첫 글자는 문자나 숫자 |
| scope | 공백으로 구분한 문자열에 log:write 포함 |
| nbf | 선택 항목. 있으면 현재 시각 이하의 Unix 초 단위 정수 |

서명이 맞아도 형식이 다르면 게임 DB를 조회하지 않고 401입니다. 게임 DB에 없는(또는 is_active가 아닌) 테넌트, 해당 테넌트에 없는 유저도 401입니다. 게임 DB 조회가 실패하면 503(`identity_unavailable`, Retry-After)이므로 토큰을 버리지 말고 재시도합니다. 변환 결과는 메모리에 캐시하며(최대 10만 건) 없는 유저는 캐시하지 않으므로 방금 가입한 유저도 바로 통과합니다.

**구형 토큰 유예(2026-10-29까지).** 숫자 app_id(양수 INT JSON 정수) + 십진 문자열 sub(양수 BIGINT)인 기존 토큰도 지금처럼 받으며 게임 DB를 조회하지 않습니다. 숫자와 문자열 식별자를 섞은 토큰은 401입니다. 유예가 끝나면 이 경로는 제거됩니다.

발급할 payload 구조 예시입니다. 아래 exp는 설명용이므로 발급 시 현재 Unix 시각에 토큰 유효 시간을 더한 값으로 계산합니다. JWT는 이 payload를 단순 인코딩하는 것이 아니라 서버 비밀키로 HS256 서명해야 합니다.

```json
{
  "iss": "game-api",
  "aud": "game-log",
  "sub": "3f2504e0-4f89-41d3-9a0c-0305e82c3301",
  "app_id": "test-game",
  "scope": "log:write",
  "exp": 1790000000
}
```

테스트 도구(LogTestClient)의 개발용 JWT 발급은 아직 구형 숫자 토큰(`"sub": "1001"`, `"app_id": 1`)을 만듭니다. 유예 기간에는 그대로 동작합니다. 실제 API 서버도 같은 계약을 구현해야 하며, 게임 클라이언트는 토큰을 직접 서명하지 않습니다.

**jwt_secret은 서버 간에만 공유하고 게임 클라이언트에는 넣지 않습니다.** 개발 설정 파일 선택 및 환경 변수 우선순위는 [설정](#guide-section-3)을 참고하세요.

### 4.2 요청

`POST /v1/logs`

본문 **appId**는 프로젝트를 구분하는 필수 값이며, JWT app_id와 **문자열로 바꿔 대소문자까지 정확히(Ordinal)** 비교합니다. 다르면 403입니다. 저장되는 app_id·user_id는 본문이 아니라 토큰에서 확정한 내부 번호(DB **app_id INT**, **user_id BIGINT**)입니다.

| SDK | 본문 appId | 토큰 app_id | 결과 |
|---|---|---|---|
| 신형 | `"test-game"` (JSON 문자열) | `"test-game"` | 통과 |
| 신형 + 아직 구형 토큰 | `"7"` (JSON 문자열) | `7` | 통과 |
| 구형 (2026-10-29까지) | `7` (JSON 정수, 1~2147483647) | `7` | 통과 |
| 신형 토큰 + 내부 번호 | `7` 또는 `"7"` | `"test-game"` | 403 |

본문 appId 문자열은 app_key 형식이거나 선행 0 없는 1~2147483647 십진수여야 하며, JSON 정수는 INT 범위만 받습니다. null·소수·범위 초과는 400입니다.

사용자 식별자는 요청 본문이 아니라 JWT의 **sub**에서 가져옵니다. UUID 하이픈 없는 32자리 규칙은 requestId와 eventId에만 적용합니다.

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
| appId | 필수. JSON 문자열(app_key 또는 십진수) 또는 구형 JSON 정수 1~2147483647, JWT app_id와 문자열로 일치 |
| requestId / eventId | 하이픈 없는 32자리 hex, 저장 시 소문자 |
| events | 기본 최대 100개, 빈 배열 금지 |
| 본문 | 기본 256KiB, gzip 전송 크기와 해제 크기에 각각 적용 |
| payload | 이벤트별 16KiB 이하 JSON 객체 |
| type | 공백 아닌 UTF-8 64바이트 이하 |
| sessionId | 선택/null 허용, UTF-8 64바이트 이하 |
| clientTime | 선택/null 허용, 입력 시 날짜·오프셋 포함 권장, UTC 연도 1000 이상 |

gzip 사용 시 실제 압축된 본문과 `Content-Encoding: gzip`을 함께 보냅니다. 문자열에 헤더만 추가하면 안 됩니다. 본문에 userId를 넣어 사용자를 변경할 수 없으며, 저장 user_id는 JWT sub에서 가져옵니다.

### 4.3 성공 응답

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "accepted": 1,
  "serverId": "a28c572a9c224a3995d56b7d315d465e",
  "seq": 1
}
```

accepted는 요청 수가 아니라 이벤트 수입니다. 202의 저장 보장 범위는 [서버 개요](#guide-section-1)를 참고하세요.

serverId + seq는 서버 실행 내 수신 묶음 추적용입니다. 재시작마다 serverId가 바뀌고 seq는 초기화됩니다. 전역 순서·DB 커밋 순서·중복 방지를 보장하지 않습니다. JS에서 seq 등 큰 정수의 정밀도에도 주의하세요.

### 4.4 실패와 재전송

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

### 4.5 비로그인 익명 로그

`POST /v1/logs/anonymous`

로그인 전(타이틀·약관·튜토리얼 이탈 등) 로그를 JWT 없이 게임의 app_key만으로 받습니다. **로그인 로그와 섞지 않습니다.** 테이블(`game_event_log_anon`), 처리 슬롯·대기실, 큐, 배치 워커, 스풀 디렉터리(`spool_dir/anonymous`), 복구 워커, DB 시도 슬롯이 모두 익명 전용이라 익명 요청이 몰려도 로그인 경로(`/v1/logs`)를 막지 않습니다. 공유하는 것은 DB 가용성·종료 상태와 수신 순번(serverId·seq 의미는 4.3절과 같음)뿐입니다. `/v1/logs`는 이전과 같으며 토큰 없는 요청은 계속 401입니다.

`Authorization` 헤더는 필요 없고 보내도 읽지 않습니다. Content-Type·Content-Encoding(gzip) 처리는 4.2절과 같습니다.

```json
{
  "requestId": "0123456789abcdef0123456789abcdef",
  "appId": "test-game",
  "anonId": "fedcba9876543210fedcba9876543210",
  "events": [
    {
      "eventId": "abcdef0123456789abcdef0123456789",
      "type": "title_view",
      "clientTime": "2026-11-19T00:00:00Z",
      "sessionId": "session-001",
      "payload": { "screen": "title" }
    }
  ]
}
```

| 입력 | 제한 |
|---|---|
| appId | 필수. app_key **JSON 문자열**만. 숫자(구형 appId)·형식 오류는 400 |
| anonId | 필수. 하이픈 없는 32자리 hex, 저장 시 소문자. SDK가 설치마다 만드는 값이며 **인증되지 않은 클라이언트 주장값**입니다 |
| requestId / eventId / type / sessionId / clientTime | 4.2절과 같음 |
| events | 기본 최대 20개(anon_max_events), 빈 배열 금지 |
| payload | 이벤트별 기본 4096바이트 이하 JSON 객체(anon_max_payload_bytes) |
| 본문 | 기본 64KiB(anon_max_body_bytes), gzip 전송·해제 크기 각각 |

성공 응답은 4.3절과 같은 202 `{ requestId, accepted, serverId, seq }`입니다.

**게임별 허용.** 게임 DB `app_tenants`의 행이 `is_active = 1`이고 `anonymous_log_enabled = 1`일 때만 받습니다. 없는 게임·비활성 게임·미허용 게임은 모두 같은 403 `{"error":"anonymous_log_disabled"}`이라 게임 존재 여부가 드러나지 않습니다. 요청마다 게임 DB를 조회하지 않습니다. 서버가 app_tenants 전체(`id, app_key, is_active, anonymous_log_enabled`)를 메모리로 읽어 두고 anon_tenant_refresh_seconds(기본 30초)마다 통째로 교체합니다. 다시 읽다 실패하면 직전 목록을 그대로 쓰고 경고를 남깁니다. 시작 후 한 번도 읽지 못했으면 익명 요청은 503 `identity_unavailable`이며(첫 적재 전에는 5초마다 재시도) 로그인 경로에는 영향이 없습니다.

**배포 순서.** `app_tenants.anonymous_log_enabled TINYINT(1) NOT NULL DEFAULT 0` 컬럼은 GameApiCore EF 마이그레이션이 추가합니다. 로그 서버는 읽기만 합니다. **GameApiCore 마이그레이션을 먼저 배포한 뒤 이 로그 서버를 올립니다.** 컬럼이 없으면 시작 시 게임 DB 확인(`SELECT id, app_key, is_active, anonymous_log_enabled FROM app_tenants LIMIT 0`)이 경고를 남기고 익명 경로는 컬럼이 생길 때까지 503입니다. 게임별 허용은 운영 쪽에서 이 컬럼을 1로 바꿉니다.

**속도 제한.** 접속 IP별(기본 초당 50, 순간 200)과 게임별(기본 초당 2000, 순간 5000) 토큰 버킷이며 초과 시 429 + Retry-After입니다. **기본값은 내부 테스트용으로 넉넉하게 잡았습니다**(2026-11-19) — 익명 로그는 운영툴에서 게임별로 켜고 끌 수 있어, 테스트 중 막히지 않는 쪽을 택했습니다. 외부에 공개하기 전에 예상 사용량에 맞춰 낮추고, 프록시 뒤라면 실제 클라이언트 IP 설정을 먼저 하세요. 처리 슬롯(anon_inflight·anon_waiters 200)도 함께 정합니다 — 요청은 저장이 끝날 때까지 슬롯을 쥐므로 슬롯 수가 처리량 상한이 됩니다. IP 제한은 슬롯 확보·본문 읽기 전에 겁니다. 게임별 제한은 게임이 본문 appId에 있으므로 JSON 파싱·허용 확인 직후, 나머지 본문 검증 전에 겁니다. 둘 다 인스턴스별 메모리 제한입니다. IP 버킷은 최대 10만 개이며 상한에 닿으면 새 IP는 429입니다.

> **프록시 뒤 IP 주의.** IP는 `HttpContext.Connection.RemoteIpAddress`입니다. 서버에 ForwardedHeaders 설정이 없으므로 **ALB·리버스 프록시 뒤에서는 모든 클라이언트가 프록시 IP로 보여** IP 제한(기본 초당 2회)이 익명 트래픽 전체에 걸립니다. 6.3절 구성(ALB 뒤)으로 운영한다면 신뢰할 프록시 범위를 지정한 ForwardedHeaders를 별도로 구성하거나, anon_ip_*를 충분히 올리고 WAF 등 상위 계층에서 IP 제한을 하세요. 신뢰 범위 없이 X-Forwarded-For를 믿으면 클라이언트가 IP를 바꿔 제한을 우회합니다.

| 상태 | 익명 경로 처리 지침 |
|---|---|
| 400 | 본문·appId·anonId·익명 상한 수정. 무한 재시도하지 않음 |
| 403 | anonymous_log_disabled. 게임 허용 여부 확인. 재시도해도 같은 결과 |
| 413 / 415 | 크기·압축·Content-Type 수정 |
| 429 | Retry-After 뒤 재시도 |
| 503 | identity_unavailable(게임 목록 미적재) / server_busy / storage_unavailable, 지연 후 재시도 |

**저장 테이블.** 시작 시 없으면 만들고(로그인 테이블과 같은 방식), `app_id INT`·`anon_id CHAR(32)` 컬럼과 필수 컬럼 SELECT를 확인합니다. 구조를 자동 변경하지 않습니다. 파티션은 로그인 테이블과 같은 고정 53주입니다.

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

user_id 컬럼이 없으므로 로그인 후 유저와 잇는 일은 SDK·분석 쪽 몫입니다. 익명 로그를 로그인 테이블과 합쳐 조회할 때도 anon_id를 유저 식별자로 취급하지 마세요.

## 5. 테스트·조회

### 5.1 웹 테스트 도구

로그 서버와 별도 터미널에서 실행합니다. 이 도구를 실행하는 컴퓨터에는 .NET 10 SDK가 필요합니다. 아래 두 실행 명령 중 로그 서버가 사용하는 설정 파일에 맞는 하나를 선택합니다. 설정이 다르면 토큰 서명·발급자·대상이 달라져 401이 발생할 수 있습니다.

```bash
cd /home/ubuntu/LogServerD
# 직접 실행 서버의 appsettings.json으로 테스트
dotnet run --project tools/LogTestClient -- --TestClient:LogServerConfig=/home/ubuntu/LogServerD/appsettings.json
```

WSL에서 Docker 서버를 테스트하는 경우:

```bash
cd /mnt/c/LogServerD
dotnet run --project tools/LogTestClient -- --TestClient:LogServerConfig=/mnt/c/LogServerD/appsettings.docker.json
```

같은 컴퓨터의 브라우저에서 http://127.0.0.1:8083 을 엽니다. 원격 Ubuntu라면 사용자 PC에서 SSH 터널을 열고 PC 브라우저로 같은 주소에 접속합니다.

```bash
ssh -N -L 8083:127.0.0.1:8083 ubuntu@SERVER_HOST
```

SERVER_HOST는 실제 SSH 서버 주소입니다. 웹 도구는 로컬 접속 전용이며 외부 인터넷에 공개하지 않습니다. 로그 전송은 도구가 실행된 머신에서 수행되므로 화면의 API 주소 127.0.0.1:8081은 그 머신의 로그 서버를 가리킵니다.

다른 JSON으로 테스트하려면 실행 명령 뒤에 --TestClient:LogServerConfig=/절대경로/appsettings.dev.json을 추가합니다. 대상 주소를 변경할 때는 도구 설정의 AllowedTargetHosts도 맞춥니다. 개발 JWT는 서버 JSON에서 키를 읽어 발급하므로 서버의 환경 변수 키와 불일치하지 않게 합니다.

**단건 확인 순서**

1. API 주소에 http://127.0.0.1:8093/v1/logs 를 입력합니다.
2. 앱 ID와 사용자 ID를 정하고 개발용 JWT를 발급합니다.
3. 로그인·인증 성공·아이템 획득/강화 성공/강화 실패/삭제·상점 구매·메일 수령·스테이지 클리어 중 예제를 선택합니다.
4. 이벤트 수 1로 새 ID의 본문을 생성하고 전송합니다.
5. HTTP 응답과 requestId/eventId를 기록하고 DB에서 같은 ID를 조회합니다.

예제는 실제 게임 동작이 아닌 표본 로그입니다. payload.is_test=true, payload.test_run_id로 구분합니다. 잘못된 JWT로 거절된 요청은 게임 로그 테이블에 저장되지 않습니다. 현재 본문 재전송은 같은 ID를 유지하며, 새 본문 생성은 새 ID를 만듭니다.

### 5.2 부하 테스트

전송 속도는 경과 시간 기준으로 제어합니다. 짧은 타이머 지연은 `TestClient.LoadTest.CatchUpWindowMs`(기본 100ms, 허용 10~1000ms) 구간까지 보충하고, 이를 넘긴 발생기 지연이나 동시 요청 상한으로 놓친 전송은 버립니다. 순간적으로 여러 요청이 시작될 수 있으며 매 밀리초 균등 전송을 보장하지 않습니다. 실제 전송 요청/초는 준비·종료 응답 대기를 제외한 전송 구간 기준, 완료 요청/초는 전체 실행 시간 기준입니다. 화면과 결과 HTML에서 두 비율 및 미전송 원인을 확인하세요.

화면에서 먼저 **전체 초당 요청 수·요청당 로그 개수·테스트 시간·가상 사용자 수**를 정하고 전송 목표 미리 보기를 확인합니다. 앱 ID와 로그 예제는 보낼 데이터에서 선택합니다. 동시 요청 상한·전체 요청 수 제한·종료 후 응답 대기·연속 오류 중지·인증 모드·압축은 접힌 **고급 설정**에 있습니다. 고급 설정을 접어도 제한은 적용됩니다. 요청 수 제한으로 시간이 끝나기 전에 종료될 수 있으면 목표 아래에 경고가 표시되며, 실행 중 동시 요청 상한으로 건너뛴 전송 기회는 결과에서 강조합니다.

부하 옵션의 초기값과 허용 범위는 **테스트 클라이언트의** `tools/LogTestClient/appsettings.json`에서 관리합니다. 로그 서버의 appsettings와는 별개입니다.

`TestClient.LoadTest.Inputs`의 각 항목은 `Default`(화면 초기값), `Min`(최솟값), `Max`(최댓값)로 구성됩니다. `Users`는 가상 사용자 수, `Rate`는 전체 목표 요청/초, `Concurrency`는 동시 요청 수, `DurationSeconds`는 전송 시간(초), `MaxRequests`는 전체 요청 수, `EventsPerRequest`는 요청당 이벤트 수, `StopAfterErrors`는 연속 오류 중지 기준, `DrainSeconds`는 종료 유예(초)입니다. `TestClient.LoadTest.MaxTotalEvents`는 최대 요청 수 × 요청당 이벤트 수의 상한입니다.

설정 변경 후 테스트 클라이언트를 재시작하고 화면을 새로 고치세요. 화면 입력 범위와 서버 측 검증에 같은 값이 적용됩니다. 최솟값은 1 이상이고 초기값은 범위 안에 있어야 합니다. 상한을 높이면 메모리 사용과 DB 부하가 늘며, 로그 서버 자체의 요청 제한은 그대로 적용됩니다. 설정한 요청/초는 실제 전송률을 보장하지 않습니다.

| 설정 | 의미 |
|---|---|
| 가상 사용자 수 | 순환할 사용자 ID 수. 전송 속도에 곱하지 않음 |
| 전체 요청/초 | 모든 사용자 합계 목표 HTTP 요청 수 |
| 동시 요청 상한 | 동시에 응답을 기다리는 최대 요청 수 |
| 전송 시간·최대 요청 수 | 신규 전송을 끝내는 조건 |
| 요청당 이벤트 수 | HTTP 요청 하나에 담는 게임 로그 수 |
| 종료 유예 시간 | 신규 전송 종료 후 진행 중 요청을 기다리는 시간 |

명목 로그 수 = min(전체 요청/초 × 전송 시간, 최대 요청 수) × 요청당 이벤트 수입니다. 예를 들어 전체 10요청/초 × 30초 × 7이벤트는 최대 요청 수가 300 이상일 때 명목상 2,100로그입니다.

동시 요청 상한에 도달하면 전송 기회를 건너뛰므로 실제 전송량은 목표보다 적을 수 있습니다. 사용자 1,000명이어도 명목 수량에 1,000을 다시 곱하지 않습니다.

한 번에 한 작업만 실행합니다. 다음은 현재 `tools/LogTestClient/appsettings.json`의 값이며 프로그램에 고정된 성능 한도가 아닙니다. 파일을 변경하면 아래 표보다 실제 설정 파일이 우선합니다. 로그 서버 자체의 제한은 별도로 적용됩니다.

| 설정 키 (Inputs 아래) | 화면 항목 | Default | Min~Max | 의미·주의사항 |
|---|---|---:|---|---|
| Users | 가상 사용자 수 | 20 | 1~1000 | 순환해서 사용할 사용자 ID 개수. 연결 수가 아니며 전송 속도에 곱하지 않습니다. 서버의 사용자별 속도 제한을 고려합니다. |
| Rate | 전체 초당 요청 수 | 10 | 1~1000 | 모든 사용자 합계 목표 HTTP 요청/초. 목표 로그/초는 이 값 × EventsPerRequest입니다. 실제 전송 속도는 결과에서 확인합니다. |
| EventsPerRequest | 요청당 로그 개수 | 7 | 1~100 | HTTP 요청 하나에 넣을 이벤트 수. 서버의 max_events·max_body_bytes·이벤트별 payload 크기 제한도 만족해야 합니다. |
| DurationSeconds | 테스트 시간 (초) | 30 | 1~3600 | 사용자별 토큰 준비 후 신규 요청을 보내는 시간. 종료 응답 대기 때문에 전체 실행 시간은 더 길어질 수 있습니다. |
| Concurrency | 동시 요청 상한 | 10 | 1~1000 | 동시에 응답을 기다리는 최대 요청 수. 도달하면 전송 기회를 건너뛰며 보충하지 않습니다. 스레드 수나 초당 전송량이 아닙니다. |
| MaxRequests | 전체 요청 수 제한 | 300 | 1~1000000 | 실행에서 실제로 전송할 HTTP 요청 수의 상한. 도달하면 시간이 남아 있어도 신규 전송을 끝냅니다. 로그 개수와 구분합니다. |
| DrainSeconds | 종료 후 응답 대기 (초) | 10 | 1~120 | 신규 전송 종료 후 이미 보낸 요청을 기다리는 유예 시간. 초과하면 취소하고 drain_timeout으로 집계하지만 서버 저장 여부는 미확인입니다. |
| StopAfterErrors | 연속 오류 중지 기준 | 50 | 1~10000 | 완료 순서에서 연속 실패가 이 수에 도달하면 중지합니다. 429·통신 오류도 포함하고 202 응답이면 연속 오류 수를 초기화합니다. |

`Default`는 화면을 새로 열 때 채워질 초기값, `Min`과 `Max`는 화면과 API가 허용할 입력 범위입니다. 예를 들어 `Concurrency.Max`를 1000으로 바꿔도 초기값은 10입니다. 실제 실행에서 1000을 쓰려면 화면의 동시 요청 상한을 1000으로 입력하거나 `Default`도 변경해야 합니다. 실행 중 화면 값을 바꿔도 진행 중 작업에는 적용되지 않습니다.

`Inputs` 밖의 공통 옵션은 다음과 같습니다.

| 설정 경로 | 현재 값 | 의미·주의사항 |
|---|---:|---|
| TestClient.LoadTest.MaxTotalEvents | 9000000 | 화면의 MaxRequests × EventsPerRequest 허용 상한. 전송 시간으로 줄여 계산하지 않습니다. 양의 정수이며 코드 허용 최댓값은 2147483647입니다. 설정상 허용과 안전한 메모리 사용량은 별개입니다. |
| TestClient.LoadTest.CatchUpWindowMs | 100 | 늦게 깨어난 타이머의 전송 기회를 보충할 최대 구간(ms). 10~1000 허용. 크게 하면 순간적으로 몰리는 요청이 늘 수 있습니다. 긴 지연으로 버린 기회는 schedulerSkipped로 표시합니다. |
| TestClient.TimeoutSeconds | 30 | HTTP 요청 하나의 응답 본문 수신까지 포함한 제한 시간(초). 코드에서 1~120으로 제한합니다. 전체 테스트 시간이나 종료 유예와 별개이며, 유예 중에도 적용됩니다. |

총 이벤트 제한은 예상 전송량과 다릅니다. 예를 들어 화면의 전체 요청 수 제한이 1,000,000이고 요청당 로그가 10개라면, 30초만 실행하더라도 검증값은 10,000,000이므로 현재 MaxTotalEvents 9,000,000을 초과합니다. 먼저 전체 요청 수 제한을 테스트에 필요한 값으로 낮추세요. 결과 이력과 이벤트 ID를 메모리에 보관하므로 상한을 무작정 높이면 도구의 메모리 사용량이 커집니다.

**초당 1,000요청·로그 10,000개를 30초간 보내는 예시**

| 화면 입력 | 값 |
|---|---:|
| 전체 초당 요청 수 | 1000 |
| 요청당 로그 개수 | 10 |
| 테스트 시간 | 30초 |
| 가상 사용자 수 | 1000 |
| 동시 요청 상한 (고급) | 1000 |
| 전체 요청 수 제한 (고급) | 30000 |
| 종료 후 응답 대기 (고급) | 10초 |
| 연속 오류 중지 기준 (고급) | 50 |

인증 모드는 사용자별 정상 JWT를 사용합니다. 목표는 300,000이벤트이며 MaxTotalEvents는 300,000 이상이어야 합니다. 현재 설정 9,000,000이면 통과합니다. 동시 요청 1000은 이 예시의 값이지 모든 환경에서 권장하는 값은 아닙니다. 낮은 부하부터 올리며 응답 지연과 오류를 확인하세요. 시간과 요청 수 중 먼저 도달한 조건으로 종료하므로 목표 수량이 정확히 전부 전송되는 것은 아닙니다.

앱 ID는 로그 서버가 허용하는 양수 INT 값, 로그 예제는 전송할 이벤트 종류입니다. 정상 JWT는 선택한 로그 서버 설정 파일로 사용자별 생성하며 단건 전송 화면의 토큰을 사용하지 않습니다. 테스트 토큰 만료 시각은 발급 시점에 테스트 시간 + 종료 유예 + 5분을 더해 정합니다. JWT 없음·잘못된 JWT 모드는 인증 오류 확인용으로, 정상 저장 부하 테스트와 구분합니다. gzip은 요청 본문을 압축하지만 로그 개수는 바꾸지 않으며 서버의 압축 해제 후 크기 제한도 적용됩니다.

설정 파일을 변경했다면 테스트 클라이언트를 재시작하고 화면에서 Ctrl+F5로 새로고침하세요. `http://127.0.0.1:8083/api/load/settings`에서 실행 중인 도구의 적용값을 확인할 수 있습니다(도구 포트를 변경했다면 주소도 변경). 화면이 이전 상한을 표시하면 재시작과 새로고침 여부를 먼저 확인합니다. 설정 파일을 바꾸는 것과 화면에서 이번 실행 값을 바꾸는 것은 별개입니다.

시간·요청 수·오류 한도 또는 수동 중지에 도달하면 신규 전송을 끝내고 기본 10초(1~120초 설정) 동안 응답을 기다립니다. drain_timeout은 종료 유예 초과이며 실제 통신 오류와 구분합니다. 완료 후 결과 HTML을 다운로드하세요. 다음 실행·도구 종료 전에 저장하지 않으면 결과를 잃을 수 있습니다.

테스트 자체가 DB에 데이터를 기록합니다. 운영 DB에서 연습하지 않으며 결과의 202 건수만으로 DB 반영을 확정하지 않습니다.

### 5.3 DB와 Metabase

기본 DB는 game_logs, 테이블은 game_event_log입니다. DB 이름은 설정 가능하지만 테이블명은 코드에 고정되어 있습니다. 여러 로그 서버가 같은 호환 테이블을 사용할 수 있습니다.

app_id는 양수 INT, user_id는 양수 BIGINT입니다. 서버는 시작 시 필수 컬럼을 확인하며 테이블 구조를 자동 변경하지 않습니다. 호환되지 않는 테이블은 DB·전체 스풀을 백업하고 스키마를 검토한 뒤 사용하세요. 스풀은 원본 형식을 보존하며 손상되거나 해석할 수 없는 파일은 corrupt로 격리합니다.

파티션은 UTC received_at의 YEARWEEK(received_at,3) % 100 기준 1~53입니다. 연도가 바뀌어도 같은 파티션에 계속 쌓이며 자동 만료·삭제는 없습니다. 주차 파티션 삭제는 여러 연도의 해당 주 데이터를 함께 삭제할 수 있습니다.

Metabase에서 MySQL 로그 DB를 **읽기 전용 계정**으로 연결하고 새 SQL 질문을 만듭니다. 아래처럼 게임·시간·요청 범위를 좁혀 실제 반영을 확인할 수 있습니다.

```sql
SELECT received_at, user_id, event_type, event_id, request_id
FROM game_event_log
WHERE app_id = 1
  AND received_at >= '2026-09-17 00:00:00'
  AND received_at <  '2026-09-18 00:00:00'
  AND request_id = '0123456789abcdef0123456789abcdef'
ORDER BY received_at, id;
```

날짜는 UTC 예시이고 request_id는 전송 결과의 실제 값으로 변경합니다. 스풀 복구가 끝나기 전에는 집계가 적을 수 있습니다. 총 행 수 대신 수락된 eventId가 DB에 있는지 대조하고 중복 행은 별도로 구분합니다.

Metabase 설치·MySQL 연결은 5.4절, DAU·아이템 판매·강화 등 운영 통계와 SQL은 5.5절을 참고하세요. 부하 테스트 실행별 조회는 docs/metabase-test-queries.sql과 docs/metabase-test-guide.md에 별도로 정리되어 있습니다.

### 5.4 Metabase 간단 실행·게임 DB 연결

Metabase는 MySQL의 게임 로그를 조회·집계하는 별도 웹 도구입니다. 먼저 Docker로 실행한 뒤 웹 화면에서 게임 DB를 연결하면 통계 예제를 사용할 수 있습니다. 간단 실행에는 Compose 파일, metabase.env, MB_DB_* 또는 버전 입력 절차가 필요하지 않습니다.

#### Docker로 간단 실행

Docker Engine이 실행 중인 환경에서 다음 명령을 사용합니다. 같은 이름의 컨테이너가 이미 있으면 다시 만들지 말고 docker start metabase로 시작하세요. [공식 Docker 실행 안내](https://www.metabase.com/docs/latest/installation-and-operation/running-metabase-on-docker)

```bash
docker run -d --name metabase -p 127.0.0.1:3000:3000 metabase/metabase
```

브라우저에서 http://localhost:3000/setup으로 접속해 관리자 계정을 만들고 아래 게임 DB 연결로 진행합니다. 초기화에는 시간이 걸릴 수 있습니다. 로그나 상태를 확인할 때만 다음 명령을 사용하세요.

```bash
docker logs --tail 100 metabase
curl -fsS http://localhost:3000/api/health
# 종료 / 다시 시작
docker stop metabase
docker start metabase
```

이 명령은 로컬 접속만 허용합니다. 원격 서버에서는 SSH 포트 전달 또는 접근 제한된 HTTPS 프록시를 사용하세요. MB_JETTY_HOST/PORT를 지정하지 않아도 기본 웹 포트 3000으로 실행합니다.

**간단 실행은 Metabase 자체 설정을 내장 H2 DB에 저장합니다.** 별도 저장소 연결이 없는 이 예제에서 컨테이너를 삭제하면 질문·대시보드·사용자·DB 연결 설정을 잃을 수 있습니다. stop/start는 같은 컨테이너를 유지하지만 삭제·재생성은 다릅니다. 분석 대상 game_logs의 로그를 삭제한다는 뜻은 아닙니다. 지속 운영과 설정 보존에는 5.6절의 MySQL 설정 저장소를 사용하세요.

#### 게임 DB 읽기 전용 계정

game_logs에 SELECT 권한이 있는 계정으로 연결합니다. 이미 계정이 준비되어 있으면 생성 단계는 생략하세요. DB 관리자가 실행하는 예시이며 HOST_FROM_METABASE와 비밀번호는 실제 값으로 바꿉니다. 필요한 출발지 범위만 허용하고 방화벽도 제한하세요.

```sql
CREATE USER 'metabase_reader'@'HOST_FROM_METABASE' IDENTIFIED BY 'REPLACE_WITH_READER_PASSWORD';
GRANT SELECT ON game_logs.* TO 'metabase_reader'@'HOST_FROM_METABASE';
```

게임 DB 주소는 Metabase 컨테이너에서 접근할 수 있어야 합니다. localhost는 Metabase 컨테이너 자신입니다. MySQL이 같은 Docker 호스트에 포트를 게시한 경우, 처음 만들 때 다음처럼 호스트 별칭을 추가할 수 있습니다.

```bash
docker run -d --name metabase \
  --add-host=host.docker.internal:host-gateway \
  -p 127.0.0.1:3000:3000 metabase/metabase
```

위 두 run 명령 중 네트워크에 맞는 하나만 실행합니다. 이 경우 웹의 DB 연결 주소는 host.docker.internal과 MySQL의 호스트 게시 포트입니다. MySQL이 호스트 loopback에만 포트를 열었다면 컨테이너에서 접근하지 못할 수 있습니다. 같은 사용자 정의 Docker 네트워크로 연결하면 MySQL 컨테이너의 서비스 이름/별칭과 내부 포트를 사용할 수 있습니다. 원격 MySQL은 해당 서버 주소를 사용합니다. 별칭을 추가하려고 설정이 들어 있는 컨테이너를 백업 없이 삭제하지 마세요.

#### 게임 로그 연결·질문 저장

1. 관리자 화면의 데이터베이스 추가에서 MySQL을 선택합니다.
2. game_logs DB와 metabase_reader 계정을 입력합니다. 이 연결은 분석 대상 게임 DB 연결입니다. 서버 간 통신은 환경에 맞게 TLS를 설정합니다.
3. 새 SQL 질문을 만들고 아래 쿼리 중 하나를 붙여넣습니다. SQL 전체 묶음을 한 질문에 실행하지 않습니다.
4. app_id 변수는 숫자, start_date와 end_date는 기본 날짜 변수로 설정합니다. 필드 필터가 아닙니다. 예: app_id=1, start_date=2026-09-01, end_date=2026-10-01.
5. 결과를 실행한 뒤 아래 권장 차트로 저장하고 '게임 운영' 대시보드에 추가합니다. 대시보드의 앱 ID·시작일·종료일 필터를 각 질문의 변수에 연결합니다. 종료일은 포함하지 않습니다.

[MySQL 연결](https://www.metabase.com/docs/latest/databases/connections/mysql), [SQL 변수 설정](https://www.metabase.com/docs/latest/questions/native-editor/sql-parameters)을 참고하세요. 질문·대시보드를 자동 설치하는 기능은 이 프로젝트에 포함하지 않습니다.

### 5.5 게임 운영 통계 예제

아래는 MySQL 8 이상에서 사용하는 SELECT 예제입니다. 로그 DB에 뷰·테이블을 새로 만들지 않습니다. 단순 요청 건수와 운영 지표의 의미를 구분하세요.

| 질문 | 지표 정의 | 차트 |
|---|---|---|
| 로그인 기준 DAU | 하루에 login 성공 로그를 기록한 고유 사용자 | 날짜별 선 그래프 |
| 아이템 판매 | 성공한 상점 구매의 수량 합계·구매자·사용 재화 | 아이템별 표/막대 |
| 아이템 획득 | 획득 경로·아이템별 지급 수량 | 경로별 막대 |
| 강화 성공률 | 성공 건수 ÷ 성공·실패 결과가 확정된 시도 수 | 강화 전 레벨별 표 |
| 메일 보상 수령 | 보상 아이템별 수령 건수·고유 사용자·수량 | 아이템별 표 |

공통 기준: received_at은 UTC 저장, 날짜 표시는 한국 시간(UTC+9), 시작일 포함·종료일 제외입니다. 입력 날짜를 UTC 경계로 바꾸므로 Metabase 화면에서 다시 9시간을 더하지 않습니다. client_time 기준 행동일 통계가 아니라 서버 수신일 통계입니다. 스풀 복구가 늦으면 과거 날짜의 집계도 나중에 바뀝니다. 로그가 없는 날짜는 행이 나오지 않으며 누락과 0은 구분합니다.

**start_date와 end_date에는 한국 시간(KST, UTC+9) 기준 날짜를 입력하세요. UTC로 직접 변환해서 입력하지 마세요.** 이 절의 SQL이 입력 날짜에서 9시간을 빼 UTC 조회 경계로 변환합니다. 종료일은 조회에 포함되지 않으므로 마지막으로 조회할 날짜의 다음 날을 입력합니다.

예를 들어 한국 시간 **2026년 9월 22일 하루**를 조회할 때는 다음과 같이 입력합니다.

| 필터 | 입력값 |
|---|---|
| start_date | 2026-09-22 |
| end_date | 2026-09-23 |

실제 DB 조회 범위는 UTC `2026-09-21 15:00:00` 이상, `2026-09-22 15:00:00` 미만입니다. DAU의 표시 날짜는 SQL에서 received_at에 9시간을 더해 한국 날짜로 묶습니다. 이 입력 규칙은 아래 5.5절의 통계 SQL에 공통으로 적용됩니다.

기본은 payload.is_test=true인 로그를 제외합니다. 현재 웹 테스트 예제는 이 값이 true이므로 결과가 비어 있는 것이 정상입니다. 테스트 DB에서 연습할 때만 해당 필터를 제거하거나 true 조건으로 바꾼 별도 질문을 저장하세요. 운영 질문에는 테스트 제외 조건을 유지합니다.

수량 합계 쿼리는 app_id·event_id별로 범위 안의 첫 행만 사용합니다. SDK는 같은 이벤트 재전송 시 eventId를 유지하고 다른 이벤트에는 새 ID를 발급해야 합니다. 서로 다른 ID로 재발생한 같은 거래, 조회 범위를 넘는 중복, 같은 ID인데 내용이 다른 충돌은 이 SQL만으로 해결하지 못합니다. 정산·환불·현금 매출은 클라이언트 로그만 믿지 말고 서버가 확정한 거래 데이터와 대조하세요.

#### A. 로그인 기준 DAU

```sql
SELECT DATE(received_at + INTERVAL 9 HOUR) AS log_date,
       COUNT(DISTINCT user_id) AS login_dau
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= CAST({{start_date}} AS DATETIME) - INTERVAL 9 HOUR
  AND received_at < CAST({{end_date}} AS DATETIME) - INTERVAL 9 HOUR
  AND event_type = 'login'
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) = 'success'
  AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.is_test')), 'false') <> 'true'
GROUP BY log_date
ORDER BY log_date;
```

이것은 로그인 기준 DAU입니다. 같은 사용자가 같은 날 여러 번 로그인해도 한 명으로 집계하며 실패 로그인은 제외합니다. 인증 로그(auth_success)는 이 지표에 사용하지 않습니다. 날짜가 바뀌어도 로그인 상태를 유지하며 활동한 사용자는 빠질 수 있습니다. 실제 활동 DAU가 필요하면 게임 팀이 활동 이벤트 목록을 정하고 event_type과 result 조건을 해당 이벤트 규격에 맞춰 작성하세요. 일별 DAU 합계는 MAU가 아닙니다. 로그인 기준 월간 고유 사용자는 같은 로그인 성공 조건으로 월 전체에서 COUNT(DISTINCT user_id)를 계산합니다.

#### B. 아이템 판매 수량·구매자·사용 재화

여기서 판매는 **상점이 유저에게 판매한 성공 구매**입니다. 유저가 아이템을 되파는 행위는 별도 이벤트로 정의하세요. 테스트 클라이언트의 '상점 아이템 구매'를 선택하면 item_purchase 예제를 전송할 수 있습니다. SDK에서도 다음 형태로 기록합니다. 이벤트명은 요청의 type이며 DB의 event_type으로 저장됩니다. 기존 로그 API나 테이블 변경은 필요하지 않습니다.

```json
{
  "eventId": "0123456789abcdef0123456789abcdef",
  "type": "item_purchase",
  "payload": {
    "transaction_id": "order-20260921-0001",
    "item_id": 1001,
    "quantity": 3,
    "currency": "gold",
    "total_price": 300,
    "result": "success",
    "is_test": true
  }
}
```

위는 events 배열에 넣는 단일 이벤트 예시입니다. app_id·requestId·Bearer 토큰을 포함한 전체 요청 규격은 4절을 따릅니다. eventId는 그대로 재사용하지 말고 새 이벤트마다 발급합니다. quantity는 양의 정수, total_price는 해당 행 전체의 결제 금액(단가 아님), currency는 재화 종류입니다. 한 거래의 여러 상품은 상품별로 다른 eventId를 보내고 transaction_id로 묶습니다. 구매 이벤트 수는 주문 수와 다르며 환불은 이 예제에서 차감하지 않습니다.

```sql
WITH ranked AS (
  SELECT user_id, payload,
         ROW_NUMBER() OVER (PARTITION BY app_id, event_id ORDER BY received_at, id) AS rn
  FROM game_event_log
  WHERE app_id = {{app_id}}
    AND received_at >= CAST({{start_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND received_at < CAST({{end_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND event_type = 'item_purchase'
    AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.is_test')), 'false') <> 'true'
), sales AS (
  SELECT user_id,
         JSON_UNQUOTE(JSON_EXTRACT(payload, '$.item_id')) AS item_id,
         JSON_UNQUOTE(JSON_EXTRACT(payload, '$.currency')) AS currency,
         CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.quantity')) AS UNSIGNED) AS quantity,
         CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.total_price')) AS DECIMAL(20,2)) AS total_price
  FROM ranked WHERE rn = 1
    AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) = 'success'
    AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.quantity')) REGEXP '^[1-9][0-9]{0,8}$'
    AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.total_price')) REGEXP '^[0-9]{1,16}([.][0-9]{1,2})?$'
)
SELECT item_id, currency, COUNT(*) AS purchase_events,
       COUNT(DISTINCT user_id) AS buyers, SUM(quantity) AS sold_quantity,
       SUM(total_price) AS currency_spent
FROM sales
WHERE item_id IS NOT NULL AND currency IS NOT NULL
GROUP BY item_id, currency
ORDER BY sold_quantity DESC;
```

quantity=3인 이벤트 하나는 판매 건수 1, 판매 수량 3입니다. gold·gem·KRW를 합쳐 단일 금액으로 표시하지 마세요. 이 쿼리는 currency별로 분리하며 게임 재화 사용량을 현금 매출이라고 표시하지 않습니다.

#### C. 획득 경로별 아이템 지급량

현재 item_acquire 예제의 item_id·quantity·source 필드를 사용합니다. source=stage_reward, mail, shop 등 팀 내 이름을 통일하세요. 메일/구매 로그와 item_acquire가 같은 지급을 각각 기록할 수 있으므로 두 이벤트의 수량을 합산하면 이중 집계됩니다.

```sql
WITH ranked AS (
  SELECT payload, ROW_NUMBER() OVER (PARTITION BY app_id, event_id ORDER BY received_at, id) AS rn
  FROM game_event_log
  WHERE app_id = {{app_id}}
    AND received_at >= CAST({{start_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND received_at < CAST({{end_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND event_type = 'item_acquire'
    AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.is_test')), 'false') <> 'true'
)
SELECT JSON_UNQUOTE(JSON_EXTRACT(payload, '$.item_id')) AS item_id,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.source')) AS source,
       SUM(CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.quantity')) AS UNSIGNED)) AS acquired_quantity
FROM ranked
WHERE rn = 1
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.quantity')) REGEXP '^[1-9][0-9]{0,8}$'
GROUP BY item_id, source
ORDER BY acquired_quantity DESC;
```

#### D. 아이템·강화 전 레벨별 성공률

현재 item_enhance의 item_id·level_before·result를 사용합니다. result는 success 또는 failure로 통일한 예시입니다. 테스트 클라이언트의 '아이템 강화'와 '아이템 강화 실패'는 둘 다 item_enhance로 기록하고 result만 구분합니다. 이 표본의 성공률은 게임의 실제 확률 검증 결과가 아닙니다. 취소·결과 미정은 분모에서 제외합니다.

```sql
WITH ranked AS (
  SELECT payload, ROW_NUMBER() OVER (PARTITION BY app_id, event_id ORDER BY received_at, id) AS rn
  FROM game_event_log
  WHERE app_id = {{app_id}}
    AND received_at >= CAST({{start_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND received_at < CAST({{end_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND event_type = 'item_enhance'
    AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.is_test')), 'false') <> 'true'
), attempts AS (
  SELECT JSON_UNQUOTE(JSON_EXTRACT(payload, '$.item_id')) AS item_id,
         CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.level_before')) AS UNSIGNED) AS level_before,
         JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) AS result
  FROM ranked WHERE rn = 1
    AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.level_before')) REGEXP '^[0-9]{1,4}$'
)
SELECT item_id, level_before, COUNT(*) AS attempts,
       SUM(result = 'success') AS successes,
       ROUND(100.0 * SUM(result = 'success') / NULLIF(COUNT(*), 0), 2) AS success_pct
FROM attempts WHERE result IN ('success', 'failure')
GROUP BY item_id, level_before
ORDER BY item_id, level_before;
```

success_pct는 이미 0~100 값이므로 Metabase에서 다시 100배 하는 백분율 서식을 적용하지 않습니다. 시도 수가 적은 구간은 성공률만으로 판단하지 마세요.

#### E. 메일 보상 수령 현황

mail_receive는 메일 도착이 아니라 보상 수령 완료로 정의합니다. reward_item_id별로 나눠 서로 다른 아이템 수량을 섞지 않습니다. 이 쿼리만으로는 미수령 수나 수령률을 알 수 없습니다. 수령률에는 별도의 발송 대상/지급 대상 데이터가 필요합니다.

```sql
WITH ranked AS (
  SELECT user_id, payload, ROW_NUMBER() OVER (PARTITION BY app_id, event_id ORDER BY received_at, id) AS rn
  FROM game_event_log
  WHERE app_id = {{app_id}}
    AND received_at >= CAST({{start_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND received_at < CAST({{end_date}} AS DATETIME) - INTERVAL 9 HOUR
    AND event_type = 'mail_receive'
    AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.is_test')), 'false') <> 'true'
)
SELECT JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reward_item_id')) AS reward_item_id,
       COUNT(*) AS received_events, COUNT(DISTINCT user_id) AS receivers,
       SUM(CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reward_quantity')) AS UNSIGNED)) AS reward_quantity
FROM ranked
WHERE rn = 1 AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) = 'success'
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reward_quantity')) REGEXP '^[1-9][0-9]{0,8}$'
GROUP BY reward_item_id
ORDER BY received_events DESC;
```

#### 대시보드 구성·수치 검증

상단에 앱 ID·시작일·종료일 필터, 첫 줄에 로그인 기준 DAU 추이, 다음 줄에 판매 수량/구매자 표, 아래에 획득 경로·강화 성공률·메일 수령 표를 배치하면 됩니다. DAU는 날짜별 값이며 여러 날의 합계를 기간 고유 사용자로 표시하지 않습니다. 자동 새로고침은 처음에는 끄고 좁은 기간부터 확인하세요.

테스트 클라이언트에서 구매·강화 실패를 포함한 9종의 예제를 선택할 수 있습니다. 전체 혼합은 요청 안에서 예제 목록 첫 항목부터 순서대로 선택하므로 9종을 모두 포함하려면 요청당 이벤트 수를 9 이상으로 지정합니다. 부하 테스트의 요청당 이벤트 기본값은 7입니다. 특정 종류만 시험하려면 해당 예제를 직접 선택하세요. 모든 자동 예제는 is_test=true입니다.

검증용 테스트 DB에서 같은 eventId로 판매 quantity=3을 두 번 저장하면 판매 수량 3, 다른 eventId로 quantity=2를 추가하면 5가 나오는지 대조합니다. 재전송 시험은 새 예제를 생성하지 말고 기존 요청 JSON의 ID를 유지합니다. 같은 날 동일 유저의 로그인 성공 두 건은 DAU 1이며, 로그인 실패만 있거나 인증 로그만 있는 사용자는 포함하지 않습니다. 강화 성공 1·실패 1은 50%가 되어야 합니다. 이때 테스트 데이터 필터를 시험용 질문에서만 조정하세요. 자정 경계와 통화별 분리도 확인합니다.

SQL은 payload 형식이 계약에 맞는 로그를 기준으로 합니다. 일부 잘못된 숫자는 제외하지만 완전한 데이터 검증기는 아니므로 누락/null 항목과 원본 표본도 확인하세요. 클라이언트 로그는 위조·누락될 수 있습니다. 신규 사용자 수에는 가입 완료 이벤트, 잔존율에는 가입 코호트와 활동 이벤트, 매출에는 확정 결제·환불 데이터가 추가로 필요합니다. 없는 이벤트로 해당 수치를 추정하지 않습니다.

범위는 app_id·received_at으로 제한합니다. JSON 집계/중복 제거는 많은 행을 읽을 수 있으며 기존 주차 파티션만으로 빠른 조회를 보장하지 않습니다. 빈번한 장기간 조회는 집계 테이블이나 읽기 전용 복제본을 검토하고, 운영 DB에서 부하 테스트와 무거운 대시보드를 동시에 돌리지 마세요. 운영 사용자에게 필요한 질문/컬렉션만 공개하고 개인정보가 포함된 원본 SQL·CSV 내보내기 권한은 제한합니다.

Metabase 설치와 실제 MySQL 통계 결과는 사용할 환경에서 검증해야 합니다. 부하 테스트 전용 쿼리는 docs/metabase-test-queries.sql을 사용하고 운영 통계와 분리하세요.

### 5.6 Metabase 지속 운영 설정 (선택)

질문·대시보드를 보존하며 지속 운영할 때 사용하는 설정입니다. 간단 실행과 통계 연습에는 이 절의 Compose·환경 파일·버전 입력 절차가 필요하지 않습니다. 여기서는 Metabase 설정 저장소를 MySQL로 지정합니다. 분석 대상 game_logs와 구분하세요.

간단 실행으로 만든 질문·대시보드를 유지하려면 먼저 H2 데이터를 백업하고 [공식 H2 이관 절차](https://www.metabase.com/docs/latest/installation-and-operation/migrating-from-h2)를 따라야 합니다. MB_DB_*를 지정하는 것만으로 기존 내용이 옮겨지지는 않습니다. 이관 확인 전에 간단 실행 컨테이너를 삭제하지 마세요. 같은 3000 포트를 사용하므로 실행 중인 Metabase를 먼저 정상 종료합니다.

| DB | 용도 | Metabase 계정 권한 |
|---|---|---|
| metabase_app | 질문·대시보드·사용자·연결 정보 저장 | 해당 DB의 테이블 생성·변경·읽기·쓰기 |
| game_logs | 분석할 게임 로그 | SELECT만 허용 |

두 DB를 같은 MySQL 인스턴스에 둘 수 있지만 계정은 분리합니다. Metabase 설정 저장소도 MySQL을 사용하며, 로그 DB를 설정 저장소로 지정하지 않습니다. 공식 문서는 현재 설정 저장소로 MySQL 8.4 이상을 권장하고 utf8mb4를 요구합니다. 설치 버전의 지원 범위를 확인하세요. [설정 DB 안내](https://www.metabase.com/docs/latest/installation-and-operation/configuring-application-database)

#### DB 준비

DB 관리 권한으로 다음을 실행합니다. 비밀번호와 접속 출발지 HOST_FROM_METABASE를 실제 환경에 맞게 바꾸세요. Docker에서는 출발지가 컨테이너/네트워크 주소일 수 있습니다. 모든 호스트 허용 대신 필요한 범위만 허용하고 방화벽도 제한합니다. 기존 동일 계정이 있으면 새로 만들지 말고 권한을 확인하세요.

```sql
CREATE DATABASE metabase_app CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
CREATE USER 'metabase_app'@'HOST_FROM_METABASE' IDENTIFIED BY 'REPLACE_WITH_APP_PASSWORD';
GRANT ALL PRIVILEGES ON metabase_app.* TO 'metabase_app'@'HOST_FROM_METABASE';
```

#### MySQL 설정 저장소를 사용하는 Compose

Docker Engine·Compose가 설치된 상태를 가정합니다. 별도 작업 폴더에 compose.metabase.yaml과 metabase.env를 직접 작성합니다. 아래 파일은 문서 예제이며 자동 생성되지 않습니다. 로그 서버 Compose에 합칠 필요는 없습니다. 검증할 Metabase OSS 버전 태그를 지정하고 업데이트도 같은 방식으로 버전을 고정합니다. [Docker 실행 안내](https://www.metabase.com/docs/latest/installation-and-operation/running-metabase-on-docker)

```yaml
name: game-metabase
services:
  metabase:
    image: metabase/metabase:${METABASE_VERSION:?Metabase OSS 버전 태그를 지정하세요}
    restart: unless-stopped
    ports:
      - "127.0.0.1:3000:3000"
    env_file:
      - metabase.env
    extra_hosts:
      - "host.docker.internal:host-gateway"
    logging:
      driver: json-file
      options:
        max-size: "10m"
        max-file: "5"
```

metabase.env 예시입니다. MB_DB_HOST는 Metabase 설정 저장용 MySQL 주소입니다. 아래는 같은 Docker 호스트에 게시한 MySQL 포트를 경유하는 예시이며, 3306:3306으로 게시했다면 MB_DB_PORT=3307입니다. 같은 Docker 네트워크에서는 DB 서비스 이름과 내부 포트를 사용할 수 있습니다. 비밀번호는 예시를 그대로 사용하지 마세요.

```text
MB_DB_TYPE=mysql
MB_DB_DBNAME=metabase_app
MB_DB_HOST=host.docker.internal
MB_DB_PORT=3306
MB_DB_USER=metabase_app
MB_DB_PASS=REPLACE_WITH_APP_PASSWORD
MB_JETTY_HOST=0.0.0.0
MB_JETTY_PORT=3000
```

```bash
chmod 600 metabase.env
read -r -p '사용할 OSS 버전 태그(v0.…): ' METABASE_VERSION
export METABASE_VERSION
docker compose -f compose.metabase.yaml config --quiet
docker compose -f compose.metabase.yaml up -d
docker compose -f compose.metabase.yaml logs --tail 100 metabase
curl -fsS http://localhost:3000/api/health
# 종료할 때도 동일한 METABASE_VERSION 값을 사용합니다.
docker compose -f compose.metabase.yaml stop metabase
```

확인 후 계속 사용할 때는 up -d로 다시 실행합니다. 브라우저에서 http://localhost:3000/setup으로 접속해 관리자 계정을 만듭니다. 원격 서버에서는 SSH 포트 전달 또는 접근 제한된 HTTPS 프록시를 사용하고 3000을 인터넷 전체에 공개하지 마세요. metabase.env는 Git에 넣지 않습니다. 질문·대시보드는 metabase_app에 저장되므로 이 DB를 백업해야 합니다. 업그레이드 전에 DB 백업과 이전 이미지 버전을 확보하고, 버전 간 DB 마이그레이션 때문에 이미지 태그만 되돌리는 롤백을 보장하지 않습니다.

#### Docker 없이 JAR 서비스로 운영

Ubuntu에 설치할 Metabase 버전이 요구하는 JRE를 준비합니다. 현재 공식 문서는 Java 25를 요구하므로 java -version을 확인하고 해당 버전의 지원 JRE를 설치하세요. 검증한 OSS 릴리스의 metabase.jar를 공식 배포처에서 받아 /opt/metabase/metabase.jar에 배치합니다. [JAR 설치·요구 버전](https://www.metabase.com/docs/latest/installation-and-operation/running-the-metabase-jar-file)

```bash
java -version
sudo useradd --system --home-dir /opt/metabase --shell /usr/sbin/nologin metabase
sudo install -d -o metabase -g metabase /opt/metabase
# 다운로드한 파일 위치에서 실행합니다.
sudo install -m 644 metabase.jar /opt/metabase/metabase.jar
sudo install -m 600 metabase.env /etc/metabase.env
sudoedit /etc/metabase.env
```

이미 전용 사용자가 있으면 useradd는 생략합니다. /etc/metabase.env에는 위와 같은 MB_DB_*를 넣되, MySQL이 같은 Ubuntu 호스트의 게시 포트에 있다면 MB_DB_HOST=127.0.0.1로 지정합니다. 원격 DB는 실제 주소를 사용합니다. JAR 실행에는 Docker 전용 호스트 별칭을 그대로 사용하지 마세요. MB_JETTY_HOST=127.0.0.1로 변경하여 로컬에만 웹 포트를 엽니다.

/etc/systemd/system/metabase.service를 다음 내용으로 작성합니다.

```ini
[Unit]
Description=Metabase game analytics
After=network-online.target
Wants=network-online.target

[Service]
User=metabase
Group=metabase
WorkingDirectory=/opt/metabase
EnvironmentFile=/etc/metabase.env
ExecStart=/usr/bin/java --add-opens java.base/java.nio=ALL-UNNAMED -jar /opt/metabase/metabase.jar
Restart=on-failure
RestartSec=10
TimeoutStopSec=120
UMask=0077

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now metabase
sudo systemctl status metabase
sudo journalctl -u metabase -n 100 --no-pager
curl -fsS http://localhost:3000/api/health
# 필요할 때 정상 종료
sudo systemctl stop metabase
```

실제 java 경로가 다르면 ExecStart를 수정합니다. Docker와 JAR 중 한 방식만 선택하고 같은 3000 포트로 동시에 실행하지 않습니다. 서비스 재개는 systemctl start metabase입니다. 설정 DB 백업 원칙은 Docker와 같습니다.

## 6. 배포·운영

다음은 직접 실행 파일을 배포하는 경우의 참고 절차입니다. 실제 서비스 구성은 프로젝트에서 결정합니다. Docker 예제는 2.4절의 로컬 개발·테스트 용도로만 제공합니다.

### 6.1 빌드 산출물 준비

아래는 프레임워크 종속 배포 예시입니다. 빌드 머신은 .NET 10 SDK, 실행 머신은 ASP.NET Core Runtime 10이 필요합니다. [Microsoft 배포 안내](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/linux-nginx?view=aspnetcore-10.0)를 참고하세요.

```bash
cd /home/ubuntu/LogServerD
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

### 6.2 systemd 서비스 예시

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

### 6.3 HTTPS·ALB

권장 구성은 외부 HTTPS → ALB TLS 종료 → 제한된 내부 HTTP → Kestrel입니다.

- ALB 뒤에서는 Kestrel 주소를 `http://*:8093` 등 인스턴스에서 수신 가능한 주소로 설정합니다.
- 인스턴스 보안 그룹은 해당 포트를 ALB에서만 접근하도록 제한합니다.
- ALB Target Group에 인스턴스와 포트를 등록하고 HTTP GET /readyz, 성공 코드 200으로 헬스체크를 설정합니다. 단순 생존 확인은 /healthz입니다. /health는 구현돼 있지 않습니다.
- 모든 타깃이 비정상이면 ALB가 fail-open으로 요청을 보낼 수 있으므로 헬스체크만으로 차단을 보장하지 않습니다. [AWS 헬스체크 문서](https://docs.aws.amazon.com/elasticloadbalancing/latest/application/target-group-health-checks.html)
- ops/status는 외부에 공개하지 말고 내부 접근과 운영 키로 제한합니다.
- 요청 타임아웃·등록 해제 지연은 앱 응답 대기와 종료 유예를 고려해 설정합니다. 원본 클라이언트 IP나 Forwarded Headers에 의존하는 기능을 추가할 때는 신뢰할 프록시 설정을 별도로 검토하세요.
- 익명 경로의 IP별 제한은 현재 연결 IP(ALB 노드 IP)를 봅니다. ALB 뒤에서는 4.5절의 프록시 주의대로 ForwardedHeaders를 구성하거나 anon_ip_*를 조정하세요.

직접 HTTPS를 제공하려면 Kestrel에 HTTPS Endpoint와 개인키 포함 PFX 인증서를 설정합니다. 로컬 개발 인증서를 운영 인증서로 사용하지 마세요. 인증서는 [설정](#guide-section-3)의 HTTPS 예시를 사용하세요.

### 6.4 상태 확인과 알림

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
- anonymous의 ready/batchWorkerRunning/queueCount/activeRequests/waitingRequests/tenantsLoadedAt/enabledTenants/spool(익명 경로 전용 값. tenantsLoadedAt이 null이면 게임 목록을 한 번도 읽지 못해 익명 요청이 503입니다)

/readyz는 로그인 경로 기준입니다. 익명 경로 상태는 ops/status의 anonymous로 확인합니다.

상태 API에는 운영 토큰을 URL 쿼리가 아닌 헤더로 보내세요. 상태 값은 프로세스 재시작 시 초기화되거나 주기 표본일 수 있습니다. DB 실패 후 spool 보관이 가능하면 ready가 true일 수 있고 디스크 부족이 즉시 반영되지 않을 수도 있습니다.

권장 알림: 503 증가, 최근 저장 성공 중단, 스풀 적체 증가, corrupt/blocked 발생, 디스크 부족·inode 부족, 표본 시각 갱신 중단, detachedDbOperations 장기 지속, 배포 종료 지연. 외부 알림 연동은 수신 팀 작업입니다.

### 6.5 운영 로그와 스풀

운영 진단 로그는 logs/logserver.log이며 10MB마다 분리하고 백업 10개를 유지합니다. 로그 수준은 선택한 JSON의 Logging과 log4net.config 필터를 함께 적용합니다. 서버 ID·시각·오류 단계로 추적합니다.

```text
spool/
  .lock       프로세스 간 중복 소유 방지용 파일 잠금
  pending/
    *.tmp     기록 중 또는 미완료 파일
    *.ready   복구 대상
    *.done    DB 반영 후 정리 대상
  corrupt/    체크섬·형식 손상 격리
  blocked/    DB 데이터 오류 격리
  anonymous/  익명 경로 전용 스풀(.lock·pending·corrupt·blocked 같은 구조, game_event_log_anon으로 복구)
```

- 로그인 스풀은 anonymous 디렉터리를 훑지 않습니다. 파일을 다른 경로 디렉터리로 옮기면 읽기 검증(로그인 = 양수 user_id·anonId 없음, 익명 = user_id 0·anonId 있음)에서 corrupt로 격리되며 다른 테이블로 들어가지 않습니다. 기존 로그인 스풀 파일은 그대로 game_event_log로 복구됩니다.

- 파일 하나당 직렬화 data 목표 상한은 16MiB, 읽기 상한은 128MiB입니다.
- 파일/체크섬을 임의로 수정하거나 확장자를 일괄 변경하지 마세요.
- .lock 파일의 존재 자체가 실행 중임을 뜻하지는 않습니다. 활성 프로세스의 잠금을 우회하려고 파일을 삭제하지 마세요.
- 시작 및 주기 검사에서 정상 tmp를 ready로 승격하고 done을 정리합니다.
- ready는 DB 저장 후 완료 표시·삭제합니다.
- corrupt/blocked는 자동 삭제·자동 재처리하지 않습니다. 202를 받았던 데이터도 이후 격리되면 수동 확인이 필요합니다.
- 스풀 경로는 인스턴스마다 분리합니다. 여러 프로세스가 하나의 폴더를 동시에 복구하면 안 됩니다.

웹 테스트 도구의 운영 로그는 tools/LogTestClient/logs/testclient.log입니다. 서버·도구 모두 운영 로그에 JWT·비밀번호·payload 원문을 추가하지 않습니다.

Linux 디스크 여유는 실제 spool_dir/pending 파일시스템 기준으로 확인합니다. 마운트가 의도한 영속 볼륨인지까지 보증하지는 않으므로 findmnt와 df 결과를 확인합니다. 주기 표본이 오래되면 sampledAt도 살펴보세요. inode·권한·읽기 전용 상태로 별도 실패할 수 있습니다.

### 6.6 장애 대응·서버 교체

| 현상 | 우선 확인 |
|---|---|
| 시작 실패 | 선택한 설정 경로, DB 연결·권한, 스풀 권한, 포트 충돌, 인증서 |
| HTTPS endpoint / No server certificate | Docker 설정의 Https 항목과 인증서 연결. 로컬 HTTP 예시는 2.4절 참고 |
| Overriding address(es) / http://*:8080 | 기본 HTTP 포트와 Kestrel.Endpoints의 중복 설정 경고. 이미지에서 ASPNETCORE_HTTP_PORTS를 빈 값으로 지정하고 JSON으로 포트를 관리함. 경고가 보이면 Docker 이미지를 다시 빌드·재생성하고 Compose/실행 환경에 ASPNETCORE_URLS·ASPNETCORE_HTTP_PORTS·ASPNETCORE_HTTPS_PORTS가 별도로 지정됐는지 확인 |
| SetUnixFileMode 거절 / 파일 접근 실패 | 호스트 폴더 존재, USER_ID/GROUP_ID, 폴더 소유권과 Linux 파일시스템 여부 확인. 서버를 root로 바꾸거나 오류를 무시하지 않음 |
| Docker DB 연결 실패 | 연결한 JSON의 mysql.host·port. localhost는 서버 컨테이너 자신이며, 호스트 경유 시 MySQL 게시 포트 사용 |
| 401 / 403 | [인증 계약](#guide-section-4)의 키·클레임·앱 ID |
| 429 / server_busy | [제한값](#guide-section-3), 전송 속도·진행/대기 요청 수 |
| storage_unavailable | 최근 저장 성공, DB 오류, 파일 쓰기 오류, 작업 지연 |
| 수락했지만 DB 조회 안 됨 | 게임/시간/ID 필터, 스풀 pending·corrupt·blocked |
| 종료가 오래 걸림 | 진행 중 저장·파일 IO, 서비스 종료 유예, 격리 DB 작업 |

시작 실패는 파일·표준 오류에 기록하고 종료 코드 1을 반환합니다. 직접 배포 예제의 자동 재기동은 systemd가 담당합니다. Docker 예제는 restart: "no"라 자동 재기동하지 않으며 운영 시 별도 정책을 정해야 합니다. 오류 조사에는 시각·시간대·serverId·requestId/eventId·traceId·비밀값을 제거한 로그를 함께 기록하세요.

#### DB 장애

1. 로그, DB 연결·권한·용량, ops/status를 확인합니다.
2. spool 정책이면 새 로그가 파일에 보관되는지와 디스크 여유를 확인합니다.
3. DB 복구 후 주기 복구가 진행되고 pending이 줄어드는지 확인합니다.
4. eventId 대조로 반영을 확인합니다. 파일 개수 감소만으로 모든 데이터 정상 반영을 단정하지 않습니다.

#### 디스크 부족·파일 쓰기 실패

1. 신규 요청이 503을 받을 수 있음을 확인하고 운영 알림을 보냅니다.
2. 볼륨·마운트·권한·inode·읽기 전용 상태를 확인합니다.
3. 스풀을 삭제해 공간을 확보하지 마세요. 저장소 확장 또는 통제된 보존/이관을 수행합니다.
4. 장애 해소 후 ready/저장 성공/복구 진행을 다시 확인합니다.

#### corrupt / blocked

원본을 보존하고 원인을 먼저 해결합니다. blocked 파일은 DB 오류 원인을 해결한 후 서버를 정지하고 전체 스풀을 백업한 다음, 다른 파일과 겹치지 않는 고유한 .ready 이름으로 pending에 옮겨 재처리할 수 있습니다. 내용을 수정하면 data 체크섬도 재계산해야 하므로 직접 편집하지 않는 것을 원칙으로 합니다. corrupt 파일은 손상 원본을 보존하고 별도 분석해야 하며 무조건 ready로 바꾸지 않습니다. 복구 후 eventId별 DB 반영을 확인합니다.

#### 서버 교체·축소·롤백

1. ALB 등록 해제 등으로 새 트래픽을 줄이고 진행 중 요청을 정리합니다.
2. 정상 종료 신호를 보내고 프로세스가 실제 종료됐는지 확인합니다.
3. 종료 때 새로 생긴 스풀까지 포함해 **전체 스풀 디렉터리를 보존**합니다.
4. 가능하면 같은 영속 볼륨을 후속 인스턴스 하나에 연결해 동일 경로에서 복구합니다. 원본 인스턴스는 동시에 실행하지 않습니다.
5. 새 인스턴스에서 DB·스풀 복구·격리 파일을 확인한 뒤 이전 볼륨 폐기 여부를 결정합니다.
6. 롤백은 이전 바이너리가 현재 DB/스풀 형식과 호환되는지 먼저 확인합니다.

ASG 축소나 EC2 삭제 시 볼륨도 함께 삭제되면 스풀은 사라집니다. 볼륨 보존 설정과 수동/자동 복구 책임자를 정하세요. 서버 ID가 바뀌어도 기존 파일 안의 ID와 순번은 유지됩니다.

### 6.7 서비스 전 확인

- [ ] 담당자·앱 ID·JWT 발급 계약·이벤트 스키마 확정
- [ ] 전달본의 이전 비밀값 제거, 새 환경 비밀값 배치
- [ ] DB 계정 권한·TLS·기존 테이블 호환성 확인
- [ ] GameApiCore 마이그레이션(app_tenants.anonymous_log_enabled) 선배포, 익명 허용 게임 지정
- [ ] 익명 경로 IP 제한의 프록시 구성(ForwardedHeaders 또는 anon_ip_* 조정) 확인
- [ ] 실제 SDK의 HTTPS/인증/재전송 확인
- [ ] ALB 경로·보안 그룹·헬스체크 확인
- [ ] 영속 볼륨 마운트 및 인스턴스 삭제 시 보존 설정 확인
- [ ] 정상 요청의 수락 eventId와 DB 반영 대조
- [ ] DB 장애 → 스풀 저장 → DB 복구 → 재반영 확인
- [ ] 정상 종료·재시작·배포 교체 후 스풀 복구 확인
- [ ] corrupt/blocked·디스크 부족·저장 지연 알림 확인
- [ ] 예상 부하 및 장시간 실행 검증, 실제 전송량 확인
- [ ] 백업·보관 기간·복구 및 롤백 담당자 확정

회귀 테스트 통과와 운영 환경 검증은 별개입니다. Aurora 장애 전환, Linux/EBS 전원 장애, 볼륨 유실, 장시간 최대 부하는 대상 환경에서 확인해야 합니다. 로컬 부하 도구가 목표 속도를 달성하지 못한 결과를 서버 최대 성능으로 해석하지 마세요.

이 문서의 명령은 절차 예시이며 문서 정리 과정에서 운영 서버 설치·배포·장애 주입을 실행하지 않았습니다.
