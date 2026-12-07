// LogServerD 부하 발생기(docs/load-test-results.md). 목표 요청/초로 일정 시간 보내고 처리량·지연·응답 코드를 JSON 으로 남긴다.
// 로그인 경로(main)는 tokens.mjs 로 받은 tokens.json 이 필요하다. 주소는 LOG_BASE_URL(기본 http://127.0.0.1:18081).
//   node load.mjs <main|anon> <rate> <seconds> <eventsPerRequest> [maxInflight]
import { readFileSync, appendFileSync } from "node:fs";

const [mode, rateArg, secArg, eprArg, inflightArg] = process.argv.slice(2);
const rate = Number(rateArg), seconds = Number(secArg), epr = Number(eprArg), maxInflight = Number(inflightArg || 4000);
const BASE = process.env.LOG_BASE_URL || "http://127.0.0.1:18081";
const url = BASE + (mode === "anon" ? "/v1/logs/anonymous" : "/v1/logs");


const tokens = mode === "main" ? JSON.parse(readFileSync(new URL("./tokens.json", import.meta.url), "utf8")) : [];
const hex = () => crypto.randomUUID().replace(/-/g, "");
const anonIds = Array.from({ length: 1000 }, hex);
const runTag = `${mode}-${rate}-${Date.now().toString(36)}`;

function body(i) {
  const events = [];
  for (let e = 0; e < epr; e++) {
    events.push({
      eventId: hex(), type: "load_test", clientTime: new Date().toISOString().replace(/\.\d+Z$/, "Z"), sessionId: runTag,
      payload: { run: runTag, seq: i, idx: e, item_instance_id: "item-" + (i % 997), level: e, note: "x".repeat(120) }
    });
  }
  return mode === "anon"
    ? JSON.stringify({ requestId: hex(), appId: "test-game", anonId: anonIds[i % anonIds.length], events })
    : JSON.stringify({ requestId: hex(), appId: "test-game", events });
}

const lat = [];
const codes = {};
let sent = 0, done = 0, skipped = 0, inflight = 0, netErr = 0;

async function fire(i) {
  inflight++;
  const headers = { "Content-Type": "application/json" };
  if (mode === "main") headers.Authorization = "Bearer " + tokens[i % tokens.length];
  const t0 = performance.now();
  try {
    const r = await fetch(url, { method: "POST", headers, body: body(i) });
    await r.arrayBuffer();
    codes[r.status] = (codes[r.status] || 0) + 1;
    if (r.status === 202) lat.push(performance.now() - t0);
  } catch {
    netErr++;
  } finally {
    inflight--; done++;
  }
}

const start = performance.now();
const end = start + seconds * 1000;
let i = 0;
await new Promise(resolve => {
  const timer = setInterval(() => {
    const now = performance.now();
    const due = Math.floor(((Math.min(now, end) - start) / 1000) * rate);
    while (i < due) {
      if (inflight >= maxInflight) { skipped++; i++; continue; }
      fire(i++); sent++;
    }
    if (now >= end) { clearInterval(timer); resolve(); }
  }, 5);
});
const sendSeconds = (performance.now() - start) / 1000;
while (inflight > 0) await new Promise(r => setTimeout(r, 20));
const totalSeconds = (performance.now() - start) / 1000;

lat.sort((a, b) => a - b);
const pct = p => lat.length ? Math.round(lat[Math.min(lat.length - 1, Math.floor(lat.length * p))]) : null;
const ok = codes[202] || 0;
const result = {
  runTag, mode, targetRate: rate, seconds, eventsPerRequest: epr,
  sent, skipped, netErr, codes,
  acceptedReqPerSec: Math.round(ok / sendSeconds), acceptedEventsPerSec: Math.round(ok * epr / sendSeconds),
  p50: pct(0.5), p95: pct(0.95), p99: pct(0.99), max: lat.length ? Math.round(lat[lat.length - 1]) : null,
  drainSeconds: Math.round((totalSeconds - sendSeconds) * 10) / 10
};
console.log(JSON.stringify(result));
appendFileSync(new URL("./results.jsonl", import.meta.url), JSON.stringify(result) + "\n");
