// Generates a synthetic, realistic day of MemWatch history for digest tests.
// Usage: node test\make-history.mjs [outDir] [date]   (default: test\digest-sandbox, 2026-12-21)
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const outDir = path.resolve(process.argv[2] ?? path.join(HERE, 'digest-sandbox'));
const date = process.argv[3] ?? '2026-12-21';
let seed = 42; const rnd = () => ((seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648);

const TOTAL = 23650;
const POOL = [
  ['shop/coordinator', 'claude'], ['shop/feat-checkout', 'claude'], ['api/fix-auth', 'codex'],
  ['shop/docs-pass', 'claude'], ['api/perf-cache', 'claude'], ['web/redesign', 'codex'], ['infra/terraform', 'claude'],
  ['api/migrations', 'claude'], ['web/e2e', 'codex'], ['shop/i18n', 'claude'],
];
const agentsAt = (h) => (h < 9.5 ? 2 : h < 11 ? 4 : h < 13 ? 5 : h < 14 ? 6 : h < 15.5 ? 8 : h < 16.5 ? 9 : h < 18 ? 6 : h < 20 ? 3 : 1);
const lines = ['time,used_pct,available_mb,commit_pct,hard_faults,paging,level,agents,agent_mb,wsl_mb,reserved_mb,top,agent_detail'];
for (let m = 8 * 60 + 30; m <= 22 * 60; m++) {
  const h = m / 60;
  if (h >= 12.0 && h < 12.66) continue; // laptop asleep over lunch: gap in samples
  const n = agentsAt(h);
  const detail = POOL.slice(0, n).map(([label, kind], i) => {
    let mb = 520 + i * 35 + Math.round(rnd() * 120);
    if (label === 'api/fix-auth' && h > 14.5 && h < 16.2) mb += Math.round((h - 14.5) * 60 * 18); // slow leak
    return [label, kind, mb];
  });
  const agentMb = detail.reduce((s, d) => s + d[2], 0);
  const docker = h >= 13 && h < 17.5 ? 2400 + Math.round(rnd() * 400) : 0;
  const chrome = 1300 + Math.round(rnd() * 500) + (h > 15 && h < 16 ? 600 : 0);
  const orca = 900 + n * 110;
  const base = 7800 + Math.round(rnd() * 300);
  const build = h > 15.2 && h < 15.9 ? 2200 : 0; // a parallel next build
  const used = base + agentMb + docker + chrome + orca + build;
  const avail = Math.max(300, TOTAL - used);
  const paging = avail < 2000 ? 'heavy' : avail < 3500 ? 'light' : 'none';
  // Each history row models one minute of activity, so heavy paging here is sustained.
  const level = avail * 100 >= TOTAL * 20 ? 'healthy' : avail * 100 < TOTAL * 8 || paging === 'heavy' ? 'critical' : 'tight';
  const faults = paging === 'heavy' ? 2500 + Math.round(rnd() * 2000) : paging === 'light' ? 600 : Math.round(rnd() * 80);
  const top = [['Agents', agentMb], ['Orca', orca], ['Chrome', chrome], ['WSL/Docker', docker], ['node (build)', build], ['Desktop compositor', 1280]]
    .filter((x) => x[1] > 0).sort((a, b) => b[1] - a[1]).slice(0, 5).map(([k, v]) => `${k}=${v}`).join(';');
  const t = `${date}T${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}:00`;
  lines.push([t, Math.round((100 * (TOTAL - avail)) / TOTAL), avail, (40 + (used / TOTAL) * 30).toFixed(1), faults, paging, level, n, agentMb, docker,
    build ? 2048 : 0, top, detail.map((d) => d.join('|')).join(';')].join(','));
}
fs.mkdirSync(path.join(outDir, 'history'), { recursive: true });
fs.writeFileSync(path.join(outDir, 'history', `${date}.csv`), lines.join('\r\n') + '\r\n');
fs.copyFileSync(path.join(HERE, 'status.sample.json'), path.join(outDir, 'status.json'));
console.log(`${lines.length - 1} rows -> ${path.join(outDir, 'history', `${date}.csv`)}`);
