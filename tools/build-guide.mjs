// Markdown 원본을 외부 리소스가 필요 없는 전달용 HTML로 변환합니다.
// 실행: node tools/build-guide.mjs [소스 루트] [출력 HTML 경로]
// 이 프로젝트 문서에서 사용하는 제목/표/목록/인용/코드/링크 문법을 지원합니다.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const root = path.resolve(process.argv[2] || path.join(path.dirname(fileURLToPath(import.meta.url)), '..'));
const output = path.resolve(process.argv[3] || path.join(root, 'docs/guide.html'));
const sources = [
  ['docs/guide.md', 'guide', '설치·개발·운영 절차']
];
const escape = s => s.replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const toc = [];
let blockCount = 0;

function inline(text, file) {
  const tokens = [];
  const token = html => { tokens.push(html); return `\u0000${tokens.length - 1}\u0000`; };
  // 코드 안의 기호는 Markdown으로 다시 해석하지 않습니다.
  text = text.replace(/`([^`]+)`/g, (_, value) => token(`<code>${escape(value)}</code>`));
  text = text.replace(/\[([^\]]+)\]\(([^\s)]+)\)/g, (_, label, href) => {
    if (/^#[a-zA-Z0-9-]+$/.test(href)) return token(`<a href="${href}">${escape(label)}</a>`);
    const dest = path.posix.normalize(path.posix.join(path.posix.dirname(file), href.split('#')[0]));
    const local = sources.find(s => s[0] === dest);
    if (local) return token(`<a href="#${local[1]}">${escape(label)}</a>`);
    if (/^https?:\/\//.test(href)) return token(`<a href="${escape(href)}" target="_blank" rel="noopener noreferrer">${escape(label)} ↗</a>`);
    // 원본 코드까지 HTML에 포함하지는 않습니다. 파일 경로를 명시합니다.
    return token(`${escape(label)} <span class="source-path">(소스: ${escape(dest)})</span>`);
  });
  text = escape(text).replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  return text.replace(/\u0000(\d+)\u0000/g, (_, n) => tokens[Number(n)]);
}

function codeBlock(code, lang) {
  const id = `code-${++blockCount}`;
  return `<div class="code-block"><div class="code-bar"><span>${escape(lang || 'text')}</span><button type="button" class="copy" data-code="${id}">복사</button></div><pre tabindex="0"><code id="${id}">${escape(code)}</code></pre></div>`;
}

function render(md, file, docId) {
  const lines = md.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').split('\n');
  const html = [];
  let heading = 0;
  const special = line => /^(#{1,6} |```|> |\s*[-*] |\s*\d+\. |\|)/.test(line);
  for (let i = 0; i < lines.length;) {
    const line = lines[i];
    if (!line.trim()) { i++; continue; }
    if (line.startsWith('```')) {
      const lang = line.slice(3).trim(); const code = []; i++;
      while (i < lines.length && !lines[i].startsWith('```')) code.push(lines[i++]);
      assert(i < lines.length, `닫히지 않은 코드 블록: ${file}`);
      i++; html.push(codeBlock(code.join('\n'), lang)); continue;
    }
    const title = /^(#{1,6}) (.+)$/.exec(line);
    if (title) {
      const level = title[1].length; const section = level === 2 ? /^(\d+)\./.exec(title[2]) : null;
      const id = heading++ === 0 ? docId : section ? `${docId}-section-${section[1]}` : `${docId}-h${heading}`;
      if (level <= 3) toc.push({level, id, text: title[2]});
      html.push(`<h${level} id="${id}">${inline(title[2], file)}</h${level}>`); i++; continue;
    }
    if (line.startsWith('|') && /^\|[\s:|-]+\|\s*$/.test(lines[i+1] || '')) {
      const cells = row => row.trim().replace(/^\||\|$/g, '').split(/(?<!\\)\|/).map(s => inline(s.trim().replace(/\\\|/g, '|'), file));
      const head = cells(line); i += 2; const rows = [];
      while (i < lines.length && lines[i].startsWith('|')) rows.push(cells(lines[i++]));
      html.push(`<div class="table-wrap" tabindex="0"><table><thead><tr>${head.map(c=>`<th scope="col">${c}</th>`).join('')}</tr></thead><tbody>${rows.map(row=>`<tr>${row.map(c=>`<td>${c}</td>`).join('')}</tr>`).join('')}</tbody></table></div>`); continue;
    }
    if (line.startsWith('> ')) {
      const quote=[]; while(i<lines.length && lines[i].startsWith('> ')) quote.push(inline(lines[i++].slice(2),file));
      html.push(`<blockquote>${quote.join('<br>')}</blockquote>`); continue;
    }
    const list = /^(\s*)([-*]|\d+\.) (.*)$/.exec(line);
    if (list) {
      const ordered = /\d/.test(list[2]); const items=[]; const start=ordered?` start="${parseInt(list[2])}"`:'';
      while(i<lines.length) {
        const item=/^\s*([-*]|\d+\.) (.*)$/.exec(lines[i]);
        if (!item || /\d/.test(item[1])!==ordered) break;
        const checked=/^\[([ xX])\] /.exec(item[2]);
        items.push(`<li${checked?' class="check-item"':''}>${checked?'<span aria-label="확인 항목">□</span> ':''}${inline(checked?item[2].slice(4):item[2],file)}</li>`); i++;
      }
      html.push(`<${ordered?'ol':'ul'}${start}>${items.join('')}</${ordered?'ol':'ul'}>`); continue;
    }
    const paragraph=[line]; i++;
    while(i<lines.length && lines[i].trim() && !special(lines[i])) paragraph.push(lines[i++]);
    html.push(`<p>${inline(paragraph.join('\n'),file).replace(/ {2}\n/g,'<br>')}</p>`);
  }
  return html.join('\n');
}

const content = sources.map(([file,id,label]) => {
  const source = fs.readFileSync(path.join(root,file), 'utf8');
  const body = file.endsWith('.sql') ? (toc.push({level:1,id,text:label}), `<h1 id="${id}">${label}</h1><p>Metabase SQL 질문에서 SELECT 하나씩 사용하세요. 변수는 Metabase에서 처리됩니다.</p>${codeBlock(source.trim(),'sql')}`) : render(source,file,id);
  return `<article aria-label="${label}"><div class="section-label">${label}</div>${body}</article>`;
}).join('\n');

const html = `<!doctype html>
<html lang="ko"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>LogServerD · 설치·개발·운영 절차</title>
<style>
:root{color-scheme:light;--ink:#1e293b;--muted:#52637b;--line:#dbe3ef;--accent:#175bc0}*{box-sizing:border-box}html{scroll-behavior:smooth;scroll-padding-top:30px}body{margin:0;background:#f5f7fb;color:var(--ink);font:16px/1.8 system-ui,-apple-system,'Segoe UI','Malgun Gothic',sans-serif}a{color:var(--accent);text-underline-offset:3px}button{font:inherit;cursor:pointer}button:focus-visible,a:focus-visible{outline:3px solid #ea9700;outline-offset:3px}.layout{display:grid;grid-template-columns:285px minmax(0,1fr);max-width:1600px;margin:auto}aside{position:sticky;top:0;height:100vh;overflow:auto;padding:26px 22px;border-right:1px solid var(--line);background:#fff}.brand{font-weight:800;font-size:23px;color:#163768}.tagline{color:var(--muted);font-size:13px;margin-bottom:20px}nav a{display:block;text-decoration:none;padding:5px 10px;border-radius:5px;font-size:13px;line-height:1.6}nav a:hover{background:#edf3fd}nav a.major{font-weight:750;margin-top:15px;color:#123b79}nav a.minor{padding-left:20px;color:var(--muted)}main{min-width:0;padding:40px clamp(20px,4vw,68px) 70px}.hero{padding:28px 32px;background:#133966;color:white;border-radius:14px;margin-bottom:28px}.hero h1{font-size:30px;margin:4px 0 12px;color:white;border:0}.hero p{margin:8px 0;color:#e0ebfb}.eyebrow{font-size:12px;letter-spacing:2px;color:#a9d1ff}.toolbar{display:flex;gap:10px;flex-wrap:wrap;margin-top:20px}.toolbar button,.toolbar a{background:#fff;color:#123b79;border:0;border-radius:6px;padding:7px 14px;font-size:14px;text-decoration:none}.notice{border-left:4px solid #3681d7;background:#eaf2ff;padding:14px 18px;margin:22px 0}article{background:white;border:1px solid var(--line);border-radius:12px;padding:clamp(18px,3vw,40px);margin:24px 0}.section-label{color:var(--accent);font-size:12px;font-weight:750;text-transform:uppercase;letter-spacing:1px}h1{font-size:27px;line-height:1.4;margin:12px 0 26px}h2{font-size:22px;border-bottom:1px solid var(--line);padding-bottom:10px;margin:40px 0 18px}h3{font-size:18px;margin-top:30px}p{overflow-wrap:anywhere}li{margin:6px 0;overflow-wrap:anywhere}strong{font-weight:750}code{font-family:Consolas,'Liberation Mono',monospace;font-size:.9em;background:#eef2f7;padding:2px 5px;border-radius:4px;overflow-wrap:anywhere}.code-block{margin:18px 0;border:1px solid #273e5c;border-radius:8px;overflow:hidden;background:#142337;color:#e3efff}.code-bar{display:flex;justify-content:space-between;align-items:center;background:#1c304a;padding:7px 13px;font-size:12px}.copy{font-size:12px;padding:3px 12px;border:1px solid #7691b4;background:transparent;color:#fff;border-radius:4px}pre{margin:0;padding:18px;overflow-x:auto;line-height:1.6;font-size:14px;tab-size:4}pre code{padding:0;background:none;border:0;color:inherit;white-space:pre;overflow-wrap:normal}.table-wrap{overflow-x:auto;margin:20px 0}table{border-collapse:collapse;width:100%;font-size:14px}th,td{text-align:left;vertical-align:top;padding:11px 13px;border:1px solid var(--line);min-width:100px;overflow-wrap:anywhere}th{background:#edf3fb;color:#203c62}tr:nth-child(even) td{background:#fafbfd}blockquote{margin:20px 0;padding:12px 18px;border-left:4px solid #83a7d5;background:#f0f5fc}.source-path{font-size:13px;color:var(--muted)}.check-item{list-style:none}.check-item span{color:#56779d}footer{color:var(--muted);font-size:13px}.status{font-size:13px;min-height:24px}#menu{display:none}
@media(max-width:850px){.layout{display:block}aside{position:relative;height:auto;border-right:0;border-bottom:1px solid var(--line)}nav{display:none;max-height:55vh;overflow:auto}nav.open{display:block}#menu{display:block;padding:6px 16px;border:1px solid var(--line);border-radius:6px;background:white}main{padding:20px 12px}.hero{padding:24px}h1,.hero h1{font-size:25px}article{padding:20px 16px}th,td{padding:9px}}
@media print{body{background:white;font-size:10pt}.layout{display:block}aside,.toolbar,.copy,.status{display:none}main{padding:0}.hero{background:white;color:black;padding:0}.hero h1,.hero p,.eyebrow{color:black}article{border:0;padding:0;break-before:page}h1,h2,h3{break-after:avoid}.code-block{background:#f6f6f6;color:black;border-color:#ccc;break-inside:avoid}.code-bar{background:#eee;color:black}pre,pre code{white-space:pre-wrap;overflow-wrap:anywhere}.table-wrap{overflow:visible}table{font-size:9pt}a{color:inherit}html{scroll-behavior:auto}}
@media(prefers-reduced-motion:reduce){html{scroll-behavior:auto}}
</style></head><body><div class="layout"><aside><div class="brand">LogServerD</div><div class="tagline">설치 · 개발 · 운영</div><button id="menu" aria-expanded="false" aria-controls="toc">목차 열기 / 닫기</button><nav id="toc" aria-label="문서 목차">${toc.map(h=>`<a class="${h.level<=2?'major':'minor'}" href="#${h.id}">${escape(h.text)}</a>`).join('')}</nav></aside><main><header class="hero"><div class="eyebrow">LOGSERVERD GUIDE</div><h1>설치·개발·운영 절차</h1><p>C# 로그 서버의 설정부터 연동, 배포, 장애 대응까지.</p><p>단일 HTML · 오프라인 열람 · Markdown 원본 기반</p><div class="toolbar"><a href="#guide-section-2">설치·실행</a><a href="#guide-section-4">클라이언트 연동</a><a href="#guide-section-5">테스트·조회</a><a href="#guide-section-6">배포·운영</a><button id="print" type="button">인쇄 / PDF 저장</button></div></header><div class="notice">Ubuntu 실행을 기본으로 설명하며 Windows 명령은 별도 참고로 제공합니다. 필요한 절은 왼쪽 목차에서 바로 찾을 수 있습니다. 본문과 SQL 예제는 오프라인으로 읽을 수 있고, 외부 공식 자료 링크는 인터넷 연결이 필요합니다.</div><div id="status" class="status" role="status" aria-live="polite"></div>${content}<footer>통합 원본: docs/guide.md. 수정 후 node tools/build-guide.mjs로 다시 생성하세요. 실제 설정 파일·토큰·운영 데이터는 포함하지 않습니다.</footer></main></div>
<script>
document.getElementById('print').addEventListener('click',()=>window.print());
document.getElementById('menu').addEventListener('click',function(){const open=document.getElementById('toc').classList.toggle('open');this.setAttribute('aria-expanded',String(open));});
document.querySelectorAll('.copy').forEach(button=>button.addEventListener('click',async()=>{
const code=document.getElementById(button.dataset.code);let success=false;
try{if(navigator.clipboard){await navigator.clipboard.writeText(code.textContent);success=true;}}catch{}
if(!success){const area=document.createElement('textarea');area.value=code.textContent;area.style.position='fixed';area.style.opacity='0';document.body.appendChild(area);area.select();try{success=document.execCommand('copy');}catch{}area.remove();button.focus();}
document.getElementById('status').textContent=success?'코드를 복사했습니다. 실제 환경에 맞는 경로와 값을 확인한 뒤 사용하세요.':'자동 복사가 제한되었습니다. 코드 내용을 직접 선택하여 복사하세요.';
if(!success){const range=document.createRange();range.selectNodeContents(code);const selection=window.getSelection();selection.removeAllRanges();selection.addRange(range);}
button.textContent=success?'복사됨':'직접 복사';setTimeout(()=>button.textContent='복사',1800);
}));
</script></body></html>`;

// 생성물의 목차 링크와 코드 개수를 검사해 깨진 전달본을 방지합니다.
const ids = [...html.matchAll(/\bid="([^"]+)"/g)].map(m=>m[1]);
assert.equal(new Set(ids).size, ids.length, '중복 HTML ID');
for(const match of html.matchAll(/href="#([^"]+)"/g)) assert(ids.includes(match[1]), `없는 문서 앵커: ${match[1]}`);
assert(!/<(?:script|link|img)[^>]+(?:src|href)="https?:/i.test(html), '외부 리소스 의존');
assert(!html.includes('\u0000'), '미처리 Markdown 토큰');
fs.mkdirSync(path.dirname(output),{recursive:true});
fs.writeFileSync(output,html,'utf8');
console.log(`HTML 생성 완료: ${output} (${sources.length}개 문서, 코드 ${blockCount}개, 목차 ${toc.length}개)`);
