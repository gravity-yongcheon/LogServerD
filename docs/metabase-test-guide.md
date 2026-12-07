# Metabase 테스트 로그 조회

웹 도구의 예제는 기존 `game_event_log` 스키마를 그대로 사용합니다. 테이블·뷰 생성이나 Metabase 서버 변경은 하지 않습니다.

## 공통 필드

- `event_type`: `auth_success`, `login`, `item_acquire`, `item_enhance`, `item_delete`, `mail_receive`, `stage_clear`
- `payload.is_test`: `true`. 표본 데이터이며 실제 계정 인증·아이템 변경·메일 수령을 실행하지 않습니다.
- `payload.test_run_id`: 단건 본문 생성 시 생성한 GUID 또는 부하 실행 결과의 `runId`
- 아이템: `item_id`, `item_name`, `quantity`; 강화: `level_before`, `level_after`, `result`
- 메일: `mail_id`, `reward_item_id`, `reward_quantity`, `result`

모든 예제는 설명용 고정 값을 사용합니다. 혼합 배치는 예제 목록 순서로 반복하며 실제 게임 상태 변화의 정합성을 시뮬레이션하지 않습니다. JWT 없이/잘못된 JWT로 보내 거절된 요청은 DB 로그에 남지 않습니다. `auth_success`는 인증 성공 상황을 표현하는 로그 예제일 뿐입니다.

## 질문과 대시보드 만들기

1. Metabase에서 실제 로그 MySQL DB(기본 `game_logs`)를 읽기 전용 계정으로 연결합니다.
2. [SQL 예제](metabase-test-queries.sql)의 SELECT를 하나씩 네이티브 SQL 질문으로 저장합니다.
3. `app_id`는 숫자, `run_id`와 `from_utc`·`to_utc`는 기본 텍스트 변수로 설정합니다. 시간은 UTC `YYYY-MM-DD HH:mm:ss`로 입력합니다. 쿼리의 변수에 따옴표를 추가하지 않습니다.
4. 부하 결과의 실행 ID를 `run_id`에 입력합니다. 시작/종료 시각에 여유를 둔 조회 범위를 넣습니다.
5. 실행 요약은 숫자/표, 이벤트별 수량은 막대, 분당 이벤트는 선 그래프, 아이템·메일은 표로 구성합니다.

[Metabase SQL 변수 안내](https://www.metabase.com/docs/latest/questions/native-editor/basic-sql-parameters), [MySQL JSON 추출 안내](https://dev.mysql.com/doc/refman/8.4/en/json-search-functions.html)를 참고하세요. 파라미터 문법은 Metabase에서 처리하므로 SQL 파일을 MySQL CLI에 그대로 실행할 수는 없습니다.

## 결과 해석

202는 DB 저장 또는 스풀 보관입니다. 스풀이 모두 복구되기 전에는 DB 집계가 적을 수 있습니다. 다운로드한 결과 JSON에는 요청 ID·사용자 ID·이벤트 ID·HTTP 상태·지연 시간이 있고 JWT/비밀키/응답 본문은 없습니다. 202 요청의 이벤트 ID가 DB에 있는지 대조해야 누락 여부를 확정할 수 있습니다. 집계 숫자가 같다는 것만으로 ID별 무누락을 보장하지 않습니다.

타임아웃·중지 요청도 DB에는 저장될 수 있습니다. 중복은 허용하므로 `stored_rows`와 `unique_events`를 구분합니다. `received_at`은 원래 수신 시각으로 스풀 복구 완료 시각이 아닙니다. 예제의 아이템 수량 합계는 실제 재화 회계로 사용하지 않습니다.

앱 ID와 시간 범위는 필수로 좁혀 조회하세요. JSON 실행 ID 검색에는 전용 인덱스가 없으며 53주 함수 파티션이 날짜 조건만으로 자동 제외된다고 가정하지 않습니다. 부하 측정 중 무거운 대시보드 조회는 측정에 영향을 줄 수 있습니다. 테스트 데이터 자동 삭제·Metabase 질문/대시보드 자동 등록은 포함하지 않습니다.
