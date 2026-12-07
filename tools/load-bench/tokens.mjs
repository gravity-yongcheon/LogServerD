// 로그인 경로 부하용 유저 토큰 N개를 게임 API(로컬 Docker :8080)로 발급받아 tokens.json 에 둔다.
import { writeFileSync } from "node:fs";

const API = process.argv[2] || "http://127.0.0.1:8080";
const N = Number(process.argv[3] || 600);
const run = Date.now().toString(36);
const tokens = [];

for (let i = 0; i < N; i++) {
  const r = await fetch(`${API}/api/test-game/auth/login`, {
    method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ providerId: `lsd-load-${run}-${i}`, deviceSecret: `lsd-load-secret-${run}-${i}-xxxxxxxxxxxxxxxx` })
  });
  if (r.status !== 200) throw new Error(`login ${i} -> ${r.status} ${await r.text()}`);
  tokens.push((await r.json()).data.token);
}

writeFileSync(new URL("./tokens.json", import.meta.url), JSON.stringify(tokens));
console.log(`tokens: ${tokens.length}`);
