# load-bench — LogServerD 부하 측정 스크립트

결과와 해석은 [docs/load-test-results.md](../../docs/load-test-results.md). 로컬 개발 전용이다(외부 공개 금지).

1. 로그인 경로용 유저 토큰을 받는다(게임 API 로그인, 기본 600명): `node tokens.mjs http://127.0.0.1:8080 600`
   - 로그인 경로는 유저당 초당 5요청(`rate_per_second`) 제한이 있다. 목표 요청/초 ÷ 유저 수가 5 미만이어야 429 없이 잰다.
2. 측정 대상 LogServerD 를 Release 로 띄운다. 익명 경로를 한 PC 에서 재려면 측정용 설정에서 `anon_ip_rate_per_second`·`anon_ip_burst` 를 크게 푼다(부하기 IP 가 하나다).
3. 단계별로 돈다: `.\run.ps1 -Steps main:200:30:10,main:500:30:10,anon:500:30:10`
   - 단계 표기: `모드(main|anon):목표 요청/초:초:요청당 이벤트`
   - 결과는 `results.jsonl`(부하기 쪽)·`server.jsonl`(서버 CPU·메모리)에 쌓인다.
4. 202 로 받은 건수와 DB 적재 건수를 대조한다 — 이벤트의 `session_id` 가 실행 태그(`runTag`)다.

`tokens.json`·`results.jsonl`·`server.jsonl`·`out-*.txt` 는 실행 산출물이라 남기지 않는다(토큰이 들어 있다).
