# 빌드 환경과 실행 환경을 분리하고 실제 설정/로그/스풀은 이미지에 포함하지 않습니다.
# 프로젝트 루트에서 Compose로 빌드합니다. 빌드에 포함할 파일은 .dockerignore로 제한합니다.
# 1단계: SDK로 소스를 컴파일합니다. 이 단계의 SDK/소스는 최종 실행 이미지에 복사하지 않습니다.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# 프로젝트 파일을 먼저 복사하여 의존성이 같으면 패키지 복원 캐시를 재사용합니다.
COPY src/LogServerD/LogServerD.csproj src/LogServerD/
RUN dotnet restore src/LogServerD/LogServerD.csproj
# 서버 소스와 log4net 설정을 복사한 뒤 Release 실행 파일을 /out에 만듭니다.
COPY src/LogServerD/ src/LogServerD/
COPY log4net.config ./log4net.config
# 런타임은 아래 실행 이미지가 제공하므로 자체 포함 배포와 OS 전용 실행 파일은 만들지 않습니다.
RUN dotnet publish src/LogServerD/LogServerD.csproj -c Release --no-restore --self-contained false -o /out /p:UseAppHost=false

# 2단계: ASP.NET Core 런타임과 게시 결과만으로 실제 서버를 실행합니다.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# 기본 이미지의 HTTP 8080 설정을 비워 JSON의 Kestrel.Endpoints만 사용합니다.
# 기본 포트와 명시적 엔드포인트가 중복되어 발생하는 Overriding address(es) 경고를 방지합니다.
ENV ASPNETCORE_HTTP_PORTS=""
# 생존 검사에 사용하는 curl만 추가합니다.
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
# 상대 경로 운영 로그는 /data/logs에 기록합니다. Compose가 이 로그 폴더를 호스트에 연결합니다.
WORKDIR /data
COPY --from=build /out/ /app/
# 기본 이미지가 제공하는 일반 사용자로 실행합니다. 마운트된 스풀/로그 폴더의 쓰기 권한이 필요합니다.
USER $APP_UID
# 사용 포트를 알리는 메타데이터입니다. 호스트 포트 연결은 Compose의 ports에서 설정합니다.
EXPOSE 8093
# 정상 종료 신호입니다. 저장 정리가 끝나기 전 강제 종료하면 미처리 데이터가 유실될 수 있습니다.
STOPSIGNAL SIGTERM
# /healthz는 생존 확인용이며 DB 저장 성공을 보장하지 않습니다. 준비 상태는 /readyz로 확인합니다.
# 60초 시작 유예, 30초 간격, 검사당 3초 제한, 연속 3회 실패 시 unhealthy로 표시합니다.
# unhealthy 표시 자체로 컨테이너를 재시작하지는 않습니다.
HEALTHCHECK --interval=30s --timeout=3s --start-period=60s --retries=3 \
    CMD curl --fail --silent --show-error http://127.0.0.1:8093/healthz || exit 1
# 호스트의 기존 appsettings.json을 Compose로 아래 경로에 읽기 전용 마운트합니다.
# JSON의 spool_dir=./spool은 설정 파일 기준 /config/spool로 해석됩니다.
# exec 형식으로 실행해 dotnet 프로세스가 종료 신호를 직접 받도록 합니다.
ENTRYPOINT ["dotnet", "/app/LogServerD.dll", "--config", "/config/appsettings.json"]
