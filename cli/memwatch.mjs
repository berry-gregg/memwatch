#!/usr/bin/env node
// memwatch — agent-facing CLI for MemWatch (data contract: ../docs/CONTRACT.md, schema memwatch/1).
// Zero dependencies, Node >= 18 (tested on 22). Reads DIR\status.json written by MemWatchTray.exe,
// manages DIR\reservations\*.json, and admission-controls heavy commands (`memwatch run`).
//
// Exit codes: see `memwatch help`. Usage errors exit 64. `run` exits 75 when no room appeared in time,
// 127 when the command could not be started, otherwise the child's own exit code.
//
// Windows command resolution for `run`: the command is looked up on PATH using PATHEXT. If it resolves
// to a .exe/.com it is spawned directly (shell:false, args passed verbatim, no shell involved). Only
// when it is NOT found as an .exe (e.g. npm/npx/pnpm/yarn are .cmd shims, or it is a cmd builtin) do we
// spawn with shell:true — and then every token is escaped for cmd.exe first (the cross-spawn scheme:
// CRT-quote, then caret-escape all cmd metacharacters), so arguments cannot inject extra commands.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const DIR = process.env.MEMWATCH_DIR ? path.resolve(process.env.MEMWATCH_DIR) : path.resolve(SCRIPT_DIR, '..');
const STATUS_FILE = path.join(DIR, 'status.json');
const RES_DIR = path.join(DIR, 'reservations');
const LOCK_FILE = path.join(RES_DIR, '.lock');
const STALE_MS = 15_000;
const CRITICAL_FREE_PERCENT = 8;
const HEALTHY_FREE_PERCENT = 20;
const BYTES_PER_MB = 1048576;
const FALLBACK_AGENT_AVG_MB = 650;
const LEVELS = ['healthy', 'tight', 'critical'];
const IS_WIN = process.platform === 'win32';

class UsageError extends Error {}

// ---------------------------------------------------------------- small utils
const sleepSync = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const num = (v, d = 0) => (typeof v === 'number' && Number.isFinite(v) ? v : d);
const out = (s) => process.stdout.write(s + '\n');
const err = (s) => process.stderr.write(s + '\n');

function gb(mb) {
  mb = Math.round(num(mb));
  return Math.abs(mb) >= 1024 ? `${(mb / 1024).toFixed(1)} GB` : `${mb} MB`;
}

function isoLocal(d = new Date()) {
  const p = (n, w = 2) => String(Math.trunc(Math.abs(n))).padStart(w, '0');
  const off = -d.getTimezoneOffset();
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}` +
    `.${p(d.getMilliseconds(), 3)}${off >= 0 ? '+' : '-'}${p(off / 60)}:${p(off % 60)}`;
}

function parseSize(s) {
  const m = /^\s*(\d+(?:\.\d+)?)\s*(k|kb|kib|m|mb|mib|g|gb|gib|t|tb|tib)?\s*$/i.exec(String(s ?? ''));
  if (!m) throw new UsageError(`bad size "${s}" (examples: 3G, 3GB, 1500M, 1500 = MB)`);
  const mult = { k: 1 / 1024, m: 1, g: 1024, t: 1024 * 1024 }[(m[2] || 'm')[0].toLowerCase()];
  const mb = Math.ceil(parseFloat(m[1]) * mult);
  if (!(mb > 0)) throw new UsageError(`size must be > 0 (got "${s}")`);
  return mb;
}

function parseDuration(s, name) {
  const m = /^\s*(\d+(?:\.\d+)?)\s*(ms|s|m|h|d)?\s*$/i.exec(String(s ?? ''));
  if (!m) throw new UsageError(`bad duration for --${name}: "${s}" (examples: 90s, 30m, 2h; bare number = seconds)`);
  const mult = { ms: 1, s: 1000, m: 60_000, h: 3_600_000, d: 86_400_000 }[(m[2] || 's').toLowerCase()];
  return Math.round(parseFloat(m[1]) * mult);
}

function pidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

function tryUnlink(p) { try { fs.unlinkSync(p); return true; } catch { return false; } }

function readJson(p, tries = 4) {
  for (let i = 0; i < tries; i++) {
    try {
      return JSON.parse(fs.readFileSync(p, 'utf8').replace(/^\uFEFF/, ''));
    } catch (e) {
      if (e.code === 'ENOENT') return null;
      if (i < tries - 1) sleepSync(40); // file being replaced / partial read: retry briefly
    }
  }
  return null;
}

function writeFileAtomic(p, data) {
  const tmp = `${p}.${process.pid}.${crypto.randomBytes(3).toString('hex')}.tmp`;
  fs.writeFileSync(tmp, data);
  for (let i = 0; ; i++) {
    try { fs.renameSync(tmp, p); return; } catch (e) {
      if (i >= 10 || !['EPERM', 'EBUSY', 'EACCES'].includes(e.code)) { tryUnlink(tmp); throw e; }
      sleepSync(30); // AV scanners / indexers can hold the target briefly on Windows
    }
  }
}

// ---------------------------------------------------------------- args
const VALUED = new Set(['label', 'ttl', 'owner-pid', 'timeout', 'poll', 'wait']);
const BOOL = new Set(['json', 'force', 'help', 'quiet']);

function parseArgs(argv, { stopAfterPositionals = Infinity } = {}) {
  const pos = []; const flags = {}; let rest = null;
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--') { rest = argv.slice(i + 1); break; }
    if (pos.length >= stopAfterPositionals && !a.startsWith('-')) { rest = argv.slice(i); break; }
    if (a.startsWith('--') && a.length > 2) {
      const eq = a.indexOf('=');
      const k = eq > 0 ? a.slice(2, eq) : a.slice(2);
      if (BOOL.has(k)) { flags[k] = true; continue; }
      if (!VALUED.has(k)) throw new UsageError(`unknown option --${k}`);
      const v = eq > 0 ? a.slice(eq + 1) : argv[++i];
      if (v === undefined) throw new UsageError(`--${k} needs a value`);
      flags[k] = v;
    } else if (a === '-h') flags.help = true;
    else pos.push(a);
  }
  return { pos, flags, rest };
}

// ---------------------------------------------------------------- state
let warnedDown = false;

function deriveLevel(available, total) {
  if (available * 100 < total * CRITICAL_FREE_PERCENT) return 'critical';
  return available * 100 < total * HEALTHY_FREE_PERCENT ? 'tight' : 'healthy';
}

function reserveFloorMb(totalMb) {
  return Math.ceil(totalMb * CRITICAL_FREE_PERCENT / 100);
}

function readReservations({ clean = true } = {}) {
  let names;
  try { names = fs.readdirSync(RES_DIR); } catch { return []; }
  const now = Date.now(); const active = [];
  for (const n of names) {
    if (!/\.json$/i.test(n)) continue;
    const p = path.join(RES_DIR, n);
    const r = readJson(p, 2);
    if (!r || typeof r !== 'object' || !(num(r.mb) > 0)) continue; // malformed: ignore, leave for a human
    const exp = Date.parse(r.expires);
    const ownerOk = r.owner_pid == null || pidAlive(Number(r.owner_pid));
    if (Number.isFinite(exp) && exp > now && ownerOk) active.push({ ...r, mb: Math.round(r.mb), _file: p });
    else if (clean) tryUnlink(p); // stale (expired or owner gone): same cleanup the tray does
  }
  return active.sort((a, b) => String(a.created).localeCompare(String(b.created)));
}

function getState({ warn = true } = {}) {
  const st = readJson(STATUS_FILE);
  const now = Date.now();
  let down = null;
  if (!st || typeof st !== 'object') down = 'status.json missing or unreadable';
  else if (typeof st.updated_unix_ms !== 'number') down = 'status.json has no updated_unix_ms';
  else if (now - st.updated_unix_ms > STALE_MS) down = `status.json is ${Math.round((now - st.updated_unix_ms) / 1000)}s old`;

  // Reserved memory: active files (file-based expiry/owner checks). When the tray is fresh and already lists a
  // reservation, count its effective_mb (= mb minus what the owner's process tree already uses, so running jobs
  // aren't counted twice); files the tray hasn't seen yet, or any file while the tray is down, count the full mb.
  const trayRes = new Map();
  if (!down && Array.isArray(st.reservations)) for (const t of st.reservations) if (t && t.id) trayRes.set(String(t.id), t);
  const reservations = readReservations().map((r) => {
    const t = trayRes.get(String(r.id));
    if (t && typeof t.effective_mb === 'number' && Number.isFinite(t.effective_mb)) {
      return { ...r, used_mb: num(t.used_mb, null), effective_mb: Math.max(0, Math.min(r.mb, Math.round(t.effective_mb))) };
    }
    return { ...r, used_mb: null, effective_mb: r.mb };
  });
  const reserved = reservations.reduce((s, r) => s + r.effective_mb, 0);
  const s = { tray: down ? 'down' : 'up', tray_reason: down, reservations };

  if (!down) {
    const mem = st.memory || {}; const b = st.budget || {}; const pr = st.pressure || {};
    s.updated = st.updated ?? null;
    s.age_s = Math.max(0, Math.round((now - st.updated_unix_ms) / 100) / 10);
    s.available_mb = Math.round(num(mem.available_mb));
    s.total_mb = Math.round(num(mem.total_mb, os.totalmem() / 1048576));
    s.used_pct = num(mem.used_pct, null);
    s.commit_pct = num(mem.commit_pct, null);
    s.floor = Math.round(num(b.reserve_floor_mb, reserveFloorMb(s.total_mb)));
    s.agent_avg = Math.max(1, Math.round(num(b.agent_avg_mb, FALLBACK_AGENT_AVG_MB)));
    s.level = LEVELS.includes(st.level) ? st.level : deriveLevel(s.available_mb, s.total_mb);
    s.level_reason = st.level_reason ?? null;
    s.paging = pr.paging ?? null;
    s.hard_faults_per_sec = num(pr.hard_faults_per_sec, null);
    s.tray_reserved_mb = num(b.reserved_mb, null);
    s.agents = Array.isArray(st.agents) ? st.agents : [];
    s.leaks = Array.isArray(st.leaks) ? st.leaks : [];
    s.recommendation = st.recommendation ?? null;
  } else {
    if (warn && !warnedDown) { warnedDown = true; err(`memwatch: warning: tray down (${down}); using os.freemem() fallback`); }
    const available = os.freemem();
    const total = os.totalmem();
    s.available_mb = Math.floor(available / BYTES_PER_MB);
    s.total_mb = Math.floor(total / BYTES_PER_MB);
    s.used_pct = Math.round(100 * (1 - available / total));
    s.commit_pct = null;
    s.floor = reserveFloorMb(total / BYTES_PER_MB);
    s.agent_avg = FALLBACK_AGENT_AVG_MB;
    s.level = deriveLevel(available, total);
    s.level_reason = `${gb(s.available_mb)} available (fallback, tray down)`;
    s.paging = null; s.hard_faults_per_sec = null; s.agents = []; s.leaks = []; s.recommendation = null;
  }
  s.reserved_mb = reserved; // recomputed from files: fresher than the tray's (<=2 s stale) number
  s.available_for_new_work_mb = s.level === 'critical' ? 0 : Math.max(0, Math.floor(s.available_mb - s.floor - reserved));
  s.room_for_agents = Math.floor(s.available_for_new_work_mb / s.agent_avg);
  return s;
}

function budgetJson(s) {
  return {
    tray: s.tray, ...(s.tray_reason ? { tray_reason: s.tray_reason } : {}),
    level: s.level, level_reason: s.level_reason,
    available_mb: s.available_mb, reserve_floor_mb: s.floor, reserved_mb: s.reserved_mb,
    available_for_new_work_mb: s.available_for_new_work_mb, agent_avg_mb: s.agent_avg,
    room_for_agents: s.room_for_agents,
  };
}

function fits(s, mb) {
  if (s.level === 'critical') return { ok: false, reason: `level is critical (${s.level_reason || gb(s.available_mb) + ' available'})` };
  if (mb > s.available_for_new_work_mb) {
    return { ok: false, reason: `needs ${gb(mb)}, only ${gb(s.available_for_new_work_mb)} free for new work ` +
      `(${gb(s.available_mb)} available - ${gb(s.floor)} floor - ${gb(s.reserved_mb)} reserved)` };
  }
  return { ok: true, reason: `fits: ${gb(mb)} <= ${gb(s.available_for_new_work_mb)} free for new work (level ${s.level})` };
}

function agentRows(s) {
  const leakPids = new Set(s.leaks.map((l) => l.pid));
  const leakLabels = new Set(s.leaks.map((l) => l.label).filter(Boolean));
  return s.agents
    .map((a) => ({
      label: a.label ?? null, kind: a.kind ?? 'other', host: a.host ?? 'Other', pid: a.pid ?? null,
      mb: Math.round(num(a.mb)), mcp_mb: num(a.mcp_mb, null), processes: num(a.processes, null),
      growth_mb_per_min: num(a.growth_mb_per_min, 0), age_min: num(a.age_min, null),
      leak_suspect: !!a.leak_suspect || leakPids.has(a.pid) || (a.label != null && leakLabels.has(a.label)),
    }))
    .sort((a, b) => b.mb - a.mb);
}

// ---------------------------------------------------------------- reservations / lock
function withLock(fn) {
  fs.mkdirSync(RES_DIR, { recursive: true });
  const deadline = Date.now() + 10_000;
  for (;;) {
    try {
      const fd = fs.openSync(LOCK_FILE, 'wx');
      fs.writeSync(fd, String(process.pid)); fs.closeSync(fd);
      break;
    } catch (e) {
      if (e.code !== 'EEXIST') throw e;
      try {
        const age = Date.now() - fs.statSync(LOCK_FILE).mtimeMs;
        const holder = parseInt(fs.readFileSync(LOCK_FILE, 'utf8'), 10);
        if (age > 15_000 || (age > 500 && holder > 0 && !pidAlive(holder))) { tryUnlink(LOCK_FILE); continue; }
      } catch { /* lock vanished between calls: retry */ }
      if (Date.now() > deadline) { tryUnlink(LOCK_FILE); continue; } // break a wedged lock
      sleepSync(50);
    }
  }
  try { return fn(); } finally { tryUnlink(LOCK_FILE); }
}

function newId(d = new Date()) {
  const p = (n) => String(n).padStart(2, '0');
  return `r-${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}-` +
    crypto.randomBytes(2).toString('hex');
}

function writeReservation({ label, mb, ttlMs, ownerPid }) {
  fs.mkdirSync(RES_DIR, { recursive: true });
  const now = new Date();
  const r = { id: newId(now), label, mb, created: isoLocal(now), expires: isoLocal(new Date(now.getTime() + ttlMs)) };
  if (ownerPid) r.owner_pid = ownerPid;
  const file = path.join(RES_DIR, `${r.id}.json`);
  writeFileAtomic(file, JSON.stringify(r, null, 2));
  return { r, file };
}

// ---------------------------------------------------------------- Windows spawning
const META = /([()\][%!^"`<>&|;, *?])/g;
function escapeCmdArg(arg, doubleEscape) {
  arg = String(arg);
  arg = arg.replace(/(?=(\\+?)?)\1"/g, '$1$1\\"'); // CRT rules: backslashes before a quote are doubled
  arg = arg.replace(/(?=(\\+?)?)\1$/, '$1$1');      // ...and trailing backslashes (they precede our closing quote)
  arg = `"${arg}"`.replace(META, '^$1');
  if (doubleEscape) arg = arg.replace(META, '^$1'); // node_modules\.bin shims re-parse %*
  return arg;
}

function resolveOnPath(cmd) {
  const exts = (process.env.PATHEXT || '.COM;.EXE;.BAT;.CMD').split(';').filter(Boolean).map((e) => e.toLowerCase());
  const isFile = (p) => { try { return fs.statSync(p).isFile(); } catch { return false; } };
  const cands = (base) => {
    const ext = path.extname(base).toLowerCase();
    return exts.includes(ext) ? [base] : exts.map((e) => base + e);
  };
  if (/[\\/]/.test(cmd) || path.isAbsolute(cmd)) return cands(path.resolve(cmd)).find(isFile) ?? null;
  for (const d of (process.env.PATH || '').split(';')) {
    const dir = d.trim().replace(/^"(.*)"$/, '$1');
    if (!dir) continue;
    const hit = cands(path.join(dir, cmd)).find(isFile);
    if (hit) return hit;
  }
  return null;
}

function spawnCommand(cmd, args, env) {
  const opts = { stdio: 'inherit', env };
  if (!IS_WIN) return { child: spawn(cmd, args, { ...opts, shell: false }), how: 'direct' };
  const resolved = resolveOnPath(cmd);
  if (resolved && /\.(exe|com)$/i.test(resolved)) return { child: spawn(resolved, args, { ...opts, shell: false }), how: 'direct' };
  // Not an .exe: .cmd/.bat shim or a cmd builtin -> needs cmd.exe. Escape every token ourselves.
  const target = resolved || cmd;
  const dbl = /node_modules[\\/]\.bin[\\/][^\\/]+\.cmd$/i.test(target);
  const line = [target.replace(META, '^$1'), ...args.map((a) => escapeCmdArg(a, dbl))].join(' ');
  return { child: spawn(line, [], { ...opts, shell: true }), how: 'cmd.exe' };
}

function killTree(pid) {
  if (!pid) return;
  if (IS_WIN) spawnSync('taskkill', ['/pid', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
  else { try { process.kill(pid, 'SIGTERM'); } catch { /* gone */ } }
}

// ---------------------------------------------------------------- commands
function cmdStatus(a) {
  const s = getState();
  const agents = agentRows(s);
  if (a.flags.json) {
    out(JSON.stringify({
      ...budgetJson(s), updated: s.updated ?? null, age_s: s.age_s ?? null,
      memory: { total_mb: s.total_mb, available_mb: s.available_mb, used_pct: s.used_pct, commit_pct: s.commit_pct },
      paging: s.paging, hard_faults_per_sec: s.hard_faults_per_sec,
      agents_count: agents.length, top_agents: agents.slice(0, 3), leaks: s.leaks,
      recommendation: s.recommendation,
      reservations: s.reservations.map(({ _file, ...r }) => r),
    }, null, 2));
    return 0;
  }
  const paging = s.paging ? `, paging ${s.paging}` : '';
  out(`${s.level.toUpperCase()}: ${gb(s.available_mb)} available of ${gb(s.total_mb)} (${s.used_pct ?? '?'}% used${paging})${s.tray === 'down' ? ' [tray down]' : ''}`);
  out(`budget: ${gb(s.available_for_new_work_mb)} for new work, room for ${s.room_for_agents} agent(s) ` +
    `(floor ${gb(s.floor)}, reserved ${gb(s.reserved_mb)} in ${s.reservations.length}, ~${gb(s.agent_avg)}/agent)`);
  if (agents.length) out(`agents (${agents.length}): ` + agents.slice(0, 3).map((x) => `${x.label ?? x.kind} ${gb(x.mb)}${x.leak_suspect ? ' LEAK?' : ''}`).join(', '));
  if (s.leaks.length) out(`leaks: ` + s.leaks.slice(0, 3).map((l) => `${l.name}${l.label ? ` (${l.label})` : ''} ${gb(l.mb)} +${num(l.growth_mb_per_min)}MB/min`).join(', '));
  if (s.recommendation?.title) out(`recommend: ${s.recommendation.title}${s.recommendation.detail ? ` — ${s.recommendation.detail}` : ''}`);
  return 0;
}

function cmdBudget(a) {
  const s = getState();
  if (a.flags.json) out(JSON.stringify(budgetJson(s), null, 2));
  else out(`${s.level}: ${gb(s.available_for_new_work_mb)} for new work, room for ${s.room_for_agents} agent(s) ` +
    `(${gb(s.available_mb)} avail - ${gb(s.floor)} floor - ${gb(s.reserved_mb)} reserved)${s.tray === 'down' ? ' [tray down]' : ''}`);
  if (s.tray === 'down') return 3;
  return { healthy: 0, tight: 1, critical: 2 }[s.level];
}

function cmdAgents(a) {
  const s = getState();
  const rows = agentRows(s);
  if (a.flags.json) { out(JSON.stringify({ tray: s.tray, agent_avg_mb: s.agent_avg, agents: rows }, null, 2)); return 0; }
  if (!rows.length) { out(s.tray === 'down' ? 'no agent data (tray down)' : 'no agents running'); return 0; }
  for (const r of rows.slice(0, 15)) {
    const g = r.growth_mb_per_min;
    out(`${gb(r.mb).padStart(8)}  ${(g >= 0 ? '+' : '') + g.toFixed(1)}MB/min`.padEnd(22) +
      `${r.kind.padEnd(7)} ${String(r.host).padEnd(9)} ${r.label ?? `pid ${r.pid}`}${r.leak_suspect ? '  LEAK?' : ''}`);
  }
  if (rows.length > 15) out(`... +${rows.length - 15} more (use --json)`);
  return 0;
}

function cmdCanRun(a) {
  if (!a.pos[0]) throw new UsageError('usage: memwatch can-run <size>');
  const mb = parseSize(a.pos[0]);
  const s = getState();
  const f = fits(s, mb);
  if (a.flags.json) out(JSON.stringify({ fits: f.ok, size_mb: mb, reason: f.reason, ...budgetJson(s) }, null, 2));
  else out(`${f.ok ? 'yes' : 'no'}: ${f.reason}`);
  return f.ok ? 0 : 1;
}

function cmdReserve(a) {
  if (!a.pos[0]) throw new UsageError('usage: memwatch reserve <size> --label <text> [--ttl 30m] [--owner-pid N] [--force]');
  const mb = parseSize(a.pos[0]);
  const label = String(a.flags.label ?? '').trim();
  if (!label) throw new UsageError('reserve needs --label <text>');
  const ttlMs = parseDuration(a.flags.ttl ?? '30m', 'ttl');
  if (ttlMs <= 0) throw new UsageError('--ttl must be > 0');
  let ownerPid = null;
  if (a.flags['owner-pid'] != null) {
    ownerPid = Number(a.flags['owner-pid']);
    if (!Number.isInteger(ownerPid) || ownerPid <= 0) throw new UsageError('--owner-pid must be a positive integer');
    if (!pidAlive(ownerPid)) { err(`memwatch: owner pid ${ownerPid} is not running`); return 1; }
  }
  const res = withLock(() => {
    const s = getState();
    const f = fits(s, mb);
    if (!f.ok && !a.flags.force) return { f, s };
    return { f, s, ...writeReservation({ label, mb, ttlMs, ownerPid }) };
  });
  if (!res.r) {
    if (a.flags.json) out(JSON.stringify({ reserved: false, size_mb: mb, reason: res.f.reason, ...budgetJson(res.s) }, null, 2));
    else err(`memwatch: not reserved: ${res.f.reason} (use --force to override)`);
    return 1;
  }
  if (!res.f.ok) err(`memwatch: warning: forced reservation: ${res.f.reason}`);
  if (a.flags.json) out(JSON.stringify({ reserved: true, forced: !res.f.ok, ...res.r, file: res.file }, null, 2));
  else out(res.r.id);
  return 0;
}

function cmdRelease(a) {
  const label = a.flags.label;
  const id = a.pos[0];
  if (!id && label == null) throw new UsageError('usage: memwatch release <id> | --label <text>');
  const removed = [];
  if (id) {
    const clean = id.replace(/\.json$/i, '');
    if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(clean)) throw new UsageError(`bad reservation id "${id}"`);
    if (tryUnlink(path.join(RES_DIR, `${clean}.json`))) removed.push(clean);
  } else {
    let names = [];
    try { names = fs.readdirSync(RES_DIR); } catch { /* none */ }
    for (const n of names.filter((x) => /\.json$/i.test(x))) {
      const r = readJson(path.join(RES_DIR, n), 2);
      if (r && r.label === label && tryUnlink(path.join(RES_DIR, n))) removed.push(r.id ?? n.replace(/\.json$/i, ''));
    }
  }
  if (a.flags.json) out(JSON.stringify({ released: removed }, null, 2));
  else out(removed.length ? `released ${removed.join(', ')}` : 'nothing to release');
  return removed.length ? 0 : 1;
}

function cmdReservations(a) {
  const list = getState().reservations.map(({ _file, ...r }) => r);
  if (a.flags.json) { out(JSON.stringify(list, null, 2)); return 0; }
  if (!list.length) { out('no active reservations'); return 0; }
  const now = Date.now();
  for (const r of list) {
    const left = Math.max(0, Math.round((Date.parse(r.expires) - now) / 60000));
    const use = r.used_mb != null ? `  used ${gb(r.used_mb)}, counts ${gb(r.effective_mb)}` : '  counts full';
    out(`${r.id}  ${gb(r.mb).padStart(7)}${use}  ${left}m left${r.owner_pid ? `  pid ${r.owner_pid}` : ''}  ${r.label}`);
  }
  out(`total ${gb(list.reduce((t, r) => t + r.mb, 0))} reserved, ${gb(list.reduce((t, r) => t + r.effective_mb, 0))} counted against the budget`);
  return 0;
}

async function waitForRoom(mb, timeoutMs, pollMs, quiet) {
  const deadline = Date.now() + timeoutMs;
  let lastNote = 0;
  for (;;) {
    const s = getState();
    const f = fits(s, mb);
    if (f.ok) return { ok: true, s, f };
    if (Date.now() >= deadline) return { ok: false, s, f };
    if (!quiet && Date.now() - lastNote >= 60_000) { lastNote = Date.now(); err(`memwatch: waiting for ${gb(mb)}: ${f.reason}`); }
    await sleep(Math.min(pollMs, Math.max(50, deadline - Date.now())));
  }
}

async function cmdWait(a) {
  if (!a.pos[0]) throw new UsageError('usage: memwatch wait <size> [--timeout 20m] [--poll 5s]');
  const mb = parseSize(a.pos[0]);
  const timeoutMs = parseDuration(a.flags.timeout ?? '20m', 'timeout');
  const pollMs = Math.max(200, parseDuration(a.flags.poll ?? '5s', 'poll'));
  const t0 = Date.now();
  const w = await waitForRoom(mb, timeoutMs, pollMs, a.flags.json || a.flags.quiet);
  const waited_s = Math.round((Date.now() - t0) / 1000);
  if (a.flags.json) out(JSON.stringify({ fits: w.ok, size_mb: mb, waited_s, reason: w.f.reason, ...budgetJson(w.s) }, null, 2));
  else out(w.ok ? `ok after ${waited_s}s: ${w.f.reason}` : `timeout after ${waited_s}s: ${w.f.reason}`);
  return w.ok ? 0 : 1;
}

async function cmdRun(a) {
  if (!a.pos[0] || !a.rest || !a.rest.length) {
    throw new UsageError('usage: memwatch run <size> --label <text> [--wait 20m] [--ttl 2h] [--force] -- <command...>');
  }
  const mb = parseSize(a.pos[0]);
  const label = String(a.flags.label ?? '').trim();
  if (!label) throw new UsageError('run needs --label <text>');
  const waitMs = parseDuration(a.flags.wait ?? '20m', 'wait');
  const pollMs = Math.max(200, parseDuration(a.flags.poll ?? '5s', 'poll'));
  const ttlMs = parseDuration(a.flags.ttl ?? '2h', 'ttl');
  const [cmd, ...args] = a.rest;
  const deadline = Date.now() + waitMs;
  const t0 = Date.now();

  let started = null;
  for (;;) {
    const w = a.flags.force ? { ok: true } : await waitForRoom(mb, Math.max(0, deadline - Date.now()), pollMs, a.flags.quiet);
    if (!w.ok) {
      err(`memwatch: no room for "${label}" after ${Math.round((Date.now() - t0) / 1000)}s: ${w.f.reason}`);
      return 75;
    }
    // Re-check and reserve under the lock so two concurrent `run`s cannot both claim the same headroom.
    started = withLock(() => {
      const s = getState({ warn: false });
      const f = fits(s, mb);
      if (!f.ok && !a.flags.force) return null;
      const env = { ...process.env, MEMWATCH_LABEL: label };
      const { child, how } = spawnCommand(cmd, args, env);
      if (!child.pid) return { child, how, res: null, forced: !f.ok }; // spawn failed; 'error' event follows
      const res = writeReservation({ label, mb, ttlMs, ownerPid: child.pid });
      return { child, how, res, forced: !f.ok };
    });
    if (started) break;
    if (Date.now() >= deadline) { err(`memwatch: no room for "${label}" (lost race for headroom)`); return 75; }
  }

  const { child, res } = started;
  let released = false;
  const release = () => { if (!released) { released = true; if (res) tryUnlink(res.file); } };
  process.on('exit', release);
  if (res && !a.flags.quiet) err(`memwatch: reserved ${gb(mb)} as ${res.r.id} for "${label}" (pid ${child.pid}${started.forced ? ', forced' : ''})`);

  const onSignal = (sig) => {
    release();
    // On Windows, Ctrl+C/Ctrl+Break already reach the child via the shared console: give it time to exit
    // cleanly, then kill the tree. For other signals (or on POSIX) forward/terminate right away.
    if (IS_WIN && (sig === 'SIGINT' || sig === 'SIGBREAK')) {
      setTimeout(() => { killTree(child.pid); process.exit(130); }, 10_000).unref();
    } else {
      if (IS_WIN) killTree(child.pid); else { try { child.kill(sig); } catch { /* gone */ } }
      setTimeout(() => process.exit(sig === 'SIGINT' ? 130 : 143), 5_000).unref();
    }
  };
  for (const sig of ['SIGINT', 'SIGTERM', 'SIGBREAK', 'SIGHUP']) {
    try { process.on(sig, () => onSignal(sig)); } catch { /* signal unsupported on this platform */ }
  }

  return await new Promise((resolve) => {
    child.on('error', (e) => {
      release();
      err(`memwatch: failed to start "${cmd}": ${e.message}`);
      resolve(127);
    });
    child.on('exit', (code, signal) => {
      release();
      if (code != null) resolve(code);
      else resolve(128 + (os.constants.signals[signal] ?? 1));
    });
  });
}

const HELP = `memwatch — memory budget & admission control for agents (MemWatch, ${DIR})

  memwatch status [--json]          level, available, budget, room_for_agents, paging, top agents, advice
  memwatch budget [--json]          exit 0 healthy | 1 tight | 2 critical | 3 tray down/stale
  memwatch agents [--json]          agents by memory (label, kind, host, MB, growth, leak flag)
  memwatch can-run <size> [--json]  exit 0 if it fits the budget and level != critical, else 1
  memwatch reserve <size> --label T [--ttl 30m] [--owner-pid N] [--force]   prints reservation id
  memwatch release <id> | --label T
  memwatch reservations [--json]
  memwatch wait <size> [--timeout 20m] [--poll 5s]                           exit 0 fits, 1 timeout
  memwatch run <size> --label T [--wait 20m] [--ttl 2h] [--force] -- <command...>
        wait for room, reserve (owner = child pid), run with inherited stdio, release on exit;
        exits with the child's code (75 = no room in time, 127 = could not start)

sizes: 3G 3GB 1500M 1500 (MB)   durations: 90s 30m 2h (bare number = seconds)
env: MEMWATCH_DIR overrides the data dir. Usage errors exit 64.`;

async function main(argv) {
  const [cmd = 'help', ...rest] = argv;
  const a = parseArgs(rest, cmd === 'run' ? { stopAfterPositionals: 1 } : {});
  if (a.flags.help) { out(HELP); return 0; }
  switch (cmd) {
    case 'status': return cmdStatus(a);
    case 'budget': return cmdBudget(a);
    case 'agents': return cmdAgents(a);
    case 'can-run': case 'canrun': case 'fits': return cmdCanRun(a);
    case 'reserve': return cmdReserve(a);
    case 'release': return cmdRelease(a);
    case 'reservations': case 'res': return cmdReservations(a);
    case 'wait': return cmdWait(a);
    case 'run': return cmdRun(a);
    case 'help': case '--help': case '-h': out(HELP); return 0;
    default: throw new UsageError(`unknown command "${cmd}" (try: memwatch help)`);
  }
}

main(process.argv.slice(2)).then(
  (code) => { process.exitCode = code; },
  (e) => {
    if (e instanceof UsageError) { err(`memwatch: ${e.message}`); process.exitCode = 64; }
    else { err(`memwatch: error: ${e?.stack || e}`); process.exitCode = 70; }
  },
);
