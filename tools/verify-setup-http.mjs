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
const currentCode = () => /Setup code: ([A-Z0-9]{4}-[A-Z0-9]{4})/.exec(output)?.[1];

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
const json = r => { try { return JSON.parse(r.text); } catch { return null; } };

try {
  // ============================ run 1: nothing before the code, redirects, limits ============================
  await start('run 1');
  const url = /Finish the first-run setup at: (.*)/.exec(output)?.[1] ?? '';
  check(url.includes(`http://localhost:${PORT}/setup`), 'startup prints http://localhost:<port>/setup from the listen address', url);
  check(!/0\.0\.0\.0/.test(url), 'printed URLs never contain 0.0.0.0');
  check(/Data root: /.test(output), 'startup logs the resolved data root');
  const code1 = currentCode();
  check(!!code1 && fs.existsSync(codeFile) && fs.readFileSync(codeFile, 'utf8').includes(code1), 'the code is in the console and in <dataRoot>\\setup-code.txt');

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

  const page = await req('GET', '/setup');
  const token1 = tokenOf(page.text);
  check(page.status === 200 && !!token1, 'GET /setup => 200 with an antiforgery token');
  check(page.text.includes('codeInput') && !page.text.includes('usernameInput') && !page.text.includes('advertisedInput') && !page.text.includes('id="step-2"'), 'before the code the page is only the step-1 shell');
  check(!/dota2\.exe"|\\steamapps|"hostIps"|\b(?:10|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d+\.\d+\.\d+\b/.test(page.text), 'before the code the page holds no host IP chips or configuration value');
  check(page.headers.get('cache-control')?.includes('no-store') === true, 'the setup page is no-store');
  const st = json(await req('GET', '/setup?handler=Status'));
  check(st?.verified === false, 'Status before the code => {verified:false}');
  for (const h of ['Init']) {
    const r = await req('GET', `/setup?handler=${h}`);
    check(r.status === 401 && !/dota|hostIps|advertised/i.test(r.text), `?handler=${h} before the code => 401, no data`);
  }
  check((await post('/setup?handler=Validate', { step: 'admin', username: 'a' }, token1)).status === 401, 'Validate before the code => 401');
  check((await post('/setup?handler=Finish', { username: 'owner', password: 'correct horse battery', confirm: 'correct horse battery' }, token1)).status === 401, 'Finish before the code => 401');

  const big = await post('/setup?handler=Verify', { code: 'A'.repeat(40000) }, token1);
  check(big.status === 413, 'a body over 16 KB to /setup => 413', String(big.status));
  const chunked = await fetch(base + '/setup?handler=Verify', { method: 'POST', headers: { ...FORM, RequestVerificationToken: token1, cookie: [...jar].map(([k, v]) => `${k}=${v}`).join('; ') }, duplex: 'half', body: new ReadableStream({ start(c) { c.enqueue(new TextEncoder().encode('code=' + 'A'.repeat(40000))); c.close(); } }) });
  check(chunked.status === 413, 'a chunked body over 16 KB => 413', String(chunked.status));
  await sleep(300);
  check(!/BadHttpRequestException|Unhandled exception/i.test(output), 'oversized bodies are not logged as unhandled errors');
  check((await post('/setup?handler=Verify', { code: code1 }, null)).status === 400, 'POST without an antiforgery token => 400');
  check((await post('/setup?handler=Verify', { code: code1 }, 'not-a-token')).status === 400, 'POST with a bad antiforgery token => 400');
  for (let i = 0; i < 5; i++) {
    const r = await post('/setup?handler=Verify', { code: `ZZZZ-ZZZ${i + 2}` }, token1);
    check(r.status === 400 && !jar.has('skynet_setup'), `wrong code #${i + 1} => 400, no setup cookie`);
  }
  const blocked = await post('/setup?handler=Verify', { code: code1 }, token1);
  check(blocked.status === 429 && !jar.has('skynet_setup'), '6th attempt with the CORRECT code => 429 (blocked)', String(blocked.status));
  check(currentCode() === code1, 'the failed attempts did not rotate the code');
  check(!/correct horse/.test(output), 'no password in the log');
  stop(); jar.clear();

  // ============================ run 2: verify, cookies, restart mid-wizard ===================================
  await start('run 2');
  const code2 = currentCode();
  check(code2 !== code1, 'a new start has a new code');
  let pg = await req('GET', '/setup'); let token = tokenOf(pg.text);
  const v = await post('/setup?handler=Verify', { code: code2.toLowerCase().replace('-', ' ') }, token);
  check(v.status === 200 && json(v)?.verified === true, 'the right code (any case, dash or space) is accepted');
  const setupCookie = v.setCookies.find(c => c.startsWith('skynet_setup='));
  check(!!setupCookie && /httponly/i.test(setupCookie) && /samesite=strict/i.test(setupCookie) && /path=\/setup/i.test(setupCookie) && !/;\s*secure/i.test(setupCookie), 'setup cookie: HttpOnly, SameSite=Strict, Path=/setup, no Secure over http', setupCookie);
  pg = await req('GET', '/setup'); token = tokenOf(pg.text);
  check(pg.text.includes('id="step-2"') && pg.text.includes('advertisedInput'), 'with the setup session the page renders steps 2-5');
  check(!/[A-Za-z]:\\|steamapps|"hostIps"/.test(pg.text), '...but still embeds no Dota path or addresses (they come from ?handler=Init)');
  const init = json(await req('GET', '/setup?handler=Init'));
  check(init?.success === true && Array.isArray(init.hostIps) && init.network && 'advertisedIp' in init.network && 'dedicatedEnabled' in init.network, 'Init (with the session) returns host IPs and the current configuration');
  check(json(await req('GET', '/setup?handler=Status'))?.verified === true, 'Status with the session => {verified:true}');
  check((await post('/setup?handler=Finish', { username: 'owner', password: 'correct horse battery', confirm: 'correct horse battery' }, null)).status === 400, 'Finish without an antiforgery token => 400');
  check(json(await post('/setup?handler=Validate', { step: 'admin', username: 'owner', password: 'Steam2026', confirm: 'Steam2026' }, token))?.errors?.password !== undefined, 'the old default password is refused by the rules');
  const staleSetup = jar.get('skynet_setup');
  stop();

  await start('run 3 (restart mid-wizard)');
  const code3 = currentCode();
  check(code3 && code3 !== code2, 'after a restart a new code is printed');
  pg = await req('GET', '/setup'); token = tokenOf(pg.text);
  check(pg.status === 200 && !pg.text.includes('id="step-2"') && json(await req('GET', '/setup?handler=Status'))?.verified === false, 'the old setup cookie no longer works: the UI is back at step 1');
  check((await req('GET', '/setup?handler=Init')).status === 401, '...and Init => 401');
  const v3 = await post('/setup?handler=Verify', { code: code3 }, token);
  check(v3.status === 200, 'the new code is accepted');
  const second = await post('/setup?handler=Verify', { code: code3 }, token);
  check(second.status === 200, 'a second verification replaces the session (same browser keeps working)');
  const cookieA = jar.get('skynet_setup');

  // two parallel Finish requests (two valid usernames): exactly one wins
  pg = await req('GET', '/setup'); token = tokenOf(pg.text);
  const mk = name => ({ username: name, password: 'correct horse battery', confirm: 'correct horse battery', networkChanged: '1', advertisedIp: name === 'alpha' ? '10.77.0.1' : '10.77.0.2', dedicatedEnabled: '0' });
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
  check(!fs.existsSync(codeFile), 'setup-code.txt is deleted at Finish');
  const appsettings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
  const adv = appsettings.Server.AdvertisedIp;
  check(['10.77.0.1', '10.77.0.2'].includes(adv) && appsettings.GameCoordinator.Dota.Dedicated.Enabled === false, 'the (scratch) appsettings.json holds the winner\'s network settings', adv);

  // after completion
  const html = await req('GET', '/setup', { cookies: false });
  jar.clear();
  for (const m of ['GET', 'POST', 'PUT', 'DELETE', 'PATCH']) {
    const r = await req(m, '/setup', { headers: m === 'GET' ? {} : FORM, body: m === 'GET' ? undefined : '', cookies: false });
    check(r.status === 404, `/setup ${m} => 404 after completion`, String(r.status));
  }
  check(html.status === 404, 'GET /setup => 404 after completion');
  for (const p of ['/setup?handler=Status', '/setup?handler=Init', '/setup/anything']) check((await req('GET', p, { cookies: false })).status === 404, `${p} => 404`);
  const replay = await fetch(base + '/setup?handler=Finish', { method: 'POST', headers: { ...FORM, cookie: `skynet_setup=${cookieA}` }, body: form(mk('charlie')) });
  check(replay.status === 404, 'replaying the old setup cookie on Finish => 404');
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
  await start('run 4');
  check(!/Setup code:/.test(output) && !fs.existsSync(codeFile), 'a start with an administrator prints no code and writes no code file');
  check((await req('GET', '/setup', { cookies: false })).status === 404 && (await req('GET', '/login', { cookies: false })).status === 200, '/setup stays 404 and /login is served after a restart');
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
