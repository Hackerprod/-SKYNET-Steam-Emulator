// Manual UI check of the first-run wizard: runs the whole flow on a scratch server (fresh data root, spare port) at 412x915 and 1280x800,
// takes a screenshot of every step, asserts no horizontal scroll and tap-target sizes, walks the keyboard and checks /setup is 404 afterwards.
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

const PORT = 27993; const base = `http://127.0.0.1:${PORT}`;
const site = path.join(scratch, 'site');
if (fs.existsSync(scratch)) { console.error('scratch must not exist'); process.exit(2); }
fs.mkdirSync(scratch, { recursive: true });
fs.cpSync(buildDir, site, { recursive: true });
fs.cpSync(wwwroot, path.join(site, 'wwwroot'), { recursive: true });
const settings = JSON.parse(fs.readFileSync(path.join(site, 'appsettings.json'), 'utf8'));
Object.assign(settings, { Urls: `http://0.0.0.0:${PORT}` });
settings.Discovery.Enabled = false; settings.NetRelay.Port = 27994; settings.Sdr.RelayPort = 28993; settings.GameCoordinator.Dota.Dedicated.Enabled = false;
fs.writeFileSync(path.join(site, 'appsettings.json'), JSON.stringify(settings, null, 2));

// a fake Dota install so step 3 can show a validated folder
const fakeRoot = path.join(scratch, 'fake', 'dota 2 beta');
fs.mkdirSync(path.join(fakeRoot, 'game', 'bin', 'win64'), { recursive: true }); fs.mkdirSync(path.join(fakeRoot, 'game', 'dota'), { recursive: true });
fs.writeFileSync(path.join(fakeRoot, 'game', 'bin', 'win64', 'dota2.exe'), 'x'); fs.writeFileSync(path.join(fakeRoot, 'game', 'dota', 'pak01_dir.vpk'), 'x'); fs.writeFileSync(path.join(fakeRoot, 'game', 'dota', 'steam.inf'), 'ClientVersion=5000\n');
const fakeExe = path.join(fakeRoot, 'game', 'bin', 'win64', 'dota2.exe');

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
const code = () => /Setup code: ([A-Z0-9]{4}-[A-Z0-9]{4})/.exec(output)?.[1];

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
async function shot(page, name, full = true) { await page.screenshot({ path: path.join(out, name + '.png'), fullPage: full }); }

async function flow(width, height, mobile, run) {
  await startServer(run);
  const page = await browser.newPage(); await page.setExtraHTTPHeaders({ 'Accept-Language': 'en-US,en;q=0.9' }); // the pages follow the browser language: pin English
  await page.setViewport({ width, height, deviceScaleFactor: mobile ? 2 : 1, isMobile: mobile, hasTouch: mobile });
  const errors = pageErrors; page.on('pageerror', e => errors.push(String(e))); page.on('console', m => { if (m.type() === 'error' && !/401|400|429|404/.test(m.text())) errors.push(m.text()); });
  const tag = `${width}`;
  await page.goto(base + '/setup', { waitUntil: 'networkidle0' });
  await sleep(400); await shot(page, `${tag}-1-code`); await layout(page, 'step 1', width);

  // an expired antiforgery token must reload the page with the wizard intact
  await page.evaluate(() => { document.querySelector('input[name="__RequestVerificationToken"]').value = 'tampered'; });
  await page.type('#codeInput', 'AAAA2222');
  const nav = page.waitForNavigation({ timeout: 6000 }).then(() => true, () => false);
  await page.keyboard.press('Enter');
  check(await nav, `step 1 @${width}: a rejected antiforgery token reloads the page`);
  await page.waitForSelector('#codeInput');
  await page.type('#codeInput', 'ZZZZ2222'); await page.keyboard.press('Enter');
  try { await page.waitForFunction(() => !document.getElementById('codeError').classList.contains('is-hidden'), { timeout: 8000 }); } catch (e) { console.log('DEBUG code error', pageErrors.join('|'), await page.evaluate(() => document.getElementById('codeInput').value + ' / ' + document.activeElement.id)); throw e; }
  await shot(page, `${tag}-1b-code-error`);
  check(await page.evaluate(() => document.getElementById('codeError').textContent.includes('not correct')), `step 1 @${width}: wrong code shows an inline error`);
  await page.$eval('#codeInput', e => { e.value = ''; });
  await page.type('#codeInput', code().replace('-', '').toLowerCase());
  check(await page.$eval('#codeInput', e => e.value) === code(), `step 1 @${width}: the code field formats XXXX-XXXX and upper-cases`);
  await Promise.all([page.waitForNavigation({ waitUntil: 'networkidle0' }), page.keyboard.press('Enter')]);
  await waitSel(page, '#step-2:not([hidden])', 'l' + new Error().stack.split(':')[3]); await sleep(450);
  check(await page.evaluate(() => document.activeElement && document.activeElement.id === 'h-2'), `step 2 @${width}: focus moves to the step heading`);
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
  const switchBefore = await page.$eval('#dedicatedSwitch', e => e.getAttribute('aria-checked'));
  await page.click('#dedicatedSwitch');
  check(await page.$eval('#dedicatedSwitch', e => e.getAttribute('aria-checked')) !== switchBefore, `step 3 @${width}: the switch toggles aria-checked`);
  await shot(page, `${tag}-3b-network-changed`);
  await page.focus('#advertisedInput'); await page.keyboard.press('Enter');
  await waitSel(page, '#step-4:not([hidden])', 'n2'); await sleep(900);
  await shot(page, `${tag}-4-review`); await layout(page, 'step 4', width);

  // reload keeps the non-secret answers, never the password
  await page.reload({ waitUntil: 'networkidle0' }); await sleep(500);
  const afterReload = await page.evaluate(() => ({ step: !document.getElementById('step-2').hidden, user: document.getElementById('usernameInput').value, pass: document.getElementById('passwordInput').value }));
  check(afterReload.step && afterReload.user === 'skynet.owner' && afterReload.pass === '', `reload @${width}: back at step 2 with the username kept and the password empty`);
  await shot(page, `${tag}-4b-after-reload`);
  await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery');
  await page.keyboard.press('Enter'); await waitSel(page, '#step-3:not([hidden])', 'n3');
  await page.click('#networkSkip'); await waitSel(page, '#step-4:not([hidden])', 'n4'); await sleep(500);
  check(await page.$eval('#sumNet', e => e.textContent.includes('Unchanged')), `review @${width}: a skipped network step is shown as unchanged`);
  await page.click('[data-edit="2"]'); await waitSel(page, '#step-2:not([hidden])', 'n5'); check((await page.$eval('#wizCaption', e => e.textContent)).includes('Step 2 of 4'), `review @${width}: Edit goes back to its step`);
  await page.focus('#confirmInput'); await page.keyboard.press('Enter'); await waitSel(page, '#step-3:not([hidden])', 'n6'); await page.click('#networkSkip'); await waitSel(page, '#step-4:not([hidden])', 'n7');

  await page.click('#finishBtn');
  await page.waitForSelector('#doneView:not(.is-hidden)'); await sleep(700);
  await layout(page, 'done', width);
  await shot(page, `${tag}-5-done`);
  check(await page.$eval('#goPanel', e => e.getAttribute('href')) === '/admin' && await page.$eval('#goDota', e => e.getAttribute('href')) === '/admin/dota', `finish @${width}: the final screen has the panel button and the optional Dota 2 button`);
  check((await page.$eval('#wizCaption', e => e.textContent)) === 'Setup complete', `finish @${width}: the caption says the setup is complete`);
  check((await fetch(base + '/setup')).status === 404, `finish @${width}: /setup => 404 afterwards`);
  await Promise.all([page.waitForNavigation(), page.click('#goDota')]);
  check(page.url().endsWith('/admin/dota') && await page.evaluate(() => !!document.getElementById('dota-installation')), `finish @${width}: "Configure Dota 2" lands on the Dota page of the admin panel`);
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
  await layout(page, 'step 1', 360); await shot(page, '360-1-code');
  await page.type('#codeInput', code()); await Promise.all([page.waitForNavigation({ waitUntil: 'networkidle0' }), page.keyboard.press('Enter')]);
  await waitSel(page, '#step-2:not([hidden])', 'l' + new Error().stack.split(':')[3]); await layout(page, 'step 2', 360); await shot(page, '360-2-admin');
  await page.type('#usernameInput', 'owner360'); await page.type('#passwordInput', 'correct horse battery'); await page.type('#confirmInput', 'correct horse battery'); await page.keyboard.press('Enter');
  await page.waitForSelector('#step-3:not([hidden])'); await sleep(800); await layout(page, 'step 3', 360); await shot(page, '360-3-network');
  await page.click('#networkSkip'); await page.waitForSelector('#step-4:not([hidden])'); await sleep(300); await layout(page, 'step 4', 360); await shot(page, '360-4-review');
  await page.click('#finishBtn'); await page.waitForSelector('#doneView:not(.is-hidden)'); await sleep(700); await layout(page, 'done', 360); await shot(page, '360-5-done');
  await page.close();
} catch (e) { console.error(e); failures++; }
finally { await browser.close(); stopServer(); }
console.log(failures === 0 ? 'UI setup check passed.' : `UI setup check FAILED (${failures}).`);
process.exit(failures === 0 ? 0 : 1);
