-- Metabase MySQL 네이티브 SQL 질문에 쿼리를 하나씩 복사합니다. 전체 파일을 한 질문에 실행하지 않습니다.
-- 기본 변수: app_id=숫자, run_id=텍스트, from_utc/to_utc=텍스트(YYYY-MM-DD HH:mm:ss, UTC).
-- test_run_id는 웹 부하 테스트 결과의 runId, 단건 예제는 payload.test_run_id 값입니다.
-- 범위의 시작은 포함, 끝은 제외합니다. 아래 쿼리는 SELECT만 수행합니다.

-- 1. 실행 요약: DB 반영된 이벤트/요청 수. 중복 행은 별도로 집계합니다.
SELECT COUNT(*) AS stored_rows,
       COUNT(DISTINCT event_id) AS unique_events,
       COUNT(*) - COUNT(DISTINCT event_id) AS duplicate_rows,
       COUNT(DISTINCT request_id) AS request_count,
       COUNT(DISTINCT user_id) AS user_count,
       MIN(received_at) AS first_received_utc, MAX(received_at) AS last_received_utc
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}};

-- 2. 이벤트 종류별 수량: 막대 그래프로 표시합니다.
SELECT event_type, COUNT(*) AS stored_rows, COUNT(DISTINCT event_id) AS unique_events
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}}
GROUP BY event_type ORDER BY unique_events DESC;

-- 3. 수신 시각 기준 분당 고유 이벤트 수: 복구 시각이 아닌 원래 received_at 기준입니다.
SELECT DATE_FORMAT(received_at, '%Y-%m-%d %H:%i:00') AS minute_utc,
       COUNT(DISTINCT event_id) AS unique_events
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}}
GROUP BY minute_utc ORDER BY minute_utc;

-- 4. 아이템 획득/강화/삭제 상세: 해당 이벤트에 없는 필드는 NULL입니다.
SELECT received_at, user_id, event_type, event_id,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.item_id')) AS item_id,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.item_name')) AS item_name,
       CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.quantity')) AS SIGNED) AS quantity,
       CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.level_before')) AS SIGNED) AS level_before,
       CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.level_after')) AS SIGNED) AS level_after,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) AS result,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reason')) AS reason
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}}
  AND event_type IN ('item_acquire', 'item_enhance', 'item_delete')
ORDER BY received_at, id LIMIT 1000;

-- 5. 메일 수령 상세
SELECT received_at, user_id, event_id,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.mail_id')) AS mail_id,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reward_item_id')) AS reward_item_id,
       CAST(JSON_UNQUOTE(JSON_EXTRACT(payload, '$.reward_quantity')) AS SIGNED) AS reward_quantity,
       JSON_UNQUOTE(JSON_EXTRACT(payload, '$.result')) AS result
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}}
  AND event_type = 'mail_receive'
ORDER BY received_at, id LIMIT 1000;

-- 6. 서버 실행 ID별 분포: 재시작 시 server_id가 달라집니다.
SELECT server_id, COUNT(*) AS stored_rows, COUNT(DISTINCT event_id) AS unique_events
FROM game_event_log
WHERE app_id = {{app_id}}
  AND received_at >= {{from_utc}} AND received_at < {{to_utc}}
  AND JSON_UNQUOTE(JSON_EXTRACT(payload, '$.test_run_id')) = {{run_id}}
GROUP BY server_id ORDER BY stored_rows DESC;
