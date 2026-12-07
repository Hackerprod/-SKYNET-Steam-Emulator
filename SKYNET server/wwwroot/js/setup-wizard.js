/* First-run setup wizard. No framework. Passwords are never written to storage; the other answers live in
   sessionStorage so a reload keeps them. Everything the server decides (rules, paths) is checked again on the server. */
(function () {
    'use strict';

    var root = document.getElementById('wizRoot');
    if (!root) { return; }

    var STORE = 'skynet.setup.v2';
    // The step names come from the page (already in the user's language).
    var STEP_NAMES = Array.prototype.map.call(document.querySelectorAll('.wiz-dotitem'), function (li) { return li.getAttribute('data-name'); });
    var TOTAL = STEP_NAMES.length;
    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');

    var state = { step: 1, username: '', advertisedIp: null, dedicatedEnabled: null, dotaExe: '', dotaVersion: 0, dotaItems: -1, dotaHeroes: 0 };
    var init = null;          // answer of ?handler=Init (needs the setup session)
    var busy = false;
    var finished = false;
    var currentStep = 0;

    function $(id) { return document.getElementById(id); }

    function loadStore() {
        try {
            var raw = sessionStorage.getItem(STORE);
            if (!raw) { return; }
            var saved = JSON.parse(raw);
            if (saved && typeof saved === 'object') {
                ['username'].forEach(function (k) { if (typeof saved[k] === 'string') { state[k] = saved[k]; } });
                if (typeof saved.advertisedIp === 'string') { state.advertisedIp = saved.advertisedIp; }
                if (typeof saved.dedicatedEnabled === 'boolean') { state.dedicatedEnabled = saved.dedicatedEnabled; }
                if (typeof saved.dotaExe === 'string') { state.dotaExe = saved.dotaExe; }
                if (typeof saved.dotaVersion === 'number') { state.dotaVersion = saved.dotaVersion; }
                if (typeof saved.dotaItems === 'number') { state.dotaItems = saved.dotaItems; }
                if (typeof saved.dotaHeroes === 'number') { state.dotaHeroes = saved.dotaHeroes; }
                if (typeof saved.step === 'number' && saved.step >= 1 && saved.step <= TOTAL) { state.step = saved.step; }
            }
        } catch (e) { /* storage unavailable: the wizard works without it */ }
    }

    function saveStore() {
        try { sessionStorage.setItem(STORE, JSON.stringify(state)); } catch (e) { /* ignore */ }
    }

    function clearStore() {
        try { sessionStorage.removeItem(STORE); } catch (e) { /* ignore */ }
    }

    // ---- requests ------------------------------------------------------------------------------------

    function api(method, query, fields) {
        var options = { method: method, credentials: 'same-origin', cache: 'no-store', headers: { 'RequestVerificationToken': tokenInput ? tokenInput.value : '', 'X-Requested-With': 'XMLHttpRequest' } };
        if (method === 'POST') {
            var body = new URLSearchParams();
            Object.keys(fields || {}).forEach(function (k) { body.append(k, fields[k]); });
            options.body = body;
            options.headers['Content-Type'] = 'application/x-www-form-urlencoded';
        }
        return fetch('/setup' + query, options).then(function (response) {
            return response.text().then(function (text) {
                var data = null;
                try { data = text ? JSON.parse(text) : null; } catch (e) { data = null; }
                return { status: response.status, data: data };
            });
        }, function () {
            return { status: 0, data: null };
        });
    }

    // Generic reactions every call shares. Returns true when the page is being replaced and the caller must stop.
    function handleCommon(result, method) {
        if (result.status === 0) {
            return { stop: false, message: SN.t('Js.Setup.Unreachable') };
        }
        if (result.status === 404) {
            if (finished) { window.location.replace('/admin'); } else { window.location.reload(); }
            return { stop: true };
        }
        if (result.status === 401) {
            announce(SN.t('Js.Setup.SessionEnded'));
            setTimeout(function () { window.location.reload(); }, 1200);
            return { stop: true, message: SN.t('Js.Setup.SessionEnded') };
        }
        if (method === 'POST' && result.status === 400 && !result.data) {
            setTimeout(function () { window.location.reload(); }, 1500);
            return { stop: true, message: SN.t('Js.Setup.Expired') };
        }
        return { stop: false };
    }

    // ---- small UI helpers -----------------------------------------------------------------------------

    function announce(text) {
        var live = $('wizLive');
        if (live) { live.textContent = ''; setTimeout(function () { live.textContent = text; }, 30); }
    }

    function setError(id, message) {
        var el = $(id);
        if (!el) { return; }
        var span = el.querySelector('span');
        if (message) {
            span.textContent = message;
            el.classList.remove('is-hidden');
        } else {
            span.textContent = '';
            el.classList.add('is-hidden');
        }
        var input = el.previousElementSibling && el.previousElementSibling.tagName === 'INPUT' ? el.previousElementSibling : null;
        var field = { usernameError: 'usernameInput', passwordError: 'passwordInput', confirmError: 'confirmInput', advertisedError: 'advertisedInput', dotaError: 'dotaExeInput' }[id];
        var target = field ? $(field) : input;
        if (target) {
            if (message) { target.setAttribute('aria-invalid', 'true'); } else { target.removeAttribute('aria-invalid'); }
            target.classList.toggle('wiz-invalid', !!message);
        }
    }

    function clearErrors(section) {
        var list = section.querySelectorAll('.wiz-error');
        for (var i = 0; i < list.length; i++) { setError(list[i].id, ''); }
    }

    function setBusy(button, on, label) {
        busy = on;
        if (!button) { return; }
        if (on) {
            button.setAttribute('data-label', button.textContent);
            button.disabled = true;
            button.setAttribute('aria-busy', 'true');
            if (label) { button.textContent = label; }
        } else {
            button.disabled = false;
            button.removeAttribute('aria-busy');
            if (button.hasAttribute('data-label')) { button.textContent = button.getAttribute('data-label'); button.removeAttribute('data-label'); }
        }
    }

    // ---- stepper and navigation ---------------------------------------------------------------------

    function paintStepper(n) {
        var items = document.querySelectorAll('.wiz-dotitem');
        for (var i = 0; i < items.length; i++) {
            var index = i + 1;
            var s = index < n ? 'done' : (index === n ? 'current' : 'todo');
            items[i].setAttribute('data-state', s);
            if (s === 'current') { items[i].setAttribute('aria-current', 'step'); } else { items[i].removeAttribute('aria-current'); }
        }
        var fill = $('wizFill');
        if (fill) { fill.style.width = ((n - 1) / (TOTAL - 1) * 100) + '%'; }
        var caption = $('wizCaption');
        if (caption) { caption.textContent = SN.t('Js.Setup.Caption', n, TOTAL, STEP_NAMES[n - 1]); }
    }

    function show(n, focus) {
        if (!$('step-' + n)) { n = 1; }
        if (n >= 3 && !$('passwordInput').value) {
            // After a reload the password is gone on purpose.
            n = 2;
            setTimeout(function () { setError('passwordError', SN.t('Js.Setup.PasswordAgain')); }, 0);
        }
        currentStep = n;
        for (var i = 1; i <= TOTAL; i++) {
            var s = $('step-' + i);
            if (s) { s.hidden = i !== n; s.classList.remove('wiz-step'); }
        }
        var section = $('step-' + n);
        void section.offsetWidth; // restart the entrance animation
        section.classList.add('wiz-step');
        paintStepper(n);
        state.step = n;
        saveStore();
        if (n === 3) { enterNetwork(); }
        if (n === 4) { enterDota(); }
        if (n === 5) { fillReview(); }
        announce(SN.t('Js.Setup.Announce', n, TOTAL, STEP_NAMES[n - 1]));
        if (focus) {
            var heading = section.querySelector('h2');
            if (heading) { heading.focus({ preventScroll: false }); }
        }
    }

    // ---- step 1: summary, step 2: administrator ------------------------------------------------------------------------

    function strength(password) {
        var len = password.length;
        if (len === 0) { return { level: 0, text: SN.t('Js.Setup.Strength.Empty') }; }
        if (len < 10) { return { level: 1, text: SN.t(10 - len === 1 ? 'Js.Setup.Strength.Short.One' : 'Js.Setup.Strength.Short.Other', 10 - len) }; }
        var classes = (/[a-z]/.test(password) ? 1 : 0) + (/[A-Z]/.test(password) ? 1 : 0) + (/[0-9]/.test(password) ? 1 : 0) + (/[^A-Za-z0-9]/.test(password) ? 1 : 0);
        if (len >= 16 || (len >= 12 && classes >= 3)) { return { level: 4, text: SN.t('Js.Setup.Strength.Strong') }; }
        if (len >= 12) { return { level: 3, text: SN.t('Js.Setup.Strength.Good') }; }
        return { level: 2, text: SN.t('Js.Setup.Strength.Ok') };
    }

    function wireAdmin() {
        var user = $('usernameInput');
        var pass = $('passwordInput');
        var confirm = $('confirmInput');
        var meter = document.querySelector('.wiz-meter');
        user.value = state.username;
        user.addEventListener('input', function () { setError('usernameError', ''); });
        pass.addEventListener('input', function () {
            var s = strength(pass.value);
            meter.setAttribute('data-level', String(s.level));
            $('meterText').textContent = s.text;
            setError('passwordError', '');
        });
        confirm.addEventListener('input', function () { setError('confirmError', ''); });

        var toggles = document.querySelectorAll('.wiz-reveal');
        for (var i = 0; i < toggles.length; i++) {
            toggles[i].addEventListener('click', function (event) {
                var button = event.currentTarget;
                var target = $(button.getAttribute('data-reveal'));
                var showIt = target.type === 'password';
                target.type = showIt ? 'text' : 'password';
                button.setAttribute('aria-pressed', showIt ? 'true' : 'false');
                button.setAttribute('aria-label', showIt ? SN.t('Js.Setup.HidePassword') : SN.t('Js.Setup.ShowPassword'));
                button.firstElementChild.className = showIt ? 'fas fa-eye-slash' : 'fas fa-eye';
            });
        }

        $('adminForm').addEventListener('submit', function (event) {
            event.preventDefault();
            if (busy) { return; }
            var section = $('step-2');
            clearErrors(section);
            var username = user.value.trim();
            var local = null;
            if (!/^[A-Za-z0-9._-]{3,32}$/.test(username)) { local = ['usernameError', SN.t('Js.Setup.UsernameRule'), user]; }
            else if (pass.value.length < 10) { local = ['passwordError', SN.t('Js.Setup.PasswordRule'), pass]; }
            else if (pass.value !== confirm.value) { local = ['confirmError', SN.t('Js.Setup.PasswordMismatch'), confirm]; }
            if (local) { setError(local[0], local[1]); local[2].focus(); return; }

            var button = section.querySelector('button[type=submit]');
            setBusy(button, true, SN.t('Js.Setup.Checking'));
            api('POST', '?handler=Validate', { step: 'admin', username: username, password: pass.value, confirm: confirm.value }).then(function (result) {
                setBusy(button, false);
                var common = handleCommon(result, 'POST');
                if (common.stop || common.message) { setError('passwordError', common.message || ''); return; }
                if (result.data && result.data.success) {
                    state.username = username;
                    saveStore();
                    show(3, true);
                    return;
                }
                var errors = (result.data && result.data.errors) || {};
                var first = null;
                ['username', 'password', 'confirm'].forEach(function (k) {
                    var errorId = k + 'Error', inputId = k + 'Input'; // i18n-ignore: element id suffixes
                    if (errors[k]) { setError(errorId, errors[k]); first = first || $(inputId); }
                });
                if (first) { first.focus(); }
            });
        });
    }

    // ---- step 3: network

    function ensureInit() {
        if (init) { return Promise.resolve(init); }
        return api('GET', '?handler=Init').then(function (result) {
            var common = handleCommon(result, 'GET');
            if (common.stop) { return null; }
            if (result.data && result.data.success) { init = result.data; return init; }
            return null;
        });
    }

    function setSwitch(on) {
        var sw = $('dedicatedSwitch');
        sw.setAttribute('aria-checked', on ? 'true' : 'false');
    }

    function paintChips() {
        var value = $('advertisedInput').value.trim();
        var chips = $('ipChips').querySelectorAll('button');
        for (var i = 0; i < chips.length; i++) {
            chips[i].setAttribute('aria-pressed', chips[i].getAttribute('data-ip') === value ? 'true' : 'false');
        }
    }

    var networkEntered = false;
    function enterNetwork() {
        if (networkEntered) { return; }
        networkEntered = true;
        ensureInit().then(function (data) {
            if (!data) { setError('advertisedError', SN.t('Js.Setup.ReadFailed')); return; }
            var net = data.network;
            $('advertisedInput').value = state.advertisedIp !== null ? state.advertisedIp : net.advertisedIp;
            setSwitch(state.dedicatedEnabled !== null ? state.dedicatedEnabled : net.dedicatedEnabled);
            $('netBind').textContent = net.bindIp;
            $('netPort').textContent = String(net.portStart);
            $('netSteamCmd').textContent = SN.t(data.steamCmd.found ? 'Js.Setup.SteamCmdFound' : 'Js.Setup.SteamCmdMissing', data.steamCmd.path);
            var chips = $('ipChips');
            chips.textContent = '';
            data.hostIps.forEach(function (ip) {
                var b = document.createElement('button');
                b.type = 'button';
                b.setAttribute('data-ip', ip);
                b.setAttribute('aria-pressed', 'false');
                b.className = 'wiz-chip setup-box-12';
                b.textContent = ip;
                b.addEventListener('click', function () {
                    var input = $('advertisedInput');
                    input.value = input.value.trim() === ip ? '' : ip;
                    setError('advertisedError', '');
                    paintChips();
                });
                chips.appendChild(b);
            });
            paintChips();
        });
    }

    function networkDiffers() {
        if (!init) { return false; }
        return $('advertisedInput').value.trim() !== init.network.advertisedIp || ($('dedicatedSwitch').getAttribute('aria-checked') === 'true') !== init.network.dedicatedEnabled;
    }

    function wireNetwork() {
        $('advertisedInput').addEventListener('input', function () { setError('advertisedError', ''); paintChips(); });
        $('dedicatedSwitch').addEventListener('click', function () { setSwitch($('dedicatedSwitch').getAttribute('aria-checked') !== 'true'); });
        $('networkForm').addEventListener('submit', function (event) {
            event.preventDefault();
            if (busy || !init) { return; }
            var ip = $('advertisedInput').value.trim();
            var button = $('step-3').querySelector('button[type=submit]');
            setError('advertisedError', '');
            setBusy(button, true, SN.t('Js.Setup.Checking'));
            api('POST', '?handler=Validate', { step: 'network', advertisedIp: ip }).then(function (result) {
                setBusy(button, false);
                var common = handleCommon(result, 'POST');
                if (common.stop || common.message) { setError('advertisedError', common.message || ''); return; }
                if (result.data && result.data.success) {
                    state.advertisedIp = ip;
                    state.dedicatedEnabled = $('dedicatedSwitch').getAttribute('aria-checked') === 'true';
                    saveStore();
                    show(4, true);
                    return;
                }
                setError('advertisedError', (result.data && result.data.message) || SN.t('Js.Setup.AddressRejected'));
                $('advertisedInput').focus();
            });
        });
        $('networkSkip').addEventListener('click', function () {
            if (init) { $('advertisedInput').value = init.network.advertisedIp; setSwitch(init.network.dedicatedEnabled); paintChips(); }
            state.advertisedIp = null; state.dedicatedEnabled = null; saveStore();
            show(4, true);
        });
    }

    // ---- step 4: Dota -----------------------------------------------------------------------------------

    // The folder and the items are applied on the server as soon as they are added (not at Finish); this step only shows the result.
    function dotaStates(lines) {
        var list = $('dotaStatus');
        list.textContent = '';
        lines.forEach(function (text) {
            var li = document.createElement('li');
            li.textContent = text;
            list.appendChild(li);
        });
        list.classList.toggle('is-hidden', lines.length === 0);
    }

    function dotaLines() {
        var lines = [];
        if (state.dotaExe) {
            lines.push(state.dotaVersion > 0 ? SN.t('Js.Setup.Dota.Version', state.dotaVersion) : SN.t('Js.Setup.Dota.NoVersion'));
        }
        if (state.dotaItems >= 0) { lines.push(SN.t('Js.Setup.Dota.Items', state.dotaItems, state.dotaHeroes || 0)); }
        return lines;
    }

    function enterDota() {
        var input = $('dotaExeInput');
        if (!input.value) { input.value = state.dotaExe; }
        dotaStates(dotaLines());
        $('dotaNext').classList.toggle('is-hidden', !state.dotaExe);
    }

    function wireDota() {
        $('dotaExeInput').addEventListener('input', function () { setError('dotaError', ''); });
        $('dotaSkip').addEventListener('click', function () { show(5, true); });
        $('dotaNext').addEventListener('click', function () { show(5, true); });
        $('dotaForm').addEventListener('submit', function (event) {
            event.preventDefault();
            if (busy) { return; }
            var exe = $('dotaExeInput').value.trim();
            var button = $('dotaAdd');
            setError('dotaError', '');
            if (!exe) { setError('dotaError', SN.t('Js.Setup.Dota.PathEmpty')); $('dotaExeInput').focus(); return; }
            setBusy(button, true, SN.t('Js.Setup.Dota.Adding'));
            api('POST', '?handler=DotaPath', { exe: exe }).then(function (result) {
                var common = handleCommon(result, 'POST');
                if (common.stop || common.message) { setBusy(button, false); setError('dotaError', common.message || ''); return; }
                if (!(result.data && result.data.success)) {
                    setBusy(button, false);
                    dotaStates([]);
                    setError('dotaError', SN.t('Js.Setup.Dota.PathFailed', (result.data && result.data.message) || ''));
                    $('dotaExeInput').focus();
                    return;
                }
                state.dotaExe = exe; state.dotaVersion = result.data.clientVersion || 0; state.dotaItems = -1; state.dotaHeroes = 0;
                saveStore();
                dotaStates(dotaLines().concat([SN.t('Js.Setup.Dota.Loading')]));
                $('dotaNext').classList.remove('is-hidden');
                return api('POST', '?handler=DotaItems', {}).then(function (items) {
                    setBusy(button, false);
                    var again = handleCommon(items, 'POST');
                    if (again.stop || again.message) { dotaStates(dotaLines()); setError('dotaError', again.message || ''); return; }
                    if (items.data && items.data.success) {
                        state.dotaItems = items.data.itemCount || 0; state.dotaHeroes = items.data.heroCount || 0;
                        saveStore();
                        dotaStates(dotaLines());
                        return;
                    }
                    dotaStates(dotaLines());
                    setError('dotaError', SN.t('Js.Setup.Dota.ItemsFailed', (items.data && items.data.message) || ''));
                });
            });
        });
    }

    // ---- step 5: review and finish ----------------------------------------------------------------------

    function fillReview() {
        $('sumUser').textContent = $('usernameInput').value.trim();
        var net = SN.t('Js.Setup.NetworkUnchanged');
        if (init && state.advertisedIp !== null && networkDiffers()) {
            net = SN.t('Js.Setup.NetworkSummary', state.advertisedIp || SN.t('Js.Setup.Automatic'), SN.t(state.dedicatedEnabled ? 'Js.Setup.On' : 'Js.Setup.Off'));
        }
        $('sumNet').textContent = net;
        $('sumDota').textContent = state.dotaExe || SN.t('Js.Setup.Dota.NotSet');
        var detail = $('sumDotaDetail');
        detail.textContent = state.dotaExe ? SN.t('Js.Setup.Dota.ReviewDetail', state.dotaVersion || '-', state.dotaItems >= 0 ? state.dotaItems : '-') : '';
        detail.classList.toggle('is-hidden', !state.dotaExe);
        setError('finishError', '');
    }

    function wireFinish() {
        var edits = document.querySelectorAll('[data-edit]');
        for (var i = 0; i < edits.length; i++) {
            edits[i].addEventListener('click', function (event) { show(parseInt(event.currentTarget.getAttribute('data-edit'), 10), true); });
        }
        var backs = document.querySelectorAll('[data-back]');
        for (var j = 0; j < backs.length; j++) {
            backs[j].addEventListener('click', function () { show(Math.max(1, currentStep - 1), true); });
        }
        $('finishBtn').addEventListener('click', function () {
            if (busy) { return; }
            var button = $('finishBtn');
            setError('finishError', '');
            var changed = !!(init && state.advertisedIp !== null && networkDiffers());
            var fields = {
                username: $('usernameInput').value.trim(),
                password: $('passwordInput').value,
                confirm: $('confirmInput').value,
                networkChanged: changed ? '1' : '0',
                advertisedIp: state.advertisedIp === null ? '' : state.advertisedIp,
                dedicatedEnabled: state.dedicatedEnabled ? '1' : '0'
            };
            setBusy(button, true, SN.t('Js.Setup.Creating'));
            api('POST', '?handler=Finish', fields).then(function (result) {
                var common = handleCommon(result, 'POST');
                if (common.stop) { return; }
                if (common.message) { setBusy(button, false); setError('finishError', common.message); return; }
                if (result.data && result.data.success) {
                    finished = true;
                    clearStore();
                    $('reviewView').classList.add('is-hidden');
                    $('doneView').classList.remove('is-hidden');
                    var stepper = $('wizStepper');
                    if (stepper) { paintStepper(TOTAL); var cap = $('wizCaption'); if (cap) { cap.textContent = SN.t('Js.Setup.CaptionDone'); } var items = document.querySelectorAll('.wiz-dotitem'); for (var k = 0; k < items.length; k++) { items[k].setAttribute('data-state', 'done'); items[k].removeAttribute('aria-current'); } $('wizFill').style.width = '100%'; }
                    announce(SN.t('Js.Setup.FinishedAnnounce'));
                    $('h-done').focus();
                    return;
                }
                setBusy(button, false);
                var message = (result.data && result.data.message) || SN.t('Js.Setup.FinishFailed');
                var field = result.data && result.data.field;
                var map = { username: 2, password: 2, confirm: 2, network: 3 };
                if (field && map[field]) {
                    show(map[field], true);
                    var errorId = { username: 'usernameError', password: 'passwordError', confirm: 'confirmError', network: 'advertisedError' }[field];
                    setError(errorId, message);
                    return;
                }
                setError('finishError', message);
            });
        });
    }

    // ---- start -----------------------------------------------------------------------------------------------

    loadStore();
    $('startBtn').addEventListener('click', function () { show(2, true); });
    wireAdmin();
    wireNetwork();
    wireDota();
    wireFinish();
    show(state.step, false);
    var firstHeading = $('step-' + currentStep).querySelector('h2');
    if (firstHeading) { firstHeading.focus({ preventScroll: true }); }
})();
