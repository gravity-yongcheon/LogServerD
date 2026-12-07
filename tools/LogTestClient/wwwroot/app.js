'use strict';
const $ = id => document.getElementById(id);
let last = null, controller = null;
let examples = [];
const id = () => crypto.randomUUID().replaceAll('-', '');
function message(text, error = false) { $('message').textContent = text; $('message').className = error ? 'error' : ''; }
function busy(value) {
  for (const x of ['send', 'generate', 'mint']) $(x).disabled = value;
  $('resend').disabled = value || !last; $('cancel').disabled = !value;
}
function generate() {
  const count = Number($('count').value), app_id = Number($('game').value);
  if (!Number.isInteger(count) || count < 1 || count > 100 || !Number.isInteger(app_id) || app_id < 1 || app_id > 2147483647) { message('앱 ID는 1~2147483647 정수, 이벤트 수는 1~100으로 입력하세요.', true); return; }
  if (!examples.length) { message('로그 예제를 불러오는 중입니다.', true); return; }
  const sessionId = id(), runId = id(), selected = examples.find(x => x.key === $('example').value);
  $('body').value = JSON.stringify({ requestId: id(), app_id, events: Array.from({length: count}, (_, i) => {
    const example = selected || examples[i % examples.length];
    const eventId = id();
    const payload = {...example.payload, is_test: true, test_run_id: runId};
    if (example.eventType === 'item_purchase') payload.transaction_id = 'test-order-' + eventId;
    return { eventId, type: selected ? $('eventType').value : example.eventType, clientTime: new Date().toISOString(), sessionId, payload };
  }) }, null, 2);
  message('새 요청 ID와 이벤트 ID를 생성했습니다.');
}
async function post(path, body, signal) {
  const r = await fetch(path, {method: 'POST', headers: {'Content-Type': 'application/json', 'X-Log-Test-Client': '1'}, body: JSON.stringify(body), signal});
  const data = await r.json(); if (!r.ok) throw new Error(data.error || `도구 오류 ${r.status}`); return data;
}
async function send(replay) {
  // 마지막 요청은 토큰을 제외한 별도 스냅샷으로 보관한다. 토큰 갱신 후에도 같은 이벤트를 보낼 수 있다.
  const request = replay ? {...last} : {target: $('target').value.trim(), body: $('body').value, gzip: $('gzip').checked};
  if (!request) return;
  last = {...request}; request.token = $('singleAuth').value === 'missing' ? '' : $('singleAuth').value === 'invalid' ? 'invalid.jwt.token' : $('token').value.trim().replace(/^Bearer\s+/i, '');
  busy(true); controller = new AbortController(); message('응답을 기다리는 중입니다…');
  try {
    const result = await post('/api/send', request, controller.signal);
    $('status').textContent = result.status ?? '통신 오류'; $('elapsed').textContent = `${result.elapsedMs.toFixed(1)} ms`;
    $('size').textContent = `${result.originalBytes} → ${result.sentBytes} B`; $('retry').textContent = result.retryAfter || '—';
    $('response').textContent = result.error || result.responseBody || '(응답 본문 없음)';
    if (result.truncated) $('response').textContent += '\n[표시 길이 제한으로 잘림]';
    message(result.status === 202 ? '수락됐습니다. DB 또는 실패 파일을 확인하세요.' : (result.error || `HTTP ${result.status} 응답을 확인하세요.`), result.status !== 202);
    let requestId = '(JSON 해석 불가)'; try { requestId = JSON.parse(request.body).requestId || '(없음)'; } catch {}
    const row = document.createElement('tr');
    for (const value of [new Date().toLocaleTimeString(), requestId, `${replay ? '재전송' : '전송'}${request.gzip ? ' / gzip' : ''}`, result.status ?? '오류', result.elapsedMs.toFixed(1)]) { const cell = document.createElement('td'); cell.textContent = value; row.append(cell); }
    $('history').prepend(row); while ($('history').children.length > 20) $('history').lastChild.remove();
  } catch (e) { message(e.name === 'AbortError' ? '응답 대기를 취소했습니다. 서버 처리는 계속될 수 있습니다. 재전송 시 같은 ID가 유지됩니다.' : e.message, true); }
  finally { controller = null; busy(false); }
}
$('generate').onclick = generate; $('send').onclick = () => send(false); $('resend').onclick = () => send(true); $('cancel').onclick = () => controller?.abort();
$('mint').onclick = async () => {
  try {
    const r = await post('/api/dev-token', {userId: $('user').value, app_id: Number($('game').value)});
    $('token').value = r.token; $('issuer').value = r.issuer; $('audience').value = r.audience;
    $('keyMessage').textContent = `발급 완료 · 만료 ${new Date(r.expires * 1000).toLocaleString()}. 로그 서버와 동일한 JSON 설정으로 서명했습니다.`;
  } catch(e) { $('keyMessage').textContent = e.message; }
};
fetch('/api/settings').then(async r => { const data = await r.json(); if (!r.ok) throw new Error(data.error); return data; }).then(r => { $('target').value = r.target; $('issuer').value = r.issuer; $('audience').value = r.audience; }).catch(() => message('도구 설정을 읽지 못했습니다.', true));
fetch('/api/examples').then(r => { if (!r.ok) throw new Error(); return r.json(); }).then(data => {
  examples = data;
  for (const target of ['example', 'loadExample']) {
    for (const x of [{key: 'mixed', name: '전체 혼합'}, ...examples]) { const option = document.createElement('option'); option.value = x.key; option.textContent = x.name; $(target).append(option); }
  }
  $('example').value = 'stage_clear'; $('eventType').value = 'stage_clear'; generate();
}).catch(() => message('예제 로딩 실패', true));
$('example').onchange = () => { const x = examples.find(x => x.key === $('example').value); $('eventType').value = x?.eventType || '혼합 자동 선택'; $('eventType').disabled = !x; generate(); };
function tab(load) {
  document.querySelectorAll('.singlePanel').forEach(x => x.hidden = load); $('loadPanel').hidden = !load;
  $('singleTab').classList.toggle('primary', !load); $('loadTab').classList.toggle('primary', load);
  $('singleTab').setAttribute('aria-pressed', String(!load)); $('loadTab').setAttribute('aria-pressed', String(load));
}
$('singleTab').onclick = () => tab(false); $('loadTab').onclick = () => tab(true);
let loadStarting = false;
let loadSettings = null;
$('loadStart').disabled = true;
fetch('/api/load/settings').then(async response => {
  if (!response.ok) throw new Error('부하 설정을 읽지 못했습니다.');
  const settings = await response.json();
  const fields = {Users: 'loadUsers', Rate: 'loadRate', Concurrency: 'loadConcurrency', DurationSeconds: 'loadDuration', MaxRequests: 'loadMax', EventsPerRequest: 'loadEvents', StopAfterErrors: 'loadErrors', DrainSeconds: 'loadDrain'};
  for (const [name, id] of Object.entries(fields)) {
    const range = settings.inputs[name];
    $(id).min = range.min; $(id).max = range.max; $(id).value = range.default;
    $(id).title = `허용 범위: ${range.min}~${range.max}`;
  }
  loadSettings = settings;
  $('loadLimitNote').textContent = `최대 요청 수 × 이벤트 수는 ${settings.maxTotalEvents.toLocaleString('ko-KR')} 이하입니다. 429도 오류에 포함합니다. 사용자별 속도 제한을 고려해 사용자 수를 설정하세요.`;
  updateLoadPlan();
  loadStatus();
}).catch(e => { $('loadMessage').textContent = e.message; });
// 사용자 수는 속도의 배수가 아니다. 전송 엔진과 같은 전체 요청 기준으로 명목상 예상량을 표시한다.
function updateLoadPlan() {
  if (!loadSettings) return false;
  const ids = ['loadUsers', 'loadRate', 'loadConcurrency', 'loadDuration', 'loadMax', 'loadEvents', 'loadErrors', 'loadDrain'];
  const valid = ids.every(id => $(id).validity.valid && Number.isInteger(Number($(id).value)) && Number($(id).value) > 0);
  if (!valid) {
    for (const id of ['loadPlanRequests', 'loadPlanEvents', 'loadPlanUserRate', 'loadPlanUsers', 'loadPlanRate', 'loadPlanTarget']) $(id).textContent = '—';
    $('loadPlanFormula').textContent = '입력 범위를 확인하세요. 고급 설정의 값도 검사합니다.';
    $('loadPlanWarning').textContent = '';
    return false;
  }
  const users = Number($('loadUsers').value), rate = Number($('loadRate').value), seconds = Number($('loadDuration').value);
  const max = Number($('loadMax').value), events = Number($('loadEvents').value);
  const requests = Math.min(rate * seconds, max);
  const fmt = value => value.toLocaleString('ko-KR', {maximumFractionDigits: 3});
  $('loadPlanRate').textContent = fmt(rate * events) + '개/초';
  $('loadPlanTarget').textContent = fmt(rate * events * seconds) + '개';
  $('loadPlanRequests').textContent = fmt(requests) + '건';
  $('loadPlanEvents').textContent = fmt(requests * events) + '개';
  $('loadPlanUserRate').textContent = fmt(rate / users);
  $('loadPlanUsers').textContent = fmt(Math.min(users, requests)) + '개 이하';
  $('loadPlanFormula').textContent = `${fmt(rate)}요청/초 × 요청당 ${fmt(events)}개 = 초당 ${fmt(rate * events)}개 · ${fmt(seconds)}초 동안 총 ${fmt(rate * events * seconds)}개 목표`;
  const warnings = [];
  if (max < rate * seconds) warnings.push(`조기 종료 가능: 전체 요청 수 제한이 ${fmt(max)}건이라 목표 속도로 전송하면 약 ${fmt(max / rate)}초에 도달합니다. 요청 수 제한을 반영하면 ${fmt(requests * events)}개입니다. 고급 설정의 전체 요청 수 제한을 확인하세요.`);
  if (users > requests) warnings.push('요청 수보다 사용자 ID가 많아 모든 사용자가 전송에 참여하지 못합니다.');
  if (max * events > loadSettings.maxTotalEvents) warnings.push(`실행 불가: 최대 요청 수 × 요청당 이벤트 수는 ${loadSettings.maxTotalEvents.toLocaleString('ko-KR')} 이하여야 합니다.`);
  if ($('loadAuth').value !== 'valid') warnings.push('인증 실패 테스트입니다. 정상 서버에서는 로그가 저장되지 않고 오류 한도로 조기 종료될 수 있습니다.');
  $('loadPlanWarning').textContent = warnings.join(' ');
  return max * events <= loadSettings.maxTotalEvents;
}
document.querySelectorAll('#loadPanel input, #loadPanel select').forEach(input => input.addEventListener('input', updateLoadPlan));
updateLoadPlan();
async function loadStatus() {
  try {
    const response = await fetch('/api/load/status'); if (!response.ok) throw new Error(); const s = await response.json();
    $('loadStart').disabled = !loadSettings || loadStarting || s.phase === 'running' || s.phase === 'draining'; $('loadStop').disabled = s.phase !== 'running';
    $('loadCounts').textContent = `${s.completed} / ${s.accepted}`; $('loadActual').textContent = s.actualRate.toFixed(1);
    $('loadSentRate').textContent = `${s.sentRate.toFixed(1)} / ${s.options?.rate ?? '—'}`;
    $('loadLatency').textContent = `${s.p95Ms.toFixed(1)} / ${s.p99Ms.toFixed(1)}`; $('loadActive').textContent = `${s.active} / ${s.skipped}`;
    $('loadResultWarning').textContent = [s.skipped > 0 ? `동시 요청 상한으로 ${s.skipped.toLocaleString('ko-KR')}회 전송하지 못했습니다.` : '', s.schedulerSkipped > 0 ? `발생기 지연이 보충 구간을 넘어 ${s.schedulerSkipped.toLocaleString('ko-KR')}회 전송하지 못했습니다.` : ''].filter(Boolean).join(' ');
    $('loadSummary').textContent = `실행 ID: ${s.runId || '—'}\n상태: ${{idle: '대기', running: '전송 중', draining: '종료 중 · 응답 대기', finished: '종료'}[s.phase] || s.phase}\n종료 사유: ${s.reason || '—'}\n경과: ${s.seconds.toFixed(1)}초 · 수락 이벤트: ${s.acceptedEvents}개 · 평균 지연: ${s.averageMs.toFixed(1)} ms\n응답별 요청 수: ${Object.entries(s.statuses).map(([code, count]) => `${({transport_error: '통신 오류', timeout: 'HTTP 시간 초과', drain_timeout: '종료 대기 초과', shutdown_cancelled: '도구 종료 취소'}[code] || 'HTTP ' + code)}: ${count}`).join(' / ') || '없음'}`;
  } catch { $('loadMessage').textContent = '상태 조회 실패. 작업이 중지됐다는 뜻은 아닙니다. 연결 후 다시 확인하세요.'; }
}
$('loadStart').onclick = async () => {
  if (!updateLoadPlan()) { $('loadAdvanced').open = true; $('loadMessage').textContent = '전송 목표 미리 보기와 고급 설정의 입력 범위를 확인하세요.'; return; }
  if (!$('loadConfirm').checked) { $('loadMessage').textContent = '테스트 대상과 데이터 저장 영향을 먼저 확인하세요.'; return; }
  loadStarting = true; $('loadStart').disabled = true;
  try {
    const r = await post('/api/load/start', {target: $('target').value.trim(), app_id: Number($('loadGame').value), users: Number($('loadUsers').value), rate: Number($('loadRate').value), concurrency: Number($('loadConcurrency').value), durationSeconds: Number($('loadDuration').value), maxRequests: Number($('loadMax').value), eventsPerRequest: Number($('loadEvents').value), example: $('loadExample').value, gzip: $('loadGzip').checked, auth: $('loadAuth').value, stopAfterErrors: Number($('loadErrors').value), drainSeconds: Number($('loadDrain').value)});
    $('loadMessage').textContent = `실행 시작: ${r.runId}`;
  } catch(e) { $('loadMessage').textContent = e.message; }
  finally { loadStarting = false; await loadStatus(); }
};
$('loadStop').onclick = async () => { try { await post('/api/load/stop', {}); $('loadMessage').textContent = '중지 요청을 보냈습니다. 남은 요청을 정리합니다.'; await loadStatus(); } catch(e) { $('loadMessage').textContent = e.message; } };
$('loadDownload').onclick = async () => {
  try { const r = await fetch('/api/load/report.html'); if (!r.ok) throw new Error('결과 다운로드 실패'); const blob = await r.blob(), url = URL.createObjectURL(blob); const a = document.createElement('a'); a.href = url; a.download = 'log-load-report.html'; a.click(); setTimeout(() => URL.revokeObjectURL(url), 1000); } catch(e) { $('loadMessage').textContent = e.message; }
};
async function pollLoad() { await loadStatus(); setTimeout(pollLoad, 1000); } pollLoad();
