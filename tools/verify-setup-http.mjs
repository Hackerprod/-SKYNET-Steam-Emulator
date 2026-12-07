// Real-server check of the first-run setup (loopback, scratch data root, spare ports). Never touches a running server or real data.
// Usage: node tools/verify-setup-http.mjs <build-dir> <scratch-dir> [wwwroot-dir]
//   <build-dir>   output of `dotnet build -o` for "SKYNET server"
//   <scratch-dir> empty folder; a copy of the build, the data root and the logs go here
import fs from 'fs';
import path from 'path';
import { spawn, spawnSync } from 'child_process';
import { fileURLToPath } from 'url';

const buildDir = path.resolve(process.argv[2] ?? '');
const scratch = path.resolve(process.argv[3] ?? '');
const wwwroot = path.resolve(process.argv[4] ?? path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'SKYNET server', 'wwwroot'));
if (!fs.existsSync(path.join(buildDir, 'SKYNET server.dll'))) { console.error('build dir has no SKYNET server.dll'); process.exit(2); }
if (fs.existsSync(path.join(scratch, 'data')) || fs.existsSync(path.join(scratch, 'site'))) { console.error('scratch dir must be empty'); process.exit(2); }

const PORT = 27991;
const base = `http://127.0.0.1:${PORT}`;
const site = path.join(scratch, 'site');
const dataRoot = path.join(scratch, 'data');
fs.mkdirSync(scratch, { recursive: true });
fs.cpSync(buildDir, site, { recursive: true });
fs.cpSync(wwwroot, path.join(site, 'wwwroot'), { recursive: true });
fs.rmSync(path.join(site, 'Data'), { recursive: true, force: true });
fs.cpSync(path.join(buildDir, 'Data'), path.join(site, 'Data'), { recursive: true });
const settings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
settings.Urls = `http://0.0.0.0:${PORT}`;
settings.Discovery.Enabled = false;
settings.NetRelay.Port = 27992;
settings.Sdr.RelayPort = 28991;
settings.GameCoordinator.Dota.Dedicated.Enabled = false;
fs.writeFileSync(path.join(site, 'appsettings.json'), JSON.stringify(settings, null, 2));

let failures = 0;
const check = (ok, name, extra = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${ok || !extra ? '' : ' :: ' + extra}`); if (!ok) failures++; };
const sleep = ms => new Promise(r => setTimeout(r, ms));

let child = null; let output = '';
async function start(label) {
  output = '';
  child = spawn('dotnet', ['SKYNET server.dll'], {
    cwd: site, stdio: ['ignore', 'pipe', 'pipe'],
    env: { ...process.env, DOTNET_ROLL_FORWARD: 'Major', Data__Root: dataRoot, SKYNET_DATA_ROOT: dataRoot, ASPNETCORE_ENVIRONMENT: 'Production', DOTNET_gcServer: '0' }
  });
  child.stdout.on('data', d => { output += d; }); child.stderr.on('data', d => { output += d; });
  for (let i = 0; i < 200; i++) {
    if (/Now listening on/.test(output) && /Application started/.test(output)) { await sleep(300); return; }
    if (child.exitCode !== null) throw new Error(`server (${label}) exited: ${output.slice(-1500)}`);
    await sleep(200);
  }
  throw new Error(`server (${label}) did not start: ${output.slice(-1500)}`);
}
function stop() {
  if (!child) return;
  spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
  child = null;
}
process.on('exit', stop);

const codeFile = path.join(dataRoot, 'setup-code.txt');

// A tiny cookie jar: name -> value, and the raw Set-Cookie lines of the last response.
const jar = new Map();
let lastSetCookies = [];
async function req(method, url, { headers = {}, body, redirect = 'manual', cookies = true } = {}) {
  const h = { ...headers };
  if (cookies && jar.size) h.cookie = [...jar].map(([k, v]) => `${k}=${v}`).join('; ');
  const res = await fetch(base + url, { method, headers: h, body, redirect });
  lastSetCookies = res.headers.getSetCookie();
  for (const line of lastSetCookies) {
    const [pair] = line.split(';'); const i = pair.indexOf('='); const name = pair.slice(0, i).trim(); const value = pair.slice(i + 1).trim();
    if (/expires=Thu, 01 Jan 1970/i.test(line) || value === '') jar.delete(name); else jar.set(name, value);
  }
  const text = await res.text();
  return { status: res.status, text, headers: res.headers, setCookies: lastSetCookies, location: res.headers.get('location') };
}
const form = o => new URLSearchParams(o).toString();
const FORM = { 'content-type': 'application/x-www-form-urlencoded' };
const tokenOf = html => /name="__RequestVerificationToken"[^>]*value="([^"]+)"/.exec(html)?.[1];
const post = (url, fields, token) => req('POST', url, { headers: { ...FORM, ...(token ? { RequestVerificationToken: token, 'X-Requested-With': 'XMLHttpRequest' } : {}) }, body: form(fields) });
// A POST that carries every cookie of the jar except the setup session (the antiforgery pair stays, so only the session is missing).
const postBare = (url, fields, token) => fetch(base + url, { method: 'POST', headers: { ...FORM, cookie: [...jar].filter(([k]) => k !== 'skynet_setup').map(([k, v]) => `${k}=${v}`).join('; '), ...(token ? { RequestVerificationToken: token, 'X-Requested-With': 'XMLHttpRequest' } : {}) }, body: form(fields), redirect: 'manual' });
// A minimal Dota install (dota2.exe, steam.inf, and a version 1 pak01_dir.vpk whose two text files sit in the preload area).
function makeFakeDota(root) {
  const exe = path.join(root, 'game', 'bin', 'win64', 'dota2.exe');
  fs.mkdirSync(path.dirname(exe), { recursive: true }); fs.mkdirSync(path.join(root, 'game', 'dota'), { recursive: true });
  fs.writeFileSync(exe, 'x'); fs.writeFileSync(path.join(root, 'game', 'dota', 'steam.inf'), 'ClientVersion=5000\nVersionDate=Jan 01 2026\n');
  const parts = [Buffer.from('txt\0')];
  for (const [dir, name, text] of [['scripts/items', 'items_game', '"items_game"\n{\n\t"items"\n\t{\n\t}\n}\n'], ['scripts/npc', 'npc_heroes', '"DOTAHeroes"\n{\n\t"npc_dota_hero_antimage"\n\t{\n\t\t"HeroID"\t"1"\n\t}\n}\n']]) {
    const body = Buffer.from(text); const meta = Buffer.alloc(18);
    meta.writeUInt16LE(body.length, 4); meta.writeUInt16LE(0x7fff, 6); meta.writeUInt16LE(0xffff, 16);
    parts.push(Buffer.from(dir + '\0' + name + '\0'), meta, body, Buffer.from([0]));
  }
  parts.push(Buffer.from([0, 0]));
  const tree = Buffer.concat(parts); const head = Buffer.alloc(12);
  head.writeUInt32LE(0x55aa1234, 0); head.writeUInt32LE(1, 4); head.writeUInt32LE(tree.length, 8);
  fs.writeFileSync(path.join(root, 'game', 'dota', 'pak01_dir.vpk'), Buffer.concat([head, tree]));
  return exe;
}
const json = r => { try { return JSON.parse(r.text); } catch { return null; } };

try {
  // ============================ run 1: pending server, no code anywhere, session cookie =====================
  fs.mkdirSync(dataRoot, { recursive: true });
  fs.writeFileSync(codeFile, 'stale code from an earlier version');
  await start('run 1');
  for (let i = 0; i < 25 && !/Finish the first-run setup at: /.test(output); i++) await sleep(200); // the line is logged by the ApplicationStarted callback, which can run just after the ready line
  const url = /Finish the first-run setup at: (.*)/.exec(output)?.[1] ?? '';
  check(url.includes(`http://localhost:${PORT}/setup`), 'startup prints http://localhost:<port>/setup from the listen address', url);
  check(!/0\.0\.0\.0/.test(url), 'printed URLs never contain 0.0.0.0');
  check(/Data root: /.test(output), 'startup logs the resolved data root');
  check(!/setup code/i.test(output) && !fs.existsSync(codeFile), 'no code is logged or written, and a leftover setup-code.txt was deleted at start');

  for (const p of ['/', '/login', '/register', '/admin', '/Users', '/Games']) {
    const r = await req('GET', p, { cookies: false });
    check(r.status === 302 && /\/setup$/i.test(r.location ?? ''), `GET ${p} redirects to /setup while pending`, `${r.status} ${r.location}`);
  }
  check((await req('POST', '/login', { headers: FORM, body: form({ Username: 'Hackerprod', Password: 'Steam2026' }), cookies: false })).status === 404, 'POST /login => 404 while pending');
  check((await req('POST', '/register', { headers: FORM, body: form({ Username: 'x', Password: 'y', ConfirmPassword: 'y' }), cookies: false })).status === 404, 'POST /register => 404 while pending (no registration, no admin takeover)');
  check((await req('GET', '/api/netrelay/info', { cookies: false })).status === 200, '/api/* passes while pending');
  const mcp = await req('GET', '/mcp', { cookies: false });
  check(mcp.status !== 302 && mcp.status !== 404, '/mcp passes while pending', String(mcp.status));
  check((await req('GET', '/css/base.css', { cookies: false })).status === 200 && (await req('GET', '/js/setup-wizard.js', { cookies: false })).status === 200, 'static files pass');
  check((await req('GET', '/SETUP', { cookies: false })).status === 200, 'the path match is case-insensitive');
  // Web language: /lang is reachable while the wizard is pending, sets only a local redirect and a cookie, and the wizard renders in that language.
  const langSet = await req('GET', '/lang?lang=es&returnUrl=%2Fsetup', { cookies: false });
  check(langSet.status === 302 && langSet.location === '/setup' && langSet.setCookies.some(c => /^skynet_lang=es;/i.test(c) && /samesite=lax/i.test(c)), '/lang passes while pending, sets the cookie and redirects locally', `${langSet.status} ${langSet.location}`);
  check((await req('GET', '/lang?lang=es&returnUrl=%2F%2Fevil.example', { cookies: false })).location === '/', '/lang refuses a protocol-relative return URL while pending');
  const setupEs = await req('GET', '/setup', { headers: { cookie: 'skynet_lang=es' }, cookies: false });
  const setupEn = await req('GET', '/setup', { headers: { cookie: 'skynet_lang=en', 'accept-language': 'es-MX' }, cookies: false });
  check(setupEs.status === 200 && setupEs.text.includes('<html lang="es">') && setupEn.text.includes('<html lang="en">'), 'the wizard follows the language cookie over Accept-Language');

  // Without a session the handlers refuse; a cross-site style POST (no cookie) cannot run them.
  const page = await req('GET', '/setup', { cookies: false });
  const token1 = tokenOf(page.text);
  const sessionLine = page.setCookies.find(c => c.startsWith('skynet_setup='));
  check(page.status === 200 && !!token1, 'GET /setup => 200 with an antiforgery token');
  check(!!sessionLine && /httponly/i.test(sessionLine) && /samesite=strict/i.test(sessionLine) && /path=\/setup/i.test(sessionLine) && /max-age=3600/i.test(sessionLine) && !/;\s*secure/i.test(sessionLine), 'GET /setup issues the setup session cookie: HttpOnly, SameSite=Strict, Path=/setup, 60 minutes, no Secure over http', sessionLine);
  check(page.text.includes('id="startBtn"') && page.text.includes('id="adminForm"') && page.text.includes('id="dotaLoadItems"') && page.text.includes('id="dotaBrowse"') && !page.text.includes('dotaExeInput') && page.text.includes('id="step-5"') && !page.text.includes('id="step-6"'), 'the page is the wizard: summary, administrator, network, Dota, review (5 steps)');
  check(!/codeInput|codeForm|setup code/i.test(page.text), 'the page has no code field or mention');
  check(!/dota2\.exe"|\\steamapps|"hostIps"|\b(?:10|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d+\.\d+\.\d+\b/.test(page.text), 'the page holds no host IP chips or configuration value (they come from ?handler=Init)');
  check(page.headers.get('cache-control')?.includes('no-store') === true, 'the setup page is no-store');
  check((await req('GET', '/setup?handler=Init', { cookies: false })).status === 401, '?handler=Init without a session => 401, no data');
  check((await postBare('/setup?handler=Validate', { step: 'admin', username: 'a' }, token1)).status === 401, 'Validate without the session cookie => 401');
  check((await postBare('/setup?handler=Finish', { username: 'owner', password: 'correct horse battery', confirm: 'correct horse battery' }, token1)).status === 401, 'Finish without the session cookie => 401');
  check((await req('POST', '/setup?handler=Verify', { headers: { ...FORM, RequestVerificationToken: token1 }, body: form({ code: 'AAAA-AAAA' }), cookies: false })).status !== 200, 'the Verify handler no longer exists');

  // With the cookie the handlers work.
  check((await req('GET', '/setup?handler=Init')).status === 200, '?handler=Init with the session => 200');
  const big = await post('/setup?handler=Validate', { step: 'admin', username: 'A'.repeat(40000) }, token1);
  check(big.status === 413, 'a body over 16 KB to /setup => 413', String(big.status));
  const chunked = await fetch(base + '/setup?handler=Validate', { method: 'POST', headers: { ...FORM, RequestVerificationToken: token1, cookie: [...jar].map(([k, v]) => `${k}=${v}`).join('; ') }, duplex: 'half', body: new ReadableStream({ start(c) { c.enqueue(new TextEncoder().encode('step=admin&username=' + 'A'.repeat(40000))); c.close(); } }) });
  check(chunked.status === 413, 'a chunked body over 16 KB => 413', String(chunked.status));
  await sleep(300);
  check(!/BadHttpRequestException|Unhandled exception/i.test(output), 'oversized bodies are not logged as unhandled errors');
  // The Dota step: session required, bounded, applied at once.
  check((await postBare('/setup?handler=DotaPath', { exe: 'x' }, token1)).status === 401 && (await postBare('/setup?handler=DotaItems', {}, token1)).status === 401, 'DotaPath and DotaItems without the session cookie => 401');
  const bareGet = u => fetch(base + u, { headers: { cookie: [...jar].filter(([k]) => k !== 'skynet_setup').map(([k, v]) => `${k}=${v}`).join('; ') }, redirect: 'manual' });
  check((await bareGet('/setup?handler=DotaBrowse&path=')).status === 401 && (await bareGet('/setup?handler=DotaDetect')).status === 401, 'DotaBrowse and DotaDetect without the session cookie => 401');
  const drives = json(await req('GET', '/setup?handler=DotaBrowse&path='));
  check(drives?.success === true && Array.isArray(drives.entries) && drives.entries.every(e => e.type === 'drive') && drives.entries.length > 0, 'DotaBrowse with the session lists the drives, like the admin browser');
  const tooLong = await req('GET', '/setup?handler=DotaBrowse&path=' + encodeURIComponent('a'.repeat(600)));
  check(tooLong.status === 400 && json(tooLong)?.success === false, 'DotaBrowse with a path over 520 characters => 400', String(tooLong.status));
  const bogus = await req('GET', '/setup?handler=DotaBrowse&path=' + encodeURIComponent('\\\\?\\nul:'));
  check(bogus.status === 400 || bogus.status === 200, 'DotaBrowse with a device-like path does not fail with a server error', String(bogus.status));
  const detect = json(await req('GET', '/setup?handler=DotaDetect'));
  check(detect?.success === true && (detect.exe === null || /dota2\.exe$/i.test(detect.exe)), 'DotaDetect with the session only suggests a dota2.exe (or null), and saves nothing', JSON.stringify(detect));
  const dotaBad = await post('/setup?handler=DotaPath', { exe: path.join(scratch, 'nowhere', 'dota2.exe') }, token1);
  check(dotaBad.status === 400 && json(dotaBad)?.success === false && typeof json(dotaBad)?.message === 'string', 'DotaPath with a path that is not a dota2.exe => 400 with a message', `${dotaBad.status} ${dotaBad.text.slice(0, 120)}`);
  const dotaLong = await post('/setup?handler=DotaPath', { exe: 'a'.repeat(600) }, token1);
  check(dotaLong.status === 400, 'DotaPath with a path over 520 characters => 400', String(dotaLong.status));
  check((await post('/setup?handler=Validate', { step: 'admin', username: 'ab' }, null)).status === 400, 'POST without an antiforgery token => 400');
  check((await post('/setup?handler=Validate', { step: 'admin', username: 'ab' }, 'not-a-token')).status === 400, 'POST with a bad antiforgery token => 400');
  const reuse = await req('GET', '/setup');
  check(!reuse.setCookies.some(c => c.startsWith('skynet_setup=')), 'a request that already has a valid session is not given another one');
  check(!/correct horse/.test(output), 'no password in the log');
  stop(); jar.clear();

  // ============================ run 2: session cookie, restart mid-wizard ====================================
  await start('run 2');
  check(!fs.existsSync(codeFile) && !/setup code/i.test(output), 'a second start prints no code and writes no code file');
  let pg = await req('GET', '/setup'); let token = tokenOf(pg.text);
  check(jar.has('skynet_setup'), 'GET /setup sets the setup cookie');
  const init = json(await req('GET', '/setup?handler=Init'));
  check(init?.success === true && Array.isArray(init.hostIps) && init.network && 'advertisedIp' in init.network && !('dedicatedEnabled' in init.network) && !('bindIp' in init.network) && !('portStart' in init.network) && !('steamCmd' in init), 'Init (with the session) returns the host IPs and the advertised IP only, no dedicated or steamcmd fields');
  const fakeExe = makeFakeDota(path.join(scratch, 'fake', 'dota 2 beta'));
  const browseFake = json(await req('GET', '/setup?handler=DotaBrowse&path=' + encodeURIComponent(path.dirname(fakeExe))));
  check(browseFake?.success === true && browseFake.entries.some(e => e.type === 'file' && /dota2\.exe$/i.test(e.name)) && browseFake.entries.every(e => ['file', 'dir', 'folder', 'drive'].includes(e.type)), 'DotaBrowse of a folder lists its dota2.exe as a file entry', JSON.stringify(browseFake)?.slice(0, 200));
  const dotaOk = json(await post('/setup?handler=DotaPath', { exe: fakeExe }, token));
  check(dotaOk?.success === true && dotaOk.clientVersion === 5000, 'DotaPath with a valid dota2.exe => success and the version detected from steam.inf', JSON.stringify(dotaOk));
  const itemsOk = json(await post('/setup?handler=DotaItems', {}, token));
  check(itemsOk?.success === true && itemsOk.heroCount === 1 && typeof itemsOk.itemCount === 'number', 'DotaItems loads the catalog of that folder (counts returned)', JSON.stringify(itemsOk));
  check((await post('/setup?handler=Finish', { username: 'owner', password: 'correct horse battery', confirm: 'correct horse battery' }, null)).status === 400, 'Finish without an antiforgery token => 400');
  check(json(await post('/setup?handler=Validate', { step: 'admin', username: 'owner', password: 'Steam2026', confirm: 'Steam2026' }, token))?.errors?.password !== undefined, 'the old default password is refused by the rules');
  stop();

  await start('run 3 (restart mid-wizard)');
  const oldCookie = jar.get('skynet_setup');
  check((await req('GET', '/setup?handler=Init')).status === 401, 'after a restart the old setup cookie no longer works: Init => 401');
  jar.clear(); jar.set('skynet_setup', oldCookie);
  pg = await req('GET', '/setup'); token = tokenOf(pg.text);
  check(pg.status === 200 && pg.setCookies.some(c => c.startsWith('skynet_setup=')) && jar.get('skynet_setup') !== oldCookie, 'opening the page with the stale cookie issues a fresh session');
  check((await req('GET', '/setup?handler=Init')).status === 200, '...and Init works with it');
  const cookieA = jar.get('skynet_setup');

  // two parallel Finish requests (two valid usernames): exactly one wins
  const mk = name => ({ username: name, password: 'correct horse battery', confirm: 'correct horse battery', networkChanged: '1', advertisedIp: name === 'alpha' ? '10.77.0.1' : '10.77.0.2' });
  const hdr = { ...FORM, RequestVerificationToken: token, 'X-Requested-With': 'XMLHttpRequest', cookie: [...jar].map(([k, x]) => `${k}=${x}`).join('; ') };
  const pair = await Promise.all(['alpha', 'bravo'].map(n => fetch(base + '/setup?handler=Finish', { method: 'POST', headers: hdr, body: form(mk(n)), redirect: 'manual' })));
  const statuses = pair.map(r => r.status).sort();
  check(statuses[0] === 200 && statuses[1] === 404, 'two parallel Finish requests: one 200, one 404', statuses.join(','));
  const winnerRes = pair.find(r => r.status === 200);
  const winnerCookies = winnerRes.headers.getSetCookie();
  const web = winnerCookies.find(c => c.startsWith('skynet_web_token='));
  check(!!web && /httponly/i.test(web) && /samesite=lax/i.test(web) && !/;\s*secure/i.test(web) && /expires=/i.test(web), 'admin cookie: HttpOnly, SameSite=Lax, no Secure over http, Expires set', web);
  const exp = /expires=([^;]+)/i.exec(web)?.[1];
  const hours = exp ? (Date.parse(exp) - Date.now()) / 3600000 : 0;
  check(hours > 11 && hours < 12.1, 'admin cookie lasts 12 hours (Login\'s, not Register\'s 14 days)', hours.toFixed(2));
  const cleared = winnerCookies.find(c => c.startsWith('skynet_setup='));
  check(!!cleared && /expires=Thu, 01 Jan 1970|max-age=0/i.test(cleared), 'the setup cookie is expired by Finish');
  const winner = json({ text: await winnerRes.text() });
  check(winner?.success === true && winner.redirect === '/admin', 'Finish answers {success, redirect:/admin}');
  const webValue = /skynet_web_token=([^;]+)/.exec(web)[1];
  check(!fs.existsSync(codeFile), 'no setup-code.txt exists after Finish');
  const appsettings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
  const adv = appsettings.Server.AdvertisedIp;
  check(['10.77.0.1', '10.77.0.2'].includes(adv) && appsettings.GameCoordinator.Dota.Dedicated.Enabled === false, 'the (scratch) appsettings.json holds the winner\'s network settings', adv);

  // after completion: the page redirects home, everything else under /setup does not exist
  for (const p of ['/setup', '/setup?x=1', '/setup/']) {
    const r = await req('GET', p, { cookies: false });
    check(r.status === 302 && r.location === '/', `GET ${p} => 302 /  after completion`, `${r.status} ${r.location}`);
  }
  const withCookie = await fetch(base + '/setup', { headers: { cookie: `skynet_setup=${cookieA}` }, redirect: 'manual' });
  check(withCookie.status === 302 && withCookie.headers.get('location') === '/', 'GET /setup with the old setup cookie => 302 /');
  jar.clear();
  for (const m of ['POST', 'PUT', 'DELETE', 'PATCH']) {
    const r = await req(m, '/setup', { headers: FORM, body: '', cookies: false });
    check(r.status === 404, `/setup ${m} => 404 after completion`, String(r.status));
  }
  for (const p of ['/setup?handler=Status', '/setup?handler=Init', '/setup/anything']) check((await req('GET', p, { cookies: false })).status === 404, `${p} => 404`);
  const replay = await fetch(base + '/setup?handler=Finish', { method: 'POST', headers: { ...FORM, cookie: `skynet_setup=${cookieA}` }, body: form(mk('charlie')) });
  check(replay.status === 404, 'replaying the old setup cookie on Finish => 404');
  for (const u of ['/setup?handler=DotaBrowse&path=', '/setup?handler=DotaDetect']) {
    const r = await fetch(base + u, { headers: { cookie: `skynet_setup=${cookieA}` } });
    check(r.status === 404, `replaying the old setup cookie on ${u.split('&')[0]} => 404`, String(r.status));
  }
  for (const h of ['DotaPath', 'DotaItems']) {
    const r = await fetch(base + `/setup?handler=${h}`, { method: 'POST', headers: { ...FORM, cookie: `skynet_setup=${cookieA}` }, body: form({ exe: fakeExe }) });
    check(r.status === 404, `replaying the old setup cookie on ${h} => 404`, String(r.status));
  }
  const adminPage = await fetch(base + '/admin', { headers: { cookie: `skynet_web_token=${webValue}` }, redirect: 'manual' });
  check(adminPage.status === 200, '/admin is reachable with the new admin cookie', String(adminPage.status));
  const home = await req('GET', '/', { cookies: false });
  check(home.status === 302 && home.location === '/login', '/ is served again by the normal pipeline (anonymous => /login, not /setup)', `${home.status} ${home.location}`);
  const badLogin = await req('GET', '/login', { cookies: false }); const t = tokenOf(badLogin.text);
  const loginDefault = await req('POST', '/login', { headers: { ...FORM, RequestVerificationToken: t, 'X-Requested-With': 'XMLHttpRequest' }, body: form({ Username: 'Hackerprod', Password: 'Steam2026' }) });
  check(json(loginDefault)?.success === false, 'the old default account Hackerprod / Steam2026 does not exist');
  const regAfter = await post('/register', { Username: 'bob', Password: 'pw', ConfirmPassword: 'pw' }, tokenOf((await req('GET', '/register')).text));
  check(json(regAfter)?.success === true, 'registration works again after setup');
  stop(); jar.clear();

  // ============================ run 4: restart after completion =============================================
  fs.writeFileSync(codeFile, 'stale code from an earlier version');
  await start('run 4');
  check(!fs.existsSync(codeFile), 'a start with an administrator deletes a leftover setup-code.txt');
  const gone = await req('GET', '/setup', { cookies: false });
  check(gone.status === 302 && gone.location === '/' && (await req('GET', '/login', { cookies: false })).status === 200, '/setup keeps redirecting to / and /login is served after a restart');
  check((await req('GET', '/lang?lang=es&returnUrl=%2Flogin', { cookies: false })).location === '/login', '/lang keeps working once the setup is done');
  pg = await req('GET', '/login', { cookies: false });
  const lg = await req('POST', '/login', { headers: { ...FORM, RequestVerificationToken: tokenOf(pg.text), 'X-Requested-With': 'XMLHttpRequest' }, body: form({ Username: 'alpha', Password: 'correct horse battery' }) });
  const lg2 = await req('POST', '/login', { headers: { ...FORM, RequestVerificationToken: tokenOf(pg.text), 'X-Requested-With': 'XMLHttpRequest' }, body: form({ Username: 'bravo', Password: 'correct horse battery' }) });
  check(json(lg)?.success === true || json(lg2)?.success === true, 'the administrator persisted and can log in after a restart');
} catch (e) {
  console.error(e);
  failures++;
} finally {
  stop();
}
console.log(failures === 0 ? 'HTTP setup check passed.' : `HTTP setup check FAILED (${failures}).`);
process.exit(failures === 0 ? 0 : 1);
