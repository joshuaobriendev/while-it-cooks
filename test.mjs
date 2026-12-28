// Black-box tests for reels.exe. Always runs in fake mode with throwaway REELS_HOME folders.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const EXE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'reels.exe');
if (!fs.existsSync(EXE)) { console.log('FAIL setup: reels.exe not found at ' + EXE); process.exit(1); }

const sleep = ms => new Promise(r => setTimeout(r, ms));
const assert = (cond, msg) => { if (!cond) throw new Error(msg); };
const notes = []; // extra lines printed with the summary

// Run the exe once. `held` means it exited but something kept its stdout/stderr pipe open.
function run(args, { env, input = '', timeout = 8000 }) {
  return new Promise((resolve, reject) => {
    const t0 = performance.now();
    const child = spawn(EXE, args, { env, windowsHide: true });
    let out = '', err = '', code = null, grace, done = false;
    const finish = extra => {
      if (done) return;
      done = true;
      clearTimeout(timer); clearTimeout(grace);
      child.stdout.destroy(); child.stderr.destroy();
      resolve({ code, out, err, ms: performance.now() - t0, held: false, timedOut: false, ...extra });
    };
    const timer = setTimeout(() => { child.kill(); finish({ timedOut: true }); }, timeout);
    child.stdout.setEncoding('utf8').on('data', d => out += d);
    child.stderr.setEncoding('utf8').on('data', d => err += d);
    child.on('error', reject);
    child.on('exit', c => { code = c; grace = setTimeout(() => finish({ held: true }), 2000); });
    child.on('close', () => finish());
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

const homes = [];
function makeHome({ present = '1', ...cfg } = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'reels-test-'));
  fs.writeFileSync(path.join(dir, 'config.json'), JSON.stringify({ sites: ['a', 'b', 'c'], delaySeconds: 0.5, minShowSeconds: 0.3, maxMinutes: 1, countdownSeconds: 0, ...cfg }));
  const env = { ...process.env, REELS_HOME: dir, REELS_FAKE: '1', REELS_PRESENT: present };
  const file = n => path.join(dir, n);

  const h = {
    dir, env, file,
    async raw(input) {
      const r = await run(['hook'], { env, input });
      assert(!r.timedOut, 'hook hung >8s');
      assert(!r.held, 'hook exited but stdout/stderr pipe stayed open (daemon inherited it)');
      assert(r.code === 0, `hook exit code ${r.code} ${r.err.trim()}`);
      return r;
    },
    async hook(obj) { return h.raw(JSON.stringify(obj)); },
    async prompt(sid, text = 'do a thing', extra = {}) {
      return h.hook({ hook_event_name: 'UserPromptSubmit', session_id: sid, prompt: text, ...extra });
    },
    async chat(sid, text, extra) { // a normal prompt must print nothing
      const r = await h.prompt(sid, text, extra);
      assert(r.out.trim() === '', `prompt printed: ${r.out.slice(0, 120)}`);
      return r;
    },
    async done(sid, event = 'Stop', extra = {}) {
      const r = await h.hook({ hook_event_name: event, session_id: sid, ...extra });
      assert(r.out.trim() === '', `${event} printed: ${r.out.slice(0, 120)}`);
    },
    async command(text) {
      const r = await h.prompt('cmd', text);
      let j;
      try { j = JSON.parse(r.out); } catch { throw new Error(`${JSON.stringify(text)} did not print JSON, got ${JSON.stringify(r.out.slice(0, 120))}`); }
      assert(j.decision === 'block' && typeof j.reason === 'string' && j.reason, `bad block reply: ${r.out.trim()}`);
      return j.reason;
    },
    async status() {
      const r = await run(['status'], { env });
      assert(!r.timedOut && !r.held, 'status hung');
      try { return JSON.parse(r.out); } catch { throw new Error(`status not JSON: ${JSON.stringify(r.out.slice(0, 120))} ${r.err.trim()}`); }
    },
    async stop() {
      const r = await run(['stop'], { env });
      assert(!r.timedOut && !r.held, 'stop hung');
    },
    log() {
      let text = '';
      try { text = fs.readFileSync(file('reels.log'), 'utf8'); } catch (e) { if (e.code !== 'ENOENT' && e.code !== 'EBUSY') throw e; }
      return text.replace(/^\uFEFF/, '').split(/\r?\n/).filter(Boolean).map(line => {
        const i = line.indexOf(' ');
        return { line, at: Date.parse(line.slice(0, i)), text: line.slice(i + 1).trim() };
      });
    },
    opens() { return h.log().filter(l => l.text.startsWith('OPEN ')); },
    closes() { return h.log().filter(l => /^CLOSE( |$)/.test(l.text)); },
    sites() { return h.opens().map(l => l.text.slice(5).trim()); },
    async until(pred, what, ms = 5000) {
      const end = Date.now() + ms;
      for (;;) {
        const v = await pred();
        if (v) return v;
        assert(Date.now() < end, `timed out waiting for ${what}; log: [${h.log().map(l => l.text).join(' | ')}]`);
        await sleep(50);
      }
    },
    opened(n = 1, ms) { return h.until(() => h.opens().length >= n, `OPEN #${n}`, ms); },
    closed(n = 1, ms) { return h.until(() => h.closes().length >= n, `CLOSE #${n}`, ms); },
    async expect(want, label = 'status') {
      let s;
      const end = Date.now() + 3000;
      for (;;) {
        s = await h.status();
        if (Object.entries(want).every(([k, v]) => s[k] === v)) return;
        assert(Date.now() < end, `${label}: wanted ${JSON.stringify(want)}, got ${JSON.stringify(s)}`);
        await sleep(80);
      }
    },
    counts(o, c, label = '') {
      assert(h.opens().length === o && h.closes().length === c, `${label} wanted ${o} OPEN/${c} CLOSE, log: [${h.log().map(l => l.text).join(' | ')}]`);
    },
  };
  homes.push(h);
  return h;
}

// ---------- tests ----------
const tests = [];
const test = (name, fn) => tests.push({ name, fn });

async function timing() {
  const h = makeHome({ delaySeconds: 5 });
  const cold = await h.chat('s1');
  const warm = [];
  for (let i = 0; i < 7; i++) warm.push((await h.chat('s1')).ms);
  warm.sort((a, b) => a - b);
  await h.expect({ running: true, sessions: 1 }, 'repeat prompts of one chat');
  const detail = `cold ${cold.ms.toFixed(0)}ms, warm median ${warm[3].toFixed(0)}ms`;
  assert(cold.ms < 3000, detail);
  return detail;
}

test('status/stop without daemon start nothing', async () => {
  const h = makeHome();
  await h.expect({ running: false, off: false, window: 'none', sessions: 0 });
  await h.stop();
  await h.expect({ running: false }, 'after status+stop');
  h.counts(0, 0);
});

test('opens after delay, stays, closes on Stop', async () => {
  const h = makeHome({ delaySeconds: 1 });
  const sent = Date.now();
  await h.chat('s1');
  await h.expect({ running: true, off: false, sessions: 1 }, 'just prompted');
  await h.opened();
  const after = h.opens()[0].at - sent;
  assert(after >= 900, `opened ${after}ms after prompt, delay is 1000ms`);
  await h.expect({ window: 'open', sessions: 1 });
  await sleep(1200);
  h.counts(1, 0, 'while active');
  await h.done('s1');
  await h.closed();
  await h.expect({ window: 'none', sessions: 0 });
  h.counts(1, 1);
  return `opened after ${after}ms, ${h.closes()[0].text}`;
});

test('chat finishing before delay never opens', async () => {
  const h = makeHome({ delaySeconds: 1.5 });
  await h.chat('s1');
  await h.done('s1');
  await sleep(2500);
  h.counts(0, 0);
  await h.expect({ window: 'none', sessions: 0 });
});

test('window held for minShowSeconds', async () => {
  const h = makeHome({ delaySeconds: 0.2, minShowSeconds: 2 });
  await h.chat('s1');
  await h.opened();
  await h.done('s1');
  await h.closed(1, 6000);
  const shown = h.closes()[0].at - h.opens()[0].at;
  assert(shown >= 1850, `closed after only ${shown}ms (min 2000)`);
  return `shown ${shown}ms`;
});

test('two overlapping chats: one window until both done', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.expect({ sessions: 2 });
  await h.opened();
  await h.done('s1');
  await sleep(1000);
  h.counts(1, 0, 'after first chat done');
  await h.expect({ window: 'open', sessions: 1 });
  await h.done('s2');
  await h.closed();
  h.counts(1, 1);
});

for (const event of ['SessionEnd', 'StopFailure']) test(event + ' finishes a chat', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.opened();
  await h.done('s1', event);
  await h.closed();
  await h.expect({ sessions: 0, window: 'none' });
});

test('Notification: 3 waiting types finish a chat, others ignored', async () => {
  const h = makeHome({ delaySeconds: 0.2 });
  let n = 0;
  for (const type of ['permission_prompt', 'idle_prompt', 'elicitation_dialog']) {
    await h.chat('s1');
    await h.opened(++n);
    if (n === 1) {
      await h.done('s1', 'Notification', { notification_type: 'auth_success' });
      await sleep(900);
      h.counts(1, 0, 'after unrelated notification');
      await h.expect({ sessions: 1 });
    }
    await h.done('s1', 'Notification', { notification_type: type });
    await h.closed(n);
    await h.expect({ sessions: 0 }, type);
  }
});

test('rotation a,b,c,a and persists across daemon restart', async () => {
  const h = makeHome({ delaySeconds: 0.15, minShowSeconds: 0.1 });
  for (let n = 1; n <= 4; n++) {
    await h.chat('s' + n);
    await h.opened(n);
    await h.done('s' + n);
    await h.closed(n);
  }
  await h.stop();
  await h.expect({ running: false }, 'after stop');
  await h.chat('s5');
  await h.opened(5);
  const got = h.sites().join(',');
  assert(got === 'a,b,c,a,b', `rotation was ${got}`);
  return got;
});

test('two simultaneous cold hooks: one daemon, one OPEN, two chats', async () => {
  const h = makeHome({ delaySeconds: 1 });
  await Promise.all([h.chat('s1'), h.chat('s2')]);
  await h.expect({ running: true, sessions: 2 });
  await h.opened();
  await sleep(1200);
  h.counts(1, 0, 'after simultaneous start');
  await h.done('s1');
  await sleep(700);
  h.counts(1, 0, 'one chat left');
  await h.done('s2');
  await h.closed();
  await sleep(700);
  h.counts(1, 1, 'end');
});

test('separate homes have isolated daemons', async () => {
  const x = makeHome(), y = makeHome();
  await Promise.all([x.chat('s1'), y.chat('s1')]);
  await Promise.all([x.opened(), y.opened()]);
  await x.stop();
  await x.expect({ running: false }, 'stopped home');
  await y.expect({ running: true, window: 'open', sessions: 1 }, 'other home');
  y.counts(1, 0, 'other home');
});

test('reels off: block reply, closes window, forgets chats; on restores', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  await h.command('reels off');
  assert(fs.existsSync(h.file('off.flag')), 'off.flag not created');
  await h.closed();
  await h.expect({ off: true, window: 'none', sessions: 0 });
  await h.chat('s3');
  await sleep(1300);
  h.counts(1, 1, 'prompt while off');
  await h.expect({ sessions: 0 }, 'prompt while off');
  await h.command('reels on');
  assert(!fs.existsSync(h.file('off.flag')), 'off.flag not removed');
  await h.expect({ off: false, sessions: 0 }, 'command must not start a chat');
  await sleep(900);
  h.counts(1, 1, 'command must not open');
  await h.chat('s4');
  await h.opened(2);
});

test('command variants and toggle (case, space, . !)', async () => {
  const h = makeHome();
  const off = () => fs.existsSync(h.file('off.flag'));
  for (const [text, want] of [
    ['  REELS OFF!  ', true], ['Reels Off.', true], ['reels off', true], ['\n\tReEls oN. \r\n', false], ['reels on!', false],
    ['<ide_opened_file>The user opened the file c:\\a.ts in the IDE.</ide_opened_file>\nreels off', true], ['<ide_selection>a\nb</ide_selection>\nreels on', false],
    ['reels', true], ['Reels!', false], ['  reels.  ', true], ['REELS', false],
  ]) {
    await h.command(text);
    assert(off() === want, `after ${JSON.stringify(text)} off.flag exists=${off()}`);
  }
  await sleep(900);
  h.counts(0, 0, 'commands must not open');
  await h.expect({ sessions: 0, off: false });
});

test('reels <site> sticks to one site, mix goes back', async () => {
  const h = makeHome({ delaySeconds: 0.15, minShowSeconds: 0.1, sites: ['https://www.instagram.com/reels/', 'https://x.com/', 'https://www.duolingo.com/learn'] });
  let n = 0;
  const next = async () => {
    await h.chat('s' + ++n);
    await h.opened(n);
    await h.done('s' + n);
    await h.closed(n);
    return h.sites()[n - 1];
  };
  for (const [text, want] of [['reels ig', 'https://www.instagram.com/reels/'], ['Reels X!', 'https://x.com/'], ['reels twitter', 'https://x.com/'],
    ['reels duolingo', 'https://www.duolingo.com/learn'], ['reels shorts', 'https://www.youtube.com/shorts']]) { // shorts isn't in sites, so it uses the built-in address
    await h.command(text);
    for (let i = 0; i < 2; i++) { const got = await next(); assert(got === want, `${text} opened ${got}`); }
  }
  await h.stop();
  assert(await next() === 'https://www.youtube.com/shorts', 'choice lost after a restart');
  await h.command('reels mix');
  const mixed = new Set([await next(), await next(), await next()]);
  assert(mixed.size === 3, `mix opened ${[...mixed].join(', ')}`);
});

test('reels <site> and mix switch it back on, on/off keep the site', async () => {
  const h = makeHome();
  const off = () => fs.existsSync(h.file('off.flag')), only = () => fs.existsSync(h.file('only.txt'));
  await h.command('reels off');
  await h.command('reels ig');
  assert(!off() && only(), 'site should switch it on');
  await h.command('reels off');
  await h.command('reels on');
  assert(!off() && only(), 'off then on should keep the site');
  await h.command('reels off');
  await h.command('reels mix');
  assert(!off() && !only(), 'mix should switch it on and forget the site');
});

test('reels stats adds up the log and changes nothing', async () => {
  const h = makeHome();
  const say = async () => JSON.parse((await h.prompt('cmd', 'reels stats')).out).reason;
  assert(await say() === 'No reels yet.', 'empty log: ' + await say());
  const d = new Date(), today = [d.getFullYear(), d.getMonth() + 1, d.getDate()].map(x => String(x).padStart(2, '0')).join('-');
  fs.writeFileSync(h.file('reels.log'), ['2026-01-02T10:00:00.000 OPEN a', '2026-01-02T11:01:30.000 CLOSE all done', '2026-01-02T12:00:00.000 ERROR x',
    `${today}T00:00:00.000 OPEN b`, `${today}T00:02:00.000 CLOSE by hand`, 'rubbish', `${today}T00:03:00.000 CLOSE by hand`, `${today}T00:04:00.000 OPEN c`].join('\r\n') + '\r\n');
  const got = await say();
  assert(got === 'Today: 2 times, 2 min of reels, and you shut it yourself once. Since 2 Jan: 3 times, 1 h 3 min.', got);
  assert(!fs.existsSync(h.file('off.flag')), 'stats switched it off');
  fs.rmSync(h.file('reels.log')); // the rubbish line would fail the log format check at the end
  await h.expect({ sessions: 0 });
});

test('commands work when not present', async () => {
  const h = makeHome({ present: '0' });
  await h.command('reels off');
  assert(fs.existsSync(h.file('off.flag')), 'off.flag not created');
  await h.command('reels');
  assert(!fs.existsSync(h.file('off.flag')), 'toggle did not remove off.flag');
});

test('near-miss and unicode/quoted prompts are ordinary chats', async () => {
  const h = makeHome({ delaySeconds: 3 });
  const prompts = ['reels off please', 'reels please', 'reels com', 'reels x please', '<ide_selection>reels off</ide_selection>\nfix this', 'reels!!', 'reels?', 'turn reels off', 'say "reels off"', '"reels"',
    'héllo 👋 中文 "quoted" \'single\' back\\slash\n{"session_id":"zzz","hook_event_name":"Stop"}', 'x'.repeat(200000)];
  for (let i = 0; i < prompts.length; i++) await h.chat('s' + i, prompts[i]);
  await h.expect({ sessions: prompts.length, off: false });
  assert(!fs.existsSync(h.file('off.flag')), 'off.flag created by a non-command');
});

test('a pile of ide tags does not slow a prompt down', async () => {
  const h = makeHome({ delaySeconds: 5 });
  const r = await h.chat('s1', '<ide_x></ide_x>'.repeat(200) + ' hello');
  assert(r.ms < 4000, `took ${r.ms.toFixed(0)}ms`);
  await h.command('<ide_x>a</ide_x>\n<ide_y>b</ide_y>\nreels off');
});

test('nulls and blanks in config.json fall back to the defaults', async () => {
  const h = makeHome({ delaySeconds: 0.2, sites: [null, '', 'b'], apps: null, hideWhenRunning: null, saved: null, browser: null });
  await h.chat('s1');
  await h.opened();
  assert(h.sites()[0] === 'b', h.sites()[0]);
  assert((await h.command('reels saved')).includes('config.json'), 'saved: null');
});

test('not present: never opens', async () => {
  const h = makeHome({ present: '0' });
  await h.chat('s1');
  await sleep(1800);
  h.counts(0, 0);
  const s = await h.status();
  assert(s.sessions === 0 && s.window === 'none', JSON.stringify(s));
});

test('closed by user stays closed until a new prompt', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  fs.writeFileSync(h.file('closed-by-user'), '');
  await h.until(() => !fs.existsSync(h.file('closed-by-user')), 'closed-by-user to be consumed');
  await h.expect({ window: 'none' });
  await h.done('s1');
  await sleep(1500);
  assert(h.opens().length === 1, 'reopened without a new prompt');
  await h.chat('s3');
  await h.opened(2);
  await h.expect({ window: 'open' });
});

test('maxMinutes closes window and forgets chats', async () => {
  const h = makeHome({ delaySeconds: 0.2, maxMinutes: 0.03 });
  await h.chat('s1');
  await h.chat('s2');
  await h.opened();
  await h.closed(1, 6000);
  const shown = h.closes()[0].at - h.opens()[0].at;
  assert(shown >= 1600, `closed after ${shown}ms (max is 1800ms)`);
  await h.expect({ sessions: 0, window: 'none' });
  await sleep(900);
  h.counts(1, 1, 'after max');
  return `shown ${shown}ms, ${h.closes()[0].text}`;
});

const interrupt = JSON.stringify({ type: 'user', message: { role: 'user', content: [{ type: 'text', text: '[Request interrupted by user]' }] } }) + '\n';
const escaped = JSON.stringify({ type: 'user', content: 'grep found "text":"[Request interrupted by user" here' }) + '\n';

test('transcript interrupt: only new, unescaped marker counts', async () => {
  const h = makeHome();
  const t = h.file('transcript.jsonl');
  fs.writeFileSync(t, interrupt + escaped);
  await h.chat('s1', 'go', { transcript_path: t });
  await h.opened();
  await sleep(1600);
  h.counts(1, 0, 'old marker');
  fs.appendFileSync(t, escaped);
  await sleep(1600);
  h.counts(1, 0, 'escaped marker');
  const at = Date.now();
  fs.appendFileSync(t, interrupt);
  await h.closed(1, 4000);
  await h.expect({ sessions: 0, window: 'none' });
  return `closed ${h.closes()[0].at - at}ms after marker`;
});

test('transcript interrupt only ends its own chat; before delay never opens', async () => {
  const h = makeHome({ delaySeconds: 3 });
  const t = h.file('t.jsonl');
  fs.writeFileSync(t, '{"type":"user"}\n');
  await h.chat('s1', 'go', { transcript_path: t });
  await h.chat('s2', 'go', { transcript_path: h.file('missing.jsonl') });
  fs.appendFileSync(t, interrupt.replace('by user]', 'by user for tool use]'));
  await h.expect({ sessions: 1 }, 'after interrupt');
  await h.done('s2');
  await sleep(3500);
  h.counts(0, 0);
});

test('garbage/empty stdin and unknown chats: exit 0, silent', async () => {
  const h = makeHome();
  for (const input of ['', '   \n', 'not json', '{', '[1,2]', 'null', '"x"', '{}', '{"hook_event_name":"Nope","session_id":"s1"}',
    '{"hook_event_name":"Stop","session_id":"ghost"}']) {
    const r = await h.raw(input);
    assert(r.out === '', `${JSON.stringify(input)} printed ${JSON.stringify(r.out.slice(0, 80))}`);
  }
  await sleep(900);
  h.counts(0, 0);
  const s = await h.status();
  assert(s.sessions === 0 && s.off === false, JSON.stringify(s));
});

test('stop before delay: nothing ever opens', async () => {
  const h = makeHome({ delaySeconds: 1.5 });
  await h.chat('s1');
  await h.stop();
  await h.expect({ running: false, sessions: 0, window: 'none' });
  await sleep(2200);
  h.counts(0, 0);
});

test('stop closes an open window and daemon', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.opened();
  await h.stop();
  await h.closed();
  await h.expect({ running: false, window: 'none', sessions: 0 });
  return h.closes()[0].text;
});

// ---------- 1.1: tiktok, timed off, pages, good, saved ----------
const TIKTOK = 'https://www.tiktok.com/foryou';
const SHORTS = 'https://www.youtube.com/shorts', IG = 'https://www.instagram.com/reels/', X = 'https://x.com/';

// Open one window, finish the chat, wait for it to close; returns what was opened.
async function cycle(h) {
  const n = h.opens().length + 1;
  await h.chat('c' + n);
  await h.opened(n);
  await h.done('c' + n);
  await h.closed(n);
  return h.sites()[n - 1];
}
const quick = { delaySeconds: 0.15, minShowSeconds: 0.1 };
const read = (h, name) => { try { return fs.readFileSync(h.file(name), 'utf8'); } catch (e) { if (e.code === 'ENOENT') return null; throw e; } };
const logged = (h, start) => h.log().filter(l => l.text === start || l.text.startsWith(start + ' '));

test('default order is shorts, instagram, x; reels tiktok and tt stick to TikTok', async () => {
  const h = makeHome({ ...quick, sites: undefined }); // undefined is left out of config.json
  const mix = [];
  for (let i = 0; i < 4; i++) mix.push(await cycle(h));
  assert(mix.join() === [SHORTS, IG, X, SHORTS].join(), `default mix was ${mix.join()}`);
  for (const text of ['reels tiktok', 'Reels TT!']) {
    await h.command('reels off');
    await h.command(text);
    assert(!fs.existsSync(h.file('off.flag')), `${text} did not switch it on`);
    for (let i = 0; i < 2; i++) { const got = await cycle(h); assert(got === TIKTOK, `${text} opened ${got}`); }
    await h.command('reels mix');
  }
});

test('timed off: wording variants store the end time, plain off is empty', async () => {
  const h = makeHome();
  await h.chat('s1');
  await h.opened();
  for (const [text, minutes] of [['reels off 1h', 60], ['reels off 30m', 30], ['reels off 45 min', 45], ['Reels OFF 2 hours!', 120],
    ['reels off 1 hour', 60], ['reels off 30 minutes', 30]]) {
    const reply = await h.command(text);
    assert(reply.startsWith('Reels OFF until '), `${text} replied ${reply}`);
    const flag = (read(h, 'off.flag') ?? '').trim();
    const off = (Date.parse(flag) - Date.now()) / 60000;
    assert(Math.abs(off - minutes) < 1, `${text}: off.flag holds ${JSON.stringify(flag)}, ${off.toFixed(1)} min away`);
  }
  await h.closed();
  await h.expect({ off: true, window: 'none', sessions: 0 }, 'timed off');
  await h.chat('s2');
  await sleep(1300);
  h.counts(1, 1, 'prompt during timed off');
  await h.command('reels off');
  assert((read(h, 'off.flag') ?? 'x').trim() === '', 'plain off should write an empty off.flag');
  await h.expect({ off: true }, 'plain off');
  await h.chat('s3');
  await sleep(1300);
  h.counts(1, 1, 'prompt during plain off');
});

test('timed off runs out and reels come back', async () => {
  const h = makeHome();
  const expire = () => fs.writeFileSync(h.file('off.flag'), new Date(Date.now() - 60000).toISOString());
  await h.command('reels off 1h');
  await h.expect({ off: true }, 'before expiry');
  expire();
  await h.expect({ off: false }, 'daemon not running, time passed');
  await h.chat('s1');
  await h.opened();
  await h.expect({ off: false, sessions: 1 }, 'after expiry');
  await h.command('reels off 1h');
  await h.closed();
  expire();
  await h.expect({ off: false }, 'daemon running, time passed');
  await h.command('reels'); // it is on, so a flip turns it off
  await h.expect({ off: true }, 'flip after expiry');
});

test('zero times, extra words and time after a site are ordinary chats', async () => {
  const h = makeHome({ delaySeconds: 3 });
  const prompts = ['reels off 0m', 'reels off 0 hours', 'reels off 1h please', 'reels x 5m', 'reels on 5m', 'reels tiktok please'];
  for (let i = 0; i < prompts.length; i++) await h.chat('s' + i, prompts[i]);
  await h.expect({ sessions: prompts.length, off: false });
  assert(!fs.existsSync(h.file('off.flag')) && !fs.existsSync(h.file('only.txt')), 'a non-command changed settings');
});

test('help, guide, card, login log their line and change nothing', async () => {
  const h = makeHome({ sites: [SHORTS, 'good', IG] });
  const check = async label => {
    const before = [read(h, 'off.flag'), read(h, 'only.txt')];
    const same = text => assert(read(h, 'off.flag') === before[0] && read(h, 'only.txt') === before[1], `${text} (${label}) changed off.flag or only.txt`);
    for (const [text, start] of [['reels help', 'PAGE guide'], ['Reels Guide!', 'PAGE guide'], ['reels card', 'PAGE card'], ['reels login', 'LOGIN']]) {
      const n = logged(h, start).length;
      await h.command(text);
      await h.until(() => logged(h, start).length === n + 1, `${start} for ${text} (${label})`);
      same(text);
    }
    const got = logged(h, 'LOGIN').at(-1).text;
    assert(got === `LOGIN ${SHORTS} ${IG}`, `login line was ${got}`);
  };
  await check('fresh');
  await h.command('reels ig');
  await h.command('reels off 1h');
  await check('off with a site chosen');
  h.counts(0, 0, 'pages are not reels');
  await h.expect({ off: true, sessions: 0 });
});

test('reels card adds up the last 7 days only', async () => {
  const h = makeHome();
  const day = back => {
    const d = new Date();
    d.setDate(d.getDate() - back);
    return [d.getFullYear(), d.getMonth() + 1, d.getDate()].map(x => String(x).padStart(2, '0')).join('-');
  };
  const show = (back, hour, site, seconds, why) => {
    const at = s => `${day(back)}T${String(hour).padStart(2, '0')}:${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}.000`;
    return [`${at(0)} OPEN ${site}`, `${at(seconds)} CLOSE ${why}`];
  };
  fs.writeFileSync(h.file('reels.log'), [
    ...show(30, 10, IG, 900, 'by hand'), ...show(7, 10, IG, 900, 'by hand'), // too old
    ...show(6, 10, IG, 100, 'by hand'), ...show(1, 10, SHORTS, 300, 'all done'),
    ...show(0, 0, SHORTS, 200, 'by hand'), ...show(0, 1, X, 50, 'all done'),
  ].join('\r\n') + '\r\n');
  await h.command('reels card');
  const line = await h.until(() => logged(h, 'PAGE card')[0], 'PAGE card');
  const q = new URLSearchParams(line.text.slice('PAGE card'.length).trim().replace(/^#/, ''));
  const want = { opens: '4', seconds: '650', hand: '2', top: 'youtube', topseconds: '500', from: day(6), to: day(0) };
  for (const [k, v] of Object.entries(want)) assert(q.get(k) === v, `card ${k}=${q.get(k)}, wanted ${v} (${line.text})`);
  fs.rmSync(h.file('reels.log')); // made-up lines, keep them out of the log format check
});

test('reels good sticks to the good page; "good" can be in sites', async () => {
  const h = makeHome(quick);
  await h.command('reels off');
  await h.command('reels good');
  assert(!fs.existsSync(h.file('off.flag')), 'good did not switch it on');
  for (let i = 0; i < 2; i++) { const got = await cycle(h); assert(got === 'good', `reels good opened ${got}`); }
  const m = makeHome({ ...quick, sites: ['good', 'b'] });
  const got = [await cycle(m), await cycle(m), await cycle(m)].join();
  assert(got === 'good,b,good', `mix with good was ${got}`);
});

test('reels saved: unset changes nothing, set sticks to the address', async () => {
  const h = makeHome(quick);
  await h.command('reels ig');
  await h.command('reels off');
  const before = [read(h, 'off.flag'), read(h, 'only.txt')];
  const reply = await h.command('reels saved');
  assert(/saved/i.test(reply) && /config/i.test(reply), `reply should say how to set it: ${reply}`);
  assert(read(h, 'off.flag') === before[0] && read(h, 'only.txt') === before[1], 'unset saved changed something');
  const saved = 'https://www.instagram.com/someone/saved/';
  const s = makeHome({ ...quick, saved });
  await s.command('reels off');
  await s.command('reels saved');
  assert(!fs.existsSync(s.file('off.flag')), 'saved did not switch it on');
  for (let i = 0; i < 2; i++) { const got = await cycle(s); assert(got === saved, `reels saved opened ${got}`); }
});

// ---------- 1.1: countdown ----------
const counts = h => logged(h, 'COUNTDOWN').map(l => l.text);
async function openFor(cfg, sid = 's1', extra = {}) {
  const h = makeHome(cfg);
  await h.chat(sid, 'go', extra);
  await h.opened();
  await sleep(500); // past minShowSeconds
  return h;
}

test('countdown text for each cause, then it closes', async () => {
  await Promise.all([
    ['Stop', {}, "Claude's done"],
    ['StopFailure', {}, 'Claude stopped'],
    ['Notification', { notification_type: 'permission_prompt' }, 'Claude needs you'],
    ['Notification', { notification_type: 'elicitation_dialog' }, 'Claude needs you'],
    ['Notification', { notification_type: 'idle_prompt' }, 'Claude needs you'],
  ].map(async ([event, extra, text]) => {
    const h = await openFor({ countdownSeconds: 1 });
    await h.done('s1', event, extra);
    await h.closed();
    const got = counts(h);
    assert(got.join('|') === 'COUNTDOWN ' + text, `${event} ${extra.notification_type ?? ''}: ${got.join('|') || 'no countdown'}`);
    const gap = h.closes()[0].at - logged(h, 'COUNTDOWN')[0].at;
    assert(gap >= 700, `${event}: closed ${gap}ms into a 1000ms countdown`);
  }));
});

test('countdown starts at the last chat and lasts countdownSeconds', async () => {
  const h = await openFor({ countdownSeconds: 2 });
  await h.chat('s2');
  await h.done('s1');
  await sleep(600);
  assert(counts(h).length === 0, 'countdown while another chat works');
  const at = Date.now();
  await h.done('s2');
  await h.closed();
  const took = h.closes()[0].at - at;
  assert(took >= 1700 && took < 3800, `closed ${took}ms after done, countdown is 2000ms`);
  return `${took}ms`;
});

test('countdown and minShowSeconds: closes at the later of the two', async () => {
  const h = makeHome({ delaySeconds: 0.2, minShowSeconds: 3, countdownSeconds: 1 });
  await h.chat('s1');
  await h.opened();
  await h.done('s1');
  await h.closed(1, 7000);
  const shown = h.closes()[0].at - h.opens()[0].at;
  assert(shown >= 2700 && shown < 4700, `shown ${shown}ms (min 3000, countdown 1000)`);
});

test('new prompt cancels the countdown and the window stays', async () => {
  const h = await openFor({ countdownSeconds: 2 });
  await h.done('s1');
  await h.until(() => counts(h).length, 'COUNTDOWN');
  await h.chat('s1');
  await h.until(() => counts(h).includes('COUNTDOWN cancelled'), 'COUNTDOWN cancelled');
  await sleep(2600);
  h.counts(1, 0, 'after cancel');
  await h.expect({ window: 'open', sessions: 1 });
});

test('no countdown after interrupt, SessionEnd, reels off or closing by hand', async () => {
  await Promise.all(['interrupt', 'SessionEnd', 'off', 'hand'].map(async how => {
    const t = path.join(os.tmpdir(), `reels-test-${process.pid}-${how}.jsonl`);
    fs.writeFileSync(t, '{"type":"user"}\n');
    try {
      const h = await openFor({ countdownSeconds: 3 }, 's1', { transcript_path: t });
      const at = Date.now();
      if (how === 'interrupt') fs.appendFileSync(t, interrupt);
      if (how === 'SessionEnd') await h.done('s1', 'SessionEnd');
      if (how === 'off') await h.command('reels off');
      if (how === 'hand') {
        fs.writeFileSync(h.file('closed-by-user'), '');
        await h.until(() => !fs.existsSync(h.file('closed-by-user')), 'closed-by-user to be consumed');
      }
      await h.closed();
      const took = h.closes()[0].at - at;
      assert(counts(h).length === 0, `${how}: ${counts(h).join('|')}`);
      assert(took < 2500, `${how}: closed after ${took}ms, should not wait`);
    } finally { fs.rmSync(t, { force: true }); }
  }));
});

// ---------- 1.1: coming back after a permission check ----------
const line = o => JSON.stringify(o) + '\n';
const toolResult = line({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: 't1', content: 'ok' }] } });
const assistant = line({ type: 'assistant', message: { role: 'assistant', content: [{ type: 'text', text: 'carrying on' }] } });
const fakeResult = line({ type: 'user', content: 'grep found "type":"tool_result" here' });
const fakeAssistant = line({ type: 'user', content: 'grep found "type":"assistant" here' });

// A chat with a transcript, window open, then parked by a permission check.
async function parked(cfg = {}, type = 'permission_prompt') {
  const h = makeHome(cfg);
  const t = h.file('transcript.jsonl');
  fs.writeFileSync(t, toolResult + assistant); // old lines must not count
  await h.chat('s1', 'go', { transcript_path: t });
  await h.opened();
  await h.done('s1', 'Notification', { notification_type: type });
  await h.closed();
  await h.expect({ sessions: 0, window: 'none' }, 'parked');
  return { h, add: text => fs.appendFileSync(t, text) };
}

test('parked chat comes back on tool_result then assistant, timed from the tool_result', async () => {
  const { h, add } = await parked({ delaySeconds: 3 });
  add(toolResult);
  await sleep(3500);
  h.counts(1, 1, 'tool_result alone');
  await h.expect({ sessions: 0 }, 'tool_result alone');
  const at = Date.now();
  add(assistant);
  await h.opened(2);
  const took = h.opens()[1].at - at;
  assert(took < 2500, `opened ${took}ms after the assistant line, delay should count from the tool_result`);
  await h.expect({ sessions: 1, window: 'open' }, 'back');
  await h.done('s1');
  await h.closed(2);
});

test('a second question straight after the first keeps it parked', async () => {
  const { h, add } = await parked();
  add(toolResult + assistant); // yes to the first...
  await h.done('s1', 'Notification', { notification_type: 'permission_prompt' }); // ...and Claude asks again
  await sleep(2500);
  h.counts(1, 1, 'second question');
  add(toolResult + assistant);
  await h.opened(2);
});

test('elicitation parks too; comes back only after delaySeconds', async () => {
  const { h, add } = await parked({ delaySeconds: 2 }, 'elicitation_dialog');
  const at = Date.now();
  add(toolResult + assistant);
  await h.expect({ sessions: 1 }, 'working again');
  await h.opened(2, 7000);
  const took = h.opens()[1].at - at;
  assert(took >= 1700, `opened ${took}ms after the tool_result, delay is 2000ms`);
});

test('parked or ended chats that must not come back', async () => {
  const both = toolResult + assistant;
  await Promise.all([
    ['assistant alone', async ({ add }) => add(assistant)],
    ['assistant before tool_result', async ({ add }) => add(assistant + toolResult)],
    ['escaped look-alikes', async ({ add }) => add(fakeResult + fakeAssistant + toolResult + fakeAssistant)],
    ['escaped tool_result', async ({ add }) => add(fakeResult + assistant)],
    ['reels off then on', async ({ h, add }) => { await h.command('reels off'); await h.command('reels on'); add(both); }],
    ['Stop', async ({ h, add }) => { await h.done('s1'); add(both); }],
    ['SessionEnd', async ({ h, add }) => { await h.done('s1', 'SessionEnd'); add(both); }],
    ['interrupt', async ({ add }) => { add(interrupt); await sleep(1600); add(both); }],
    ['idle_prompt', async ({ add }) => add(both), 'idle_prompt'],
  ].map(async ([name, act, type]) => {
    const p = await parked({}, type);
    await act(p);
    await sleep(2500);
    p.h.counts(1, 1, name);
    await p.h.expect({ sessions: 0, window: 'none' }, name);
  }));
});

test('closing by hand forgets a parked chat', async () => {
  const h = makeHome();
  const t = h.file('transcript.jsonl');
  fs.writeFileSync(t, '{"type":"user"}\n');
  await h.chat('s1', 'go', { transcript_path: t });
  await h.chat('s2');
  await h.opened();
  await h.done('s1', 'Notification', { notification_type: 'permission_prompt' });
  await h.expect({ sessions: 1, window: 'open' }, 'one parked, one working');
  fs.writeFileSync(h.file('closed-by-user'), '');
  await h.until(() => !fs.existsSync(h.file('closed-by-user')), 'closed-by-user to be consumed');
  fs.appendFileSync(t, toolResult + assistant);
  await sleep(2500);
  assert(h.opens().length === 1, 'reopened after being closed by hand');
  await h.expect({ sessions: 0, window: 'none' });
});

// ---------- 1.1: recording or gaming ----------
test('blocked: will not open; a new prompt opens once it is gone', async () => {
  const h = makeHome();
  fs.writeFileSync(h.file('blocked'), '');
  await h.chat('s1');
  await sleep(1800);
  h.counts(0, 0, 'while blocked');
  await h.expect({ window: 'none' });
  fs.rmSync(h.file('blocked'));
  await h.chat('s2');
  await h.opened();
});

test('blocked closes an open window with CLOSE hidden and no countdown', async () => {
  const h = await openFor({ countdownSeconds: 3 });
  fs.writeFileSync(h.file('blocked'), '');
  await h.closed();
  assert(h.closes()[0].text === 'CLOSE hidden', h.closes()[0].text);
  assert(counts(h).length === 0, counts(h).join('|'));
  await h.expect({ sessions: 0, window: 'none' });
  fs.rmSync(h.file('blocked'));
  await sleep(1500);
  h.counts(1, 1, 'unblocked without a new prompt');
  await h.chat('s2');
  await h.opened(2);
});

// ---------- runner ----------
let failed = 0;
async function runOne({ name, fn }) {
  const mine = homes.length;
  let guard;
  try {
    const detail = await Promise.race([fn(), new Promise((_, rej) => guard = setTimeout(() => rej(new Error('test exceeded 30s')), 30000))]);
    console.log(`PASS ${name}${detail ? ' (' + detail + ')' : ''}`);
  } catch (e) {
    failed++;
    console.log(`FAIL ${name}: ${e.message}`);
  } finally {
    clearTimeout(guard);
  }
  return mine;
}

const started = Date.now();
try {
  await runOne({ name: 'hook returns fast (cold < 3s)', fn: timing }); // alone, so timings are honest
  let next = 0;
  await Promise.all(Array.from({ length: 6 }, async () => {
    while (next < tests.length) await runOne(tests[next++]);
  }));
  await runOne({
    name: 'every reels.log line starts with an ISO timestamp',
    fn: async () => {
      const lines = homes.flatMap(h => h.log());
      assert(lines.length, 'no log lines at all');
      const bad = lines.find(l => !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:?\d\d)? \S/.test(l.line));
      assert(!bad, `bad line: ${bad?.line}`);
      return `${lines.length} lines`;
    },
  });
} finally {
  await Promise.all(homes.map(async h => {
    try { await h.stop(); } catch (e) { notes.push(`cleanup: stop failed for ${h.dir}: ${e.message}`); }
    try { fs.rmSync(h.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch (e) { notes.push(`cleanup: could not remove ${h.dir}: ${e.code}`); }
  }));
  notes.forEach(n => console.log(n));
  console.log(`${tests.length + 2 - failed}/${tests.length + 2} passed in ${((Date.now() - started) / 1000).toFixed(1)}s`);
  process.exit(failed ? 1 : 0);
}
