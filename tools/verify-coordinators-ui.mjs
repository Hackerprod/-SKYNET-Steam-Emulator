// Browser check of the "Game coordinators" section of the admin page (/admin#coordinators) on a scratch server (fresh data root, spare port).
// It runs the first-run wizard to get an administrator, adds a scratch coordinator folder whose descriptor fields contain HTML, then checks:
// gating (anonymous), antiforgery, the nav (no coordinators entry), the section at 360/412/768/1280 (no horizontal scroll, tap targets),
// escaping of descriptor fields, the disable confirmation (Escape / Cancel / confirm), the 5 s refresh, and that the other sections still work.
// Usage: node tools/verify-coordinators-ui.mjs <build-dir> <scratch-dir> <out-dir> <puppeteer-core-dir> [chrome.exe]
import fs from 'fs';
import path from 'path';
import { createRequire } from 'module';
import { spawn, spawnSync } from 'child_process';
import { fileURLToPath } from 'url';

const [buildArg, scratchArg, outArg, ppArg, chromeArg] = process.argv.slice(2);
const buildDir = path.resolve(buildArg ?? ''); const scratch = path.resolve(scratchArg ?? ''); const out = path.resolve(outArg ?? '');
const require = createRequire(import.meta.url);
const puppeteer = require(path.resolve(ppArg ?? '', 'node_modules', 'puppeteer-core'));
const chrome = chromeArg ?? 'C:/Program Files/Google/Chrome/Application/chrome.exe';
const wwwroot = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'SKYNET server', 'wwwroot');
fs.mkdirSync(out, { recursive: true });

const PORT = 27991; const base = `http://127.0.0.1:${PORT}`;
const site = path.join(scratch, 'site');
if (fs.existsSync(scratch)) { console.error('scratch must not exist'); process.exit(2); }
fs.mkdirSync(scratch, { recursive: true });
fs.cpSync(buildDir, site, { recursive: true });
fs.cpSync(wwwroot, path.join(site, 'wwwroot'), { recursive: true });
const settings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
Object.assign(settings, { Urls: `http://0.0.0.0:${PORT}` });
settings.Discovery.Enabled = false; settings.NetRelay.Port = 27992; settings.Sdr.RelayPort = 28991; settings.GameCoordinator.Dota.Dedicated.Enabled = false;
fs.writeFileSync(path.join(site, 'appsettings.json'), JSON.stringify(settings, null, 2));

// A coordinator whose descriptor fields are HTML: they must be shown as text.
const XSS_NAME = '<img src=x onerror="window.__xss=1">Evil <b>bold</b>';
const evil = path.join(site, 'GC', '4242');
fs.mkdirSync(evil, { recursive: true });
fs.writeFileSync(path.join(evil, 'gc.json'), JSON.stringify({ appId: 4242, name: XSS_NAME, hostServices: ['<i>svc</i>'] }));
fs.writeFileSync(path.join(evil, 'main.ts'), 'export async function handle(): Promise<boolean> { return true; }\n');

const pageErrors = [];
let failures = 0; const check = (ok, name, extra = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${ok || !extra ? '' : ' :: ' + extra}`); if (!ok) failures++; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
let child = null; let output = '';
async function startServer() {
  const dataRoot = path.join(scratch, 'data');
  child = spawn('dotnet', ['SKYNET server.dll'], { cwd: site, stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, DOTNET_ROLL_FORWARD: 'Major', Data__Root: dataRoot, SKYNET_DATA_ROOT: dataRoot } });
  child.stdout.on('data', d => { output += d; }); child.stderr.on('data', d => { output += d; });
  for (let i = 0; i < 300; i++) { if (/Application started/.test(output)) { await sleep(300); return; } if (child.exitCode !== null) throw new Error('server exited ' + output.slice(-800)); await sleep(200); }
  throw new Error('server did not start');
}
const stopServer = () => { if (child) { spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' }); child = null; } };
process.on('exit', stopServer);
const code = () => /Setup code: ([A-Z0-9]{4}-[A-Z0-9]{4})/.exec(output)?.[1];
const shot = (page, name) => page.screenshot({ path: path.join(out, name + '.png'), fullPage: true });
const USER = 'owner.gc'; const PASS = 'correct horse battery';

const browser = await puppeteer.launch({ executablePath: chrome, headless: 'new', args: ['--no-sandbox', '--lang=en-US'] });
async function newPage(width, height = 900) {
  const page = await browser.newPage(); await page.setExtraHTTPHeaders({ 'Accept-Language': 'en-US,en;q=0.9' }); // the pages follow the browser language: pin English
  await page.setViewport({ width, height, deviceScaleFactor: 1, isMobile: width < 700, hasTouch: width < 700 });
  page.on('pageerror', e => pageErrors.push(String(e)));
  page.on('console', m => { if (m.type() === 'error' && !/401|400|429|404/.test(m.text())) pageErrors.push(m.text()); });
  return page;
}
async function sectionMetrics(page) {
  return page.evaluate(() => {
    const vw = document.documentElement.clientWidth;
    const root = document.getElementById('coordinators');
    const bad = [...root.querySelectorAll('*')].filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && (r.right > vw + 1 || r.left < -1) && !e.closest('.is-hidden') && !e.closest('#gcTableWrap'); }).slice(0, 5).map(e => e.tagName + '.' + String(e.className).slice(0, 40));
    const small = [...root.querySelectorAll('button, a, summary')].filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && !e.closest('.is-hidden') && r.height < 43.5; }).map(e => e.tagName + ':' + Math.round(e.getBoundingClientRect().height));
    const hidden = (id) => getComputedStyle(document.getElementById(id)).display === 'none';
    return { doc: document.documentElement.scrollWidth, vw, bad, small, cardsHidden: hidden('gcCards'), tableHidden: hidden('gcTableWrap') };
  });
}

try {
  await startServer();
  // ---- administrator through the wizard, then a real login
  const setup = await newPage(1280);
  await setup.goto(base + '/setup', { waitUntil: 'networkidle0' });
  await setup.type('#codeInput', code().replace('-', '').toLowerCase());
  await Promise.all([setup.waitForNavigation({ waitUntil: 'networkidle0' }), setup.keyboard.press('Enter')]);
  await setup.waitForSelector('#step-2:not([hidden])');
  await setup.type('#usernameInput', USER); await setup.type('#passwordInput', PASS); await setup.type('#confirmInput', PASS); await setup.keyboard.press('Enter');
  await setup.waitForSelector('#step-3:not([hidden])'); await sleep(500);
  await setup.click('#networkSkip'); await setup.waitForSelector('#step-4:not([hidden])');
  await setup.click('#finishBtn'); await setup.waitForSelector('#doneView:not(.is-hidden)');
  await setup.close();

  const page = await newPage(1280, 900);
  await page.goto(base + '/login', { waitUntil: 'networkidle0' });
  await page.type('input[name=Username]', USER); await page.type('input[name=Password]', PASS);
  await Promise.all([page.waitForNavigation(), page.click('button[type=submit]')]);

  // ---- gating without a session (after setup)
  const anon = await fetch(base + '/admin', { redirect: 'manual' });
  check(anon.status === 302 && /login/i.test(anon.headers.get('location') ?? ''), 'anonymous GET /admin redirects to the login');
  const anonState = await fetch(base + '/admin?handler=GcState', { headers: { 'X-Requested-With': 'XMLHttpRequest' }, redirect: 'manual' });
  check(anonState.status === 401 || anonState.status === 302, 'anonymous state request is refused', String(anonState.status));
  const anonPost = await fetch(base + '/admin?handler=GcSet', { method: 'POST', body: new URLSearchParams({ appId: '4242', enabled: 'false' }), redirect: 'manual' });
  check(anonPost.status === 401 || anonPost.status === 302, 'anonymous switch request is refused', String(anonPost.status));
  check((await fetch(base + '/admin/coordinators', { redirect: 'manual' })).status === 404, '/admin/coordinators no longer exists');

  // ---- nav: no coordinators entry, ten links, one row at the widths in between
  for (const width of [768, 820, 899, 1024, 1280]) {
    await page.setViewport({ width, height: 900 });
    await page.goto(base + '/admin', { waitUntil: 'networkidle0' });
    const nav = await page.evaluate(() => {
      const links = [...document.querySelectorAll('header nav a.shell-nav__link')].filter(a => a.getBoundingClientRect().width > 0);
      const nv = document.querySelector('header nav'); const r = nv.getBoundingClientRect(); const hd = document.querySelector('header').getBoundingClientRect();
      return { texts: links.map(a => a.textContent.trim()), tops: [...new Set(links.map(a => Math.round(a.getBoundingClientRect().top)))].length, over: nv.scrollWidth > nv.clientWidth + 1 || r.right > hd.right + 1, doc: document.documentElement.scrollWidth, vw: document.documentElement.clientWidth };
    });
    check(!nav.texts.some(t => /coordinators/i.test(t)) && nav.texts.length === 10 && nav.tops === 1 && !nav.over && nav.doc <= nav.vw, `nav @${width}: 10 links, no coordinators entry, one row, no overflow`, JSON.stringify(nav));
    if (width === 768 || width === 1280) await shot(page, `nav-${width}`);
  }

  // ---- the section at four widths
  await page.setViewport({ width: 1280, height: 900 });
  await page.goto(base + '/admin#coordinators', { waitUntil: 'networkidle0' });
  await page.waitForSelector('#gcRows tr[data-app="4242"]');
  const inView = await page.evaluate(() => { const r = document.getElementById('coordinators').getBoundingClientRect(); return r.top < innerHeight && r.bottom > 0; });
  check(inView, '/admin#coordinators brings the section into view');
  const text = await page.evaluate(() => document.getElementById('gcRows').innerText);
  check(text.includes('Evil') && text.includes('<img') && text.includes('<i>svc</i>'), 'descriptor fields are shown as text');
  check(await page.evaluate(() => !window.__xss && !document.querySelector('#coordinators img, #coordinators b, #coordinators i[class=""]')), 'descriptor HTML is not interpreted (no element, no script run)');
  check(await page.evaluate(() => !!document.querySelector('#gcRows tr[data-app="570"]')), 'the Dota coordinator is listed');
  check(await page.evaluate(() => [...document.querySelectorAll('#gcCards, #gcRows')].every(e => e.innerHTML.indexOf('<img') === -1)), 'no raw tag from a descriptor reaches the DOM');

  for (const width of [1280, 768, 412, 360]) {
    await page.setViewport({ width, height: 900, isMobile: width < 700, hasTouch: width < 700 });
    await page.goto(base + '/admin#coordinators', { waitUntil: 'networkidle0' });
    await page.waitForSelector('#gcRows tr[data-app="4242"]');
    const m = await sectionMetrics(page);
    const wantTable = width >= 768;
    check(m.doc <= m.vw && m.bad.length === 0, `section @${width}: no horizontal scroll`, JSON.stringify(m));
    check(wantTable ? (!m.tableHidden && m.cardsHidden) : (m.tableHidden && !m.cardsHidden), `section @${width}: ${wantTable ? 'table' : 'cards'}`, JSON.stringify(m));
    check(m.small.length === 0, `section @${width}: tap targets are at least 44px`, m.small.join(' '));
    await shot(page, `section-${width}`);
    await page.evaluate(() => scrollTo(0, 0));
    await shot(page, `admin-${width}`);
  }
  await page.setViewport({ width: 1280, height: 900 });

  // ---- antiforgery, strict parsing, confirmation, switch, refresh
  await page.goto(base + '/admin#coordinators', { waitUntil: 'networkidle0' });
  await page.waitForSelector('#gcRows tr[data-app="4242"]');
  const noToken = await page.evaluate(async () => (await fetch('?handler=GcSet', { method: 'POST', body: new URLSearchParams({ appId: '4242', enabled: 'false' }), headers: { 'X-Requested-With': 'XMLHttpRequest' } })).status);
  check(noToken === 400, 'a switch without the antiforgery token is 400', String(noToken));
  const strict = await page.evaluate(async () => {
    const t = document.querySelector('#gcTokenForm input[name="__RequestVerificationToken"]').value;
    const post = async (body) => { const r = await fetch('?handler=GcSet', { method: 'POST', body, headers: { RequestVerificationToken: t, 'X-Requested-With': 'XMLHttpRequest' } }); return r.json(); };
    const a = await post(new URLSearchParams({ appId: '4242', enabled: 'banana' }));
    const b = await post(new URLSearchParams({ appId: '31337', enabled: 'false' }));
    const c = await post(new URLSearchParams({ appId: '-1', enabled: 'false' }));
    return [a.success, b.success, c.success];
  });
  check(strict.every(x => x === false), 'malformed value and unknown app are refused', JSON.stringify(strict));
  const row = (id) => page.$(`#gcRows tr[data-app="${id}"] button`);
  const pillText = id => page.$eval(`#gcRows tr[data-app="${id}"]`, e => e.innerText);
  const modalOpen = () => page.$eval('#gcModal', e => !e.classList.contains('is-hidden'));

  await (await row(4242)).click();
  check(await modalOpen(), 'Disable asks for confirmation');
  await page.keyboard.press('Escape');
  check(!(await modalOpen()) && !/disabled/i.test(await pillText(4242)), 'Escape closes the confirmation and changes nothing');
  await (await row(4242)).click(); await page.click('#gcModalCancel');
  check(!(await modalOpen()) && !/disabled/i.test(await pillText(4242)), 'Cancel closes the confirmation and changes nothing');
  await shot(page, 'confirm-1280');
  await (await row(4242)).click(); await page.click('#gcModalOk');
  await page.waitForFunction(() => /disabled/i.test(document.querySelector('#gcRows tr[data-app="4242"]').innerText), { timeout: 8000 }).catch(async e => { console.log('DEBUG toast:', await page.evaluate(() => document.body.innerText.slice(-400)), output.slice(-600)); throw e; });
  check(true, 'confirming disables the coordinator and the status changes without a reload');
  check(!/disabled/i.test(await pillText(570)), 'the other coordinator is untouched');
  await (await page.$('#gcChanges summary')).click();
  check(/disabled/i.test(await page.$eval('#gcChangeList', e => e.textContent)) && /owner\.gc/.test(await page.$eval('#gcChangeList', e => e.textContent)), 'the recent changes list shows the change and the actor');
  await shot(page, 'changes-1280');

  // refresh: another session enables it again; this page must follow within a few seconds without any action
  const other = await newPage(1280);
  await other.goto(base + '/login', { waitUntil: 'networkidle0' });
  await other.type('input[name=Username]', USER); await other.type('input[name=Password]', PASS);
  await Promise.all([other.waitForNavigation(), other.click('button[type=submit]')]);
  await other.goto(base + '/admin', { waitUntil: 'networkidle0' });
  await other.evaluate(async () => {
    const t = document.querySelector('#gcTokenForm input[name="__RequestVerificationToken"]').value;
    await fetch('?handler=GcSet', { method: 'POST', body: new URLSearchParams({ appId: '4242', enabled: 'true' }), headers: { RequestVerificationToken: t, 'X-Requested-With': 'XMLHttpRequest' } });
  });
  await other.close();
  await page.waitForFunction(() => !/disabled/i.test(document.querySelector('#gcRows tr[data-app="4242"]').innerText), { timeout: 9000 });
  check(true, 'the 5 s refresh shows a change made elsewhere');

  // ---- the other sections of the page still work
  await page.setViewport({ width: 1280, height: 900 });
  await page.goto(base + '/admin', { waitUntil: 'networkidle0' });
  const toast = () => page.evaluate(() => [...document.querySelectorAll('[id*="toast" i], .toast')].map(e => e.innerText).join('|'));
  await page.evaluate(() => openUserModal('create'));
  await page.type('#CreateUsername', 'tmp.user1'); await page.type('#CreatePassword', 'another long password');
  await Promise.all([page.waitForNavigation({ waitUntil: 'networkidle0' }), page.click('#adminFormCreate button[type=submit]')]);
  check(await page.evaluate(() => document.body.innerText.includes('tmp.user1')), 'users: create works');
  const sid = await page.evaluate(() => { const b = [...document.querySelectorAll('button[data-name="tmp.user1"]')][0]; return b.dataset.steamid; });
  await page.evaluate(() => document.querySelector('button[data-name="tmp.user1"][aria-label^="Rename"]').click());
  await page.$eval('#TargetPersonaName', e => { e.value = ''; }); await page.type('#TargetPersonaName', 'tmp.renamed');
  await Promise.all([page.waitForNavigation({ waitUntil: 'networkidle0' }), page.click('#adminFormRename button[type=submit]')]);
  check(await page.evaluate(() => document.body.innerText.includes('tmp.renamed')), 'users: rename works');
  await page.evaluate(() => document.querySelector('button[data-name="tmp.renamed"][aria-label^="Change password"]').click());
  await page.type('#NewAdminPassword', 'yet another password');
  await page.click('#adminFormPassword button[type=submit]'); await sleep(800);
  check(await page.evaluate(() => document.getElementById('adminModal').classList.contains('is-hidden')), 'users: reset password works (the dialog closes)');
  const tr = await page.evaluateHandle(() => document.querySelector('button[data-name="tmp.renamed"]').closest('tr'));
  await (await tr.asElement().$('form[action*="ToggleAdmin"] button')).click(); await sleep(800);
  check(/admin/i.test(await tr.asElement().evaluate(e => e.querySelector('td:nth-child(4)')?.innerText ?? e.innerText)), 'users: toggle admin works');
  await page.evaluate(() => document.querySelector('button[data-name="tmp.renamed"][aria-label^="Delete"]').click());
  await sleep(300); await page.click('#snConfirmBtn'); await sleep(900);
  check(await page.evaluate(() => !document.body.innerText.includes('tmp.renamed')), 'users: delete works');
  await page.$eval('#GsPortStart', e => { e.value = ''; }); await page.type('#GsPortStart', '27050');
  await page.click('form[action*="GameServerSettings"] button[type=submit]'); await sleep(1200);
  check(/saved|updated/i.test(await toast()), 'network: save works', await toast());

  check(pageErrors.length === 0, 'no console or page errors', pageErrors.slice(0, 3).join(' | '));
} catch (e) { console.error(e); failures++; }
finally { await browser.close(); stopServer(); }
console.log(failures === 0 ? 'UI coordinators check passed.' : `UI coordinators check FAILED (${failures}).`);
process.exit(failures === 0 ? 0 : 1);
