// End-to-end tests for cli/memwatch.mjs against a sandbox MEMWATCH_DIR (never the real dir).
// Run: node test\test-cli.mjs
import fs from 'node:fs';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const CLI = path.resolve(HERE, '..', 'cli', 'memwatch.mjs');
const SANDBOX = path.join(HERE, 'sandbox');
const RES = path.join(SANDBOX, 'reservations');
const FIXTURE = JSON.parse(fs.readFileSync(path.join(HERE, 'status.sample.json'), 'utf8'));
const ENV = { ...process.env, MEMWATCH_DIR: SANDBOX };
let pass = 0, fail = 0;

function iso(ms) { return new Date(ms).toISOString(); }
function writeStatus(patch = {}, ageMs = 0) {
  const s = structuredClone(FIXTURE);
  Object.assign(s, patch);
  s.updated_unix_ms = Date.now() - ageMs;
  s.updated = iso(s.updated_unix_ms);
  fs.writeFileSync(path.join(SANDBOX, 'status.json'), JSON.stringify(s, null, 2));
}
function resFiles() { try { return fs.readdirSync(RES).filter((f) => f.endsWith('.json')); } catch { return []; } }
function writeRes(r) { fs.mkdirSync(RES, { recursive: true }); fs.writeFileSync(path.join(RES, `${r.id}.json`), JSON.stringify(r)); }
function reset() {
  fs.rmSync(SANDBOX, { recursive: true, force: true });
  fs.mkdirSync(RES, { recursive: true });
  writeStatus();
  // matches the fixture's "build api" 3000 MB reservation so budget math equals the fixture's
  writeRes({ id: 'r-20261222-172800-ab12', label: 'build api', mb: 3000, created: iso(Date.now()), expires: iso(Date.now() + 30 * 60e3) });
}

function mw(args, opts = {}) {
  const t0 = Date.now();
  const r = spawnSync(process.execPath, [CLI, ...args], { env: ENV, encoding: 'utf8', ...opts });
  return { code: r.status, out: r.stdout.trim(), err: r.stderr.trim(), ms: Date.now() - t0 };
}
function mwAsync(args) {
  const c = spawn(process.execPath, [CLI, ...args], { env: ENV });
  let o = '', e = '';
  c.stdout.on('data', (d) => (o += d)); c.stderr.on('data', (d) => (e += d));
  const pr = new Promise((resolve) => c.on('exit', (code) => resolve({ code, out: o.trim(), err: e.trim(), pid: c.pid })));
  pr.child = c;
  return pr;
}
function check(name, cond, r) {
  const show = r ? ` -> exit ${r.code}` : '';
  if (cond) { pass++; console.log(`PASS ${name}${show}`); }
  else { fail++; console.log(`FAIL ${name}${show}\n  stdout: ${r?.out}\n  stderr: ${r?.err}`); }
}
function show(r, n = 6) { if (r.out) console.log('     | ' + r.out.split('\n').slice(0, n).join('\n     | ')); if (r.err) console.log('     ! ' + r.err.split('\n').slice(0, 3).join('\n     ! ')); }
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };

reset();
let r;

r = mw(['help']); check('help', r.code === 0 && /memwatch run/.test(r.out), r);
r = mw(['status']); check('status human', r.code === 0 && /^HEALTHY/.test(r.out) && /room for 6/.test(r.out), r); show(r);
r = mw(['status', '--json']); { const j = JSON.parse(r.out); check('status --json budget math', j.tray === 'up' && j.reserved_mb === 3000 && j.available_for_new_work_mb === 4408 && j.room_for_agents === 6 && j.top_agents.length === 3 && j.top_agents[0].label === 'api/fix-auth', r); }
r = mw(['budget']); check('budget healthy exit 0', r.code === 0, r); show(r);
r = mw(['budget', '--json']); check('budget --json', r.code === 0 && JSON.parse(r.out).available_for_new_work_mb === 4408, r);
r = mw(['agents']); check('agents sorted, leak flag', r.code === 0 && /api\/fix-auth\s+LEAK\?/.test(r.out.split('\n')[0]), r); show(r);
r = mw(['agents', '--json']); { const a = JSON.parse(r.out).agents; check('agents --json sorted desc', a.every((x, i) => i === 0 || a[i - 1].mb >= x.mb), r); }

for (const [sz, exp] of [['3G', 0], ['3GB', 0], ['4408', 0], ['4409', 1], ['5G', 1], ['1.5GB', 0], ['1500M', 0]]) {
  r = mw(['can-run', sz]); check(`can-run ${sz} -> ${exp}`, r.code === exp, r);
}
show(mw(['can-run', '5G']));
r = mw(['can-run', 'lots']); check('can-run bad size -> 64', r.code === 64, r);

// reservations
r = mw(['reserve', '2G', '--label', 't1', '--ttl', '10m']); const id1 = r.out;
check('reserve 2G prints id', r.code === 0 && /^r-\d{8}-\d{6}-[0-9a-f]{4}$/.test(id1), r); show(r);
const f1 = JSON.parse(fs.readFileSync(path.join(RES, `${id1}.json`), 'utf8'));
check('reservation file per contract', f1.id === id1 && f1.mb === 2048 && f1.label === 't1' && Date.parse(f1.expires) - Date.parse(f1.created) === 600e3 && !('owner_pid' in f1));
check('no temp files left', fs.readdirSync(RES).every((f) => !f.endsWith('.tmp')));
r = mw(['can-run', '3G']); check('can-run 3G now refused (reserved counted from files)', r.code === 1, r); show(r);
r = mw(['reserve', '3G', '--label', 't2']); check('reserve over budget refused -> 1', r.code === 1, r); show(r);
r = mw(['reserve', '3G', '--label', 't2', '--force']); check('reserve --force -> 0', r.code === 0, r);
r = mw(['reservations']); check('reservations lists 3', r.code === 0 && r.out.split('\n').length === 4, r); show(r);
r = mw(['release', '--label', 't2']); check('release --label', r.code === 0 && /released/.test(r.out), r);
r = mw(['release', id1]); check('release <id>', r.code === 0, r);
r = mw(['release', id1]); check('release again -> 1', r.code === 1, r);
r = mw(['release', '..\\..\\CONTRACT']); check('release path traversal rejected -> 64', r.code === 64, r);
r = mw(['reserve', '1G']); check('reserve without --label -> 64', r.code === 64, r);
r = mw(['reserve', '1G', '--label', 'dead', '--owner-pid', '999999']); check('reserve dead owner -> 1', r.code === 1, r);

{ // owner pid liveness
  const holder = spawn(process.execPath, ['-e', 'setTimeout(()=>{},60000)']);
  r = mw(['reserve', '1G', '--label', 'owned', '--owner-pid', String(holder.pid)]);
  check('reserve with live owner', r.code === 0, r);
  const ownerId = r.out;
  check('owned counted', JSON.parse(mw(['budget', '--json']).out).reserved_mb === 3000 + 1024);
  const exited = once(holder, 'exit');
  holder.kill();
  await exited;
  r = mw(['budget', '--json']);
  check('dead owner not counted & file cleaned', JSON.parse(r.out).reserved_mb === 3000 && !resFiles().includes(`${ownerId}.json`), r);
}
writeRes({ id: 'r-old', label: 'expired', mb: 5000, created: iso(Date.now() - 3600e3), expires: iso(Date.now() - 1000) });
r = mw(['budget', '--json']); check('expired not counted & cleaned', JSON.parse(r.out).reserved_mb === 3000 && !fs.existsSync(path.join(RES, 'r-old.json')), r);

// tray-reported effective_mb (owner already using part of its reservation)
writeRes({ id: 'r-1', label: 'eff', mb: 3000, created: iso(Date.now()), expires: iso(Date.now() + 600e3) });
writeStatus({ reservations: [
  { id: 'r-20261222-172800-ab12', label: 'build api', mb: 3000, used_mb: 0, effective_mb: 3000, owner_pid: null, expires: iso(Date.now() + 1800e3) },
  { id: 'r-1', label: 'eff', mb: 3000, used_mb: 2500, effective_mb: 500, owner_pid: null, expires: iso(Date.now() + 600e3) }] });
r = mw(['budget', '--json']); check('status lists r-1 effective 500 of 3000 -> counts 500', JSON.parse(r.out).reserved_mb === 3500, r);
r = mw(['reservations']); check('reservations shows used/effective', r.code === 0 && /used 2\.4 GB, counts 500 MB/.test(r.out), r); show(r);
writeRes({ id: 'r-2', label: 'new', mb: 1000, created: iso(Date.now()), expires: iso(Date.now() + 600e3) });
r = mw(['budget', '--json']); check('file not yet in status counts full mb', JSON.parse(r.out).reserved_mb === 4500, r);
writeStatus({ reservations: [{ id: 'r-1', label: 'eff', mb: 3000, used_mb: 2500, effective_mb: 500 }] }, 60_000);
r = mw(['budget', '--json']); check('tray down -> full mb for all', JSON.parse(r.out).reserved_mb === 7000, r);
fs.rmSync(path.join(RES, 'r-1.json')); fs.rmSync(path.join(RES, 'r-2.json'));
writeStatus({ reservations: [{ id: 'r-1', mb: 3000, used_mb: 2500, effective_mb: 500 }] });
r = mw(['budget', '--json']); check('tray entry without active file not counted', JSON.parse(r.out).reserved_mb === 3000, r);

// levels
{
  const memory = { ...FIXTURE.memory, available_mb: 4600, used_pct: 81 };
  const budget = { ...FIXTURE.budget, reserved_mb: 0 };
  fs.rmSync(path.join(RES, 'r-20261222-172800-ab12.json'));
  writeStatus({ level: 'tight', memory, budget, level_reason: '80.55% physical RAM used' });
  r = mw(['budget', '--json']);
  const tight = JSON.parse(r.out);
  check('tight has 2708 MB and room for four agents -> 1', r.code === 1 && tight.available_for_new_work_mb === 2708 && tight.room_for_agents === 4, r);
  r = mw(['can-run', '2708']); check('can-run at the reserve floor -> 0', r.code === 0, r);
  r = mw(['can-run', '2709']); check('can-run past the reserve floor -> 1', r.code === 1, r);
  r = mw(['wait', '1G']); check('wait admits work when tight -> 0', r.code === 0, r);
  r = mw(['run', '1G', '--label', 'tight', '--', process.execPath, '-e', 'process.exit(7)']);
  check('run admits work when tight and propagates exit -> 7', r.code === 7, r);

  writeStatus({ level: 'critical', memory, budget, level_reason: 'sustained heavy paging to disk' });
  r = mw(['budget', '--json']);
  const critical = JSON.parse(r.out);
  check('paging critical publishes zero room and budget -> 2', r.code === 2 && critical.available_for_new_work_mb === 0 && critical.room_for_agents === 0, r);
  r = mw(['can-run', '100M']); check('can-run when critical -> 1', r.code === 1 && /critical/.test(r.out), r);
  r = mw(['wait', '100M', '--timeout', '1s']); check('wait times out when critical -> 1', r.code === 1, r);
  r = mw(['run', '100M', '--label', 'critical', '--wait', '1s', '--', process.execPath, '-e', 'process.exit(7)']);
  check('run times out when critical -> 75', r.code === 75, r);
  reset();
}
writeStatus({}, 60_000); r = mw(['budget', '--json']);
check('stale status -> budget 3, tray down, stderr warning', r.code === 3 && JSON.parse(r.out).tray === 'down' && /tray down/.test(r.err), r); show(r);
r = mw(['can-run', '100M']); check('can-run works on fallback (0/1)', r.code === 0 || r.code === 1, r); show(r);
r = mw(['status']); check('status works on fallback', r.code === 0 && /tray down/.test(r.out), r); show(r);
fs.rmSync(path.join(SANDBOX, 'status.json')); r = mw(['budget']); check('missing status -> 3', r.code === 3, r); show(r);
writeStatus();

// wait
r = mw(['wait', '5G', '--timeout', '2s', '--poll', '500ms']); check('wait timeout -> 1 (~2s)', r.code === 1 && r.ms >= 1900, r); show(r);
{
  const p = mwAsync(['wait', '5G', '--timeout', '20s', '--poll', '300ms']);
  await sleep(1200); fs.rmSync(path.join(RES, 'r-20261222-172800-ab12.json')); // frees 3000 MB -> 7408 free
  r = await p; check('wait returns 0 once room appears', r.code === 0, r); show(r);
}
reset();

// run
r = mw(['run', '1G', '--label', 'exit7', '--', process.execPath, '-e', 'process.exit(7)']); check('run propagates exit code 7', r.code === 7, r); show(r);
r = mw(['run', '1G', '--label', 'own', '--', 'node', '-e',
  `const fs=require('fs'),p=require('path');const d=${JSON.stringify(RES)};const f=fs.readdirSync(d).filter(x=>x.endsWith('.json')).map(x=>JSON.parse(fs.readFileSync(p.join(d,x)))).find(x=>x.label==='own');console.log(JSON.stringify({ok:f&&f.owner_pid===process.pid&&f.mb===1024,ttl_h:f&&(Date.parse(f.expires)-Date.parse(f.created))/3600e3}))`]);
check('run: reservation owner_pid == child pid, ttl 2h', r.code === 0 && JSON.parse(r.out).ok === true && JSON.parse(r.out).ttl_h === 2, r); show(r);
check('run: reservation released after exit', !resFiles().some((f) => JSON.parse(fs.readFileSync(path.join(RES, f))).label === 'own'));
const weird = ['a b', 'q"uote', '100%', '&|<>^', 'trail\\', '%PATH%', '!x!', 'a&echo INJECTED'];
r = mw(['run', '100M', '--label', 'args', '--', 'node', '-e', 'console.log(JSON.stringify(process.argv.slice(1)))', ...weird]);
check('run .exe: args round-trip exactly', r.code === 0 && JSON.stringify(JSON.parse(r.out)) === JSON.stringify(weird), r); show(r);
{ // .cmd shim in node_modules\.bin (double-escape path) — the way npm-installed tools look
  const bin = path.join(SANDBOX, 'node_modules', '.bin'); fs.mkdirSync(bin, { recursive: true });
  fs.writeFileSync(path.join(bin, 'argv.js'), 'console.log(JSON.stringify(process.argv.slice(2)))');
  fs.writeFileSync(path.join(bin, 'argv.cmd'), '@node "%~dp0argv.js" %*\r\n');
  const safe = ['a b', '100%', '&|<>^', 'a&echo INJECTED', '!x!'];
  r = mw(['run', '100M', '--label', 'shim', '--', path.join(bin, 'argv.cmd'), ...safe]);
  check('run .cmd shim: args round-trip, no injection', r.code === 0 && JSON.stringify(JSON.parse(r.out.split('\n')[0])) === JSON.stringify(safe) && !/^INJECTED/m.test(r.out), r); show(r);
}
r = mw(['run', '100M', '--label', 'npm', '--', 'npm', '--version']); check('run npm (.cmd on PATH, via shell:true)', r.code === 0 && /^\d+\.\d+/.test(r.out), r); show(r);
r = mw(['run', '100M', '--label', 'nf', '--', 'definitely-not-a-command-xyz']); check('run unknown command -> nonzero', r.code !== 0, r); show(r, 2);
r = mw(['run', '5G', '--label', 'big', '--wait', '1s', '--poll', '300ms', '--', 'node', '-e', 'console.log("SHOULD NOT RUN")']);
check('run no room -> 75, child not started', r.code === 75 && !/SHOULD NOT RUN/.test(r.out), r); show(r);
r = mw(['run', '1G', '--', 'node', '-v']); check('run without --label -> 64', r.code === 64, r);

{ // child killed externally -> wrapper releases and exits nonzero
  const p = mwAsync(['run', '1G', '--label', 'victim', '--', 'node', '-e', 'setTimeout(()=>{},60000)']);
  await sleep(1500);
  const f = resFiles().map((x) => JSON.parse(fs.readFileSync(path.join(RES, x)))).find((x) => x.label === 'victim');
  check('victim reservation exists', !!f);
  spawnSync('taskkill', ['/pid', String(f.owner_pid), '/F'], { stdio: 'ignore' });
  r = await p; check('child killed -> wrapper exits nonzero & released', r.code !== 0 && !resFiles().some((x) => x === `${f.id}.json`), r);
}
{ // wrapper killed hard -> reservation survives while child lives, inactive once child dies
  const p = mwAsync(['run', '1G', '--label', 'orphan', '--', 'node', '-e', 'setTimeout(()=>{},60000)']);
  await sleep(1500);
  const f = resFiles().map((x) => JSON.parse(fs.readFileSync(path.join(RES, x)))).find((x) => x.label === 'orphan');
  spawnSync('taskkill', ['/pid', String(p.child?.pid ?? 0), '/F'], { stdio: 'ignore' });
  await p;
  await sleep(300);
  // libuv puts children in a kill-on-close job object, so the child dies with the wrapper; either way
  // the reservation must stop counting once its owner (the child) is gone.
  const childAlive = alive(f.owner_pid);
  if (childAlive) check('wrapper killed: child alive, still reserved', JSON.parse(mw(['budget', '--json']).out).reserved_mb === 4024);
  else console.log('     (child died with wrapper: libuv kill-on-close job)');
  spawnSync('taskkill', ['/pid', String(f.owner_pid), '/F'], { stdio: 'ignore' }); await sleep(300);
  check('wrapper hard-killed: reservation inactive once child gone', JSON.parse(mw(['budget', '--json']).out).reserved_mb === 3000);
}
{ // two concurrent 3G runs with 4408 MB free: exactly one may run
  const args = (n) => ['run', '3G', '--label', `conc${n}`, '--wait', '2s', '--poll', '300ms', '--', 'node', '-e', 'setTimeout(()=>{},3500)'];
  const [a, b] = await Promise.all([mwAsync(args(1)), mwAsync(args(2))]);
  check(`concurrent runs: one 0, one 75 (got ${a.code},${b.code})`, [a.code, b.code].sort().join() === '0,75');
}

console.log(`\n${pass} passed, ${fail} failed`);
fs.rmSync(SANDBOX, { recursive: true, force: true });
process.exit(fail ? 1 : 0);
