// Manual UI check of the first-run wizard: runs the whole flow on a scratch server (fresh data root, spare port) at 412x915 and 1280x800,
// takes a screenshot of every step, asserts no horizontal scroll and tap-target sizes, walks the keyboard and checks /setup redirects to / afterwards.
// Usage: node tools/verify-setup-ui.mjs <build-dir> <scratch-dir> <out-dir> <puppeteer-core-dir> [chrome.exe]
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

const PORT = 27393; const base = `http://127.0.0.1:${PORT}`;
const site = path.join(scratch, 'site');
if (fs.existsSync(scratch)) { console.error('scratch must not exist'); process.exit(2); }
fs.mkdirSync(scratch, { recursive: true });
fs.cpSync(buildDir, site, { recursive: true });
fs.cpSync(wwwroot, path.join(site, 'wwwroot'), { recursive: true });
const settings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
Object.assign(settings, { Urls: `http://0.0.0.0:${PORT}` });
settings.Discovery.Enabled = false; settings.NetRelay.Port = 27394; settings.Sdr.RelayPort = 28993; settings.GameCoordinator.Dota.Dedicated.Enabled = false;
fs.writeFileSync(path.join(site, 'appsettings.json'), JSON.stringify(settings, null, 2));

// a fake Dota install (dota2.exe, steam.inf, a version 1 pak01_dir.vpk with two text files in its preload area) so the Dota step can load items
const fakeRoot = path.join(scratch, 'fake', 'dota 2 beta');
const fakeExe = path.join(fakeRoot, 'game', 'bin', 'win64', 'dota2.exe');
fs.mkdirSync(path.dirname(fakeExe), { recursive: true }); fs.mkdirSync(path.join(fakeRoot, 'game', 'dota'), { recursive: true });
fs.writeFileSync(fakeExe, 'x'); fs.writeFileSync(path.join(fakeRoot, 'game', 'dota', 'steam.inf'), 'ClientVersion=5000\n');
{
  const parts = [Buffer.from('txt\0')];
  for (const [dir, name, text] of [['scripts/items', 'items_game', '"items_game"\n{\n\t"items"\n\t{\n\t}\n}\n'], ['scripts/npc', 'npc_heroes', '"DOTAHeroes"\n{\n\t"npc_dota_hero_antimage"\n\t{\n\t\t"HeroID"\t"1"\n\t}\n}\n']]) {
    const body = Buffer.from(text); const meta = Buffer.alloc(18);
    meta.writeUInt16LE(body.length, 4); meta.writeUInt16LE(0x7fff, 6); meta.writeUInt16LE(0xffff, 16);
    parts.push(Buffer.from(dir + '\0' + name + '\0'), meta, body, Buffer.from([0]));
  }
  parts.push(Buffer.from([0, 0]));
  const tree = Buffer.concat(parts); const head = Buffer.alloc(12);
  head.writeUInt32LE(0x55aa1234, 0); head.writeUInt32LE(1, 4); head.writeUInt32LE(tree.length, 8);
  fs.writeFileSync(path.join(fakeRoot, 'game', 'dota', 'pak01_dir.vpk'), Buffer.concat([head, tree]));
}

const brokenRoot = path.join(scratch, 'fake', 'broken dota');
fs.mkdirSync(path.join(brokenRoot, 'game', 'bin', 'win64'), { recursive: true }); fs.writeFileSync(path.join(brokenRoot, 'game', 'bin', 'win64', 'dota2.exe'), 'x');

const pageErrors = [];
let failures = 0; const check = (ok, name, extra = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${ok || !extra ? '' : ' :: ' + extra}`); if (!ok) failures++; };
const sleep = ms => new Promise(r => setTimeout(r, ms));
let child = null; let output = '';
async function startServer(run) {
  const dataRoot = path.join(scratch, 'data' + run); output = '';
  child = spawn('dotnet', ['SKYNET server.dll'], { cwd: site, stdio: ['ignore', 'pipe', 'pipe'], env: { ...process.env, DOTNET_ROLL_FORWARD: 'Major', Data__Root: dataRoot, SKYNET_DATA_ROOT: dataRoot } });
  child.stdout.on('data', d => { output += d; }); child.stderr.on('data', d => { output += d; });
  for (let i = 0; i < 200; i++) { if (/Application started/.test(output)) { await sleep(300); return; } if (child.exitCode !== null) throw new Error('server exited ' + output.slice(-800)); await sleep(200); }
  throw new Error('server did not start');
}
const stopServer = () => { if (child) { spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' }); child = null; } };
process.on('exit', stopServer);

const browser = await puppeteer.launch({ executablePath: chrome, headless: 'new', args: ['--no-sandbox', '--lang=en-US'] });

async function layout(page, label, width) {
  const m = await page.evaluate(() => {
    const vw = document.documentElement.clientWidth;
    const main = document.querySelector('main');
    const bad = [...document.querySelectorAll('#wizRoot *, #fbModal *')].filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && (r.right > vw + 1 || r.left < -1) && !e.closest('[hidden]') && !e.closest('.is-hidden'); }).slice(0, 5).map(e => e.tagName + '.' + String(e.className).slice(0, 40));
    const small = [...document.querySelectorAll('#wizRoot button, #wizRoot input, #wizRoot a, #fbModal button')].filter(e => {
      const r = e.getBoundingClientRect(); const cs = getComputedStyle(e);
      return r.width > 0 && r.height > 0 && !e.closest('[hidden]') && !e.closest('.is-hidden') && cs.visibility !== 'hidden' && !e.disabled && e.type !== 'hidden' && r.height < 43.5;
    }).map(e => `${e.tagName}#${e.id || e.className.toString().slice(0, 30)}:${Math.round(e.getBoundingClientRect().height)}`);
    return { doc: document.documentElement.scrollWidth, vw, mainScroll: main ? main.scrollWidth : 0, mainClient: main ? main.clientWidth : 0, bad, small };
  });
  check(m.doc <= m.vw && m.mainScroll <= m.mainClient + 1 && m.bad.length === 0, `${label} @${width}: no horizontal scroll`, JSON.stringify(m));
  check(m.small.length === 0, `${label} @${width}: interactive elements are at least 44px tall`, m.small.join(' '));
}

async function waitSel(page, selector, tag = 'wait') {
  try { await page.waitForSelector(selector, { timeout: 8000 }); } catch (e) {
    await page.screenshot({ path: path.join(out, `debug-${tag}.png`), fullPage: true });
    console.log('TIMEOUT', selector, 'page errors:', pageErrors.join(' | '), 'visible errors:', await page.evaluate(() => [...document.querySelectorAll('.wiz-error:not(.is-hidden)')].map(x => x.id + ':' + x.textContent.trim()).join(' | ')), 'step:', await page.evaluate(() => document.getElementById('wizCaption').textContent));
    throw e;
  }
}
// Opens the Dota folder browser, jumps to a folder, picks the dota2.exe listed there and presses "Use this".
async function pickDotaExe(page, root) {
  await page.click('#dotaChange'); await waitSel(page, '#dotaBrowse:not(.is-hidden)', 'browse');
  await page.evaluate(d => loadDotaDir(d), path.join(root, 'game', 'bin', 'win64'));
  await waitSel(page, '#dotaBrowseList button.dota-box', 'browse-file');
  await page.click('#dotaBrowseList button.dota-box');
  await page.waitForFunction(() => !document.getElementById('dotaPickedBtn').disabled);
  await page.click('#dotaPickedBtn');
}
async function shot(page, name, full = true) { await page.screenshot({ path: path.join(out, name + '.png'), fullPage: full }); }

async function flow(width, height, mobile, run) {
  await startServer(run);
  const page = await browser.newPage(); await page.setExtraHTTPHeaders({ 'Accept-Language': 'en-US,en;q=0.9' }); // the pages follow the browser language: pin English
  await page.setViewport({ width, height, deviceScaleFactor: mobile ? 2 : 1, isMobile: mobile, hasTouch: mobile });
  const errors = pageErrors; page.on('pageerror', e => errors.push(String(e))); page.on('console', m => { if (m.type() === 'error' && !/401|400|429|404/.test(m.text())) errors.push(m.text()); });
  const tag = `${width}`;
  await page.goto(base + '/setup', { waitUntil: 'networkidle0' });
  await waitSel(page, '#step-1:not([hidden])', 'start'); await sleep(450);
  check(await page.evaluate(() => !document.getElementById('codeInput') && !!document.getElementById('startBtn') && !document.getElementById('usernameInput').offsetParent), `step 1 @${width}: the wizard opens at the welcome, with no form and no code field`);
  check(await page.evaluate(() => document.querySelectorAll('.wiz-dotitem').length === 5 && document.getElementById('wizCaption').textContent.includes('Step 1 of 5')), `step 1 @${width}: five steps, caption "Step 1 of 5"`);
  check(await page.evaluate(() => document.activeElement && document.activeElement.id === 'h-1'), `step 1 @${width}: focus moves to the step heading`);
  check(await page.evaluate(() => document.querySelectorAll('.setup-feature').length === 3 && document.querySelectorAll('.setup-feature i').length === 3 && !!document.querySelector('.setup-welcome-time')), `step 1 @${width}: the welcome shows three feature rows with icons and the time hint`);
  await shot(page, `${tag}-1-summary`); await layout(page, 'step 1', width);
  await page.click('#startBtn'); await waitSel(page, '#step-2:not([hidden])', 'admin'); await sleep(450);
  check(await page.evaluate(() => document.activeElement && document.activeElement.id === 'h-2'), `step 2 @${width}: Start moves focus to the administrator heading`);

  // an expired antiforgery token must reload the page with the wizard intact
  await page.evaluate(() => { document.querySelector('input[name="__RequestVerificationToken"]').value = 'tampered'; });
  await page.type('#usernameInput', 'skynet.owner'); await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery');
  const nav = page.waitForNavigation({ timeout: 6000 }).then(() => true, () => false);
  await page.keyboard.press('Enter');
  check(await nav, `step 2 @${width}: a rejected antiforgery token reloads the page`);
  await waitSel(page, '#adminForm', 'reload'); await sleep(300);
  await page.$eval('#usernameInput', e => { e.value = ''; });
  await shot(page, `${tag}-2-admin`); await layout(page, 'step 2', width);

  // validation errors
  await page.type('#usernameInput', 'a b'); await page.type('#passwordInput', 'short'); await page.keyboard.press('Enter');
  await page.waitForFunction(() => !document.getElementById('usernameError').classList.contains('is-hidden'));
  await shot(page, `${tag}-2b-admin-error`);
  await page.$eval('#usernameInput', e => { e.value = ''; }); await page.$eval('#passwordInput', e => { e.value = ''; });
  await page.type('#usernameInput', 'skynet.owner'); await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery');
  check(await page.$eval('.wiz-meter', e => e.getAttribute('data-level')) === '4', `step 2 @${width}: strength meter shows a long phrase as strong`);
  await page.click('[data-reveal=passwordInput]');
  check(await page.$eval('#passwordInput', e => e.type) === 'text' && await page.$eval('[data-reveal=passwordInput]', e => e.getAttribute('aria-pressed')) === 'true', `step 2 @${width}: show/hide toggle works and exposes aria-pressed`);
  await shot(page, `${tag}-2c-admin-filled`);
  await page.focus('#confirmInput'); await page.keyboard.press('Enter');
  await waitSel(page, '#step-3:not([hidden])', 'n1'); await sleep(900);
  await shot(page, `${tag}-3-network`); await layout(page, 'step 3', width);
  const chip = await page.$('#ipChips button');
  if (chip) { await chip.click(); check(await page.$eval('#ipChips button[aria-pressed=true]', e => e.textContent) === await page.$eval('#advertisedInput', e => e.value), `step 3 @${width}: an address chip fills the field`); }
  check(await page.evaluate(() => !document.getElementById('dedicatedSwitch') && !document.getElementById('netBind') && !document.getElementById('netPort') && !document.getElementById('netSteamCmd')), `step 3 @${width}: the network step has no dedicated switch and no bind, port or steamcmd rows`);
  await shot(page, `${tag}-3b-network-changed`);
  await page.focus('#advertisedInput'); await page.keyboard.press('Enter');
  await waitSel(page, '#step-4:not([hidden])', 'n2'); await sleep(600);
  check(await page.evaluate(() => document.activeElement && document.activeElement.id === 'h-4'), `step 4 @${width}: focus moves to the Dota heading`);
  await shot(page, `${tag}-4-dota`); await layout(page, 'step 4', width);

  // Dota: the same folder browser as the admin page; a dota2.exe without its pak is refused inside the dialog, a valid install shows the version and enables the items
  check(await page.evaluate(() => !document.getElementById('dotaExeInput') && document.getElementById('dotaLoadItems').disabled && document.getElementById('dotaNext').classList.contains('is-hidden')), `step 4 @${width}: no path yet: the items button is disabled and Next is hidden`);
  check(await page.evaluate(() => { var d = document.getElementById('dotaDetected'); return d.classList.contains('is-hidden') || (document.getElementById('dotaDetectedPath').textContent.length > 0 && /Not configured/.test(document.getElementById('dotaExeText').textContent)); }), `step 4 @${width}: a detected install is only suggested, never applied`);
  await pickDotaExe(page, brokenRoot);
  await page.waitForFunction(() => !document.getElementById('dotaBrowseErr').classList.contains('is-hidden'), { timeout: 8000 });
  check(await page.$eval('#dotaBrowseErr', e => e.textContent.trim().length > 0) && await page.$eval('#dotaNext', e => e.classList.contains('is-hidden')) && await page.$eval('#dotaBrowse', e => !e.classList.contains('is-hidden')), `step 4 @${width}: an invalid install shows the error in the dialog and sets nothing`);
  await shot(page, `${tag}-4b-dota-browse-error`);
  await page.evaluate(d => loadDotaDir(d), path.join(fakeRoot, 'game', 'bin', 'win64'));
  await waitSel(page, '#dotaBrowseList button.dota-box', 'browse-file2'); await page.click('#dotaBrowseList button.dota-box');
  await page.waitForFunction(() => !document.getElementById('dotaPickedBtn').disabled);
  await shot(page, `${tag}-4c-dota-browse`); await layout(page, 'step 4', width);
  await page.click('#dotaPickedBtn');
  await page.waitForFunction(() => document.getElementById('dotaBrowse').classList.contains('is-hidden') && document.getElementById('dotaVersionText').textContent === '5000', { timeout: 8000 });
  check(await page.$eval('#dotaExeText', e => e.textContent) === fakeExe && await page.$eval('#dotaLoadItems', e => !e.disabled) && await page.$eval('#dotaNext', e => !e.classList.contains('is-hidden')), `step 4 @${width}: a valid dota2.exe shows its path and the detected client version, enables the items button and Next`);
  await page.click('#dotaLoadItems');
  try { await page.waitForFunction(() => document.getElementById('dotaHeroCount').textContent === '1', { timeout: 15000 }); } catch (e) { console.log('DEBUG dota items', await page.evaluate(() => document.getElementById('dotaItemsError').textContent), output.slice(-600)); throw e; }
  check(await page.$eval('#dotaItemCount', e => e.textContent) === '0' && await page.$eval('#dotaItemsError', e => e.classList.contains('is-hidden')), `step 4 @${width}: the items load and the counts are shown`);
  await shot(page, `${tag}-4d-dota-loaded`); await layout(page, 'step 4', width);
  await page.click('#dotaNext'); await waitSel(page, '#step-5:not([hidden])', 'n3'); await sleep(600);
  check(await page.$eval('#sumDota', e => e.textContent) === fakeExe && await page.$eval('#sumDotaDetail', e => /5000/.test(e.textContent)), `review @${width}: the Dota path and version are listed`);
  await shot(page, `${tag}-5-review`); await layout(page, 'step 5', width);

  // reload keeps the non-secret answers, never the password
  await page.reload({ waitUntil: 'networkidle0' }); await sleep(500);
  const afterReload = await page.evaluate(() => ({ step: !document.getElementById('step-2').hidden, user: document.getElementById('usernameInput').value, pass: document.getElementById('passwordInput').value }));
  check(afterReload.step && afterReload.user === 'skynet.owner' && afterReload.pass === '', `reload @${width}: back at step 2 with the username kept and the password empty`);
  await shot(page, `${tag}-5b-after-reload`);
  await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery');
  await page.keyboard.press('Enter'); await waitSel(page, '#step-3:not([hidden])', 'n4');
  await page.click('#networkSkip'); await waitSel(page, '#step-4:not([hidden])', 'n5'); await sleep(300);
  check(await page.$eval('#dotaExeText', e => e.textContent) === fakeExe, `step 4 @${width}: the chosen path is kept across a reload`);
  await page.click('#dotaSkip'); await waitSel(page, '#step-5:not([hidden])', 'n6'); await sleep(500);
  check(await page.$eval('#sumNet', e => e.textContent.includes('Not changed')), `review @${width}: a skipped network step is shown as unchanged`);
  await page.click('[data-edit="2"]'); await waitSel(page, '#step-2:not([hidden])', 'n7'); check((await page.$eval('#wizCaption', e => e.textContent)).includes('Step 2 of 5'), `review @${width}: Edit goes back to its step`);
  await page.focus('#confirmInput'); await page.keyboard.press('Enter'); await waitSel(page, '#step-3:not([hidden])', 'n8'); await page.click('#networkSkip'); await waitSel(page, '#step-4:not([hidden])', 'n9');
  await page.click('#step-4 [data-back]'); await waitSel(page, '#step-3:not([hidden])', 'n9b');
  await page.click('#networkSkip'); await waitSel(page, '#step-4:not([hidden])', 'n9c'); await page.click('#dotaSkip'); await waitSel(page, '#step-5:not([hidden])', 'n10');

  await page.click('#finishBtn');
  await page.waitForSelector('#doneView:not(.is-hidden)'); await sleep(700);
  await layout(page, 'done', width);
  await shot(page, `${tag}-6-done`);
  check(await page.$eval('#goPanel', e => e.getAttribute('href')) === '/admin' && !(await page.$('#goDota')), `finish @${width}: the final screen has only the panel button`);
  check((await page.$eval('#wizCaption', e => e.textContent)) === 'Setup complete', `finish @${width}: the caption says the setup is complete`);
  check((await fetch(base + '/setup', { redirect: 'manual' })).status === 302, `finish @${width}: /setup redirects to / afterwards`);
  await Promise.all([page.waitForNavigation(), page.click('#goPanel')]);
  check(page.url().endsWith('/admin'), `finish @${width}: "Go to the panel" lands on the admin panel`);
  check(errors.length === 0, `console @${width}: no script errors`, errors.join(' | '));

  await page.close(); stopServer();
}

try {
  await flow(412, 915, true, 'a');
  await flow(1280, 800, false, 'b');

  // 360 px: layout only (each step), and reduced motion
  await startServer('c');
  const page = await browser.newPage(); await page.setExtraHTTPHeaders({ 'Accept-Language': 'en-US,en;q=0.9' }); // the pages follow the browser language: pin English await page.setViewport({ width: 360, height: 780, deviceScaleFactor: 2, isMobile: true, hasTouch: true });
  await page.emulateMediaFeatures([{ name: 'prefers-reduced-motion', value: 'reduce' }]);
  await page.goto(base + '/setup', { waitUntil: 'networkidle0' });
  check(await page.$eval('#step-1', e => getComputedStyle(e).animationName) === 'none', 'prefers-reduced-motion: the step entrance animation is off');
  await layout(page, 'step 1', 360); await shot(page, '360-1-summary');
  await page.click('#startBtn'); await page.waitForSelector('#step-2:not([hidden])'); await sleep(500); await layout(page, 'step 2', 360); await shot(page, '360-2-admin');
  await page.type('#usernameInput', 'owner360'); await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery'); await page.keyboard.press('Enter');
  await page.waitForSelector('#step-3:not([hidden])'); await sleep(800); await layout(page, 'step 3', 360); await shot(page, '360-3-network');
  await page.click('#networkSkip'); await page.waitForSelector('#step-4:not([hidden])'); await sleep(300); await layout(page, 'step 4', 360); await shot(page, '360-4-dota');
  await pickDotaExe(page, fakeRoot);
  await page.waitForFunction(() => document.getElementById('dotaVersionText').textContent === '5000', { timeout: 8000 });
  await page.click('#dotaLoadItems'); await page.waitForFunction(() => document.getElementById('dotaHeroCount').textContent === '1', { timeout: 15000 }); await layout(page, 'step 4', 360); await shot(page, '360-4b-dota-loaded');
  await page.click('#dotaNext'); await page.waitForSelector('#step-5:not([hidden])'); await sleep(300); await layout(page, 'step 5', 360); await shot(page, '360-5-review');
  await page.click('#finishBtn'); await page.waitForSelector('#doneView:not(.is-hidden)'); await sleep(700); await layout(page, 'done', 360); await shot(page, '360-6-done');
  await page.close();
} catch (e) { console.error(e); failures++; }
finally { await browser.close(); stopServer(); }
console.log(failures === 0 ? 'UI setup check passed.' : `UI setup check FAILED (${failures}).`);
process.exit(failures === 0 ? 0 : 1);
