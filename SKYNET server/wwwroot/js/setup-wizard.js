/* First-run setup wizard. No framework. Passwords and the setup code are never written to storage; the other answers live in
   sessionStorage so a reload keeps them. Everything the server decides (code, rules, paths) is checked again on the server. */
(function () {
    'use strict';

    var root = document.getElementById('wizRoot');
    if (!root) { return; }

    var STORE = 'skynet.setup.v1';
    var STEP_NAMES = ['Code', 'Administrator', 'Network', 'Review'];
    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
        var verified = root.getAttribute('data-verified') === 'true';

    var state = { step: verified ? 2 : 1, username: '', advertisedIp: null, dedicatedEnabled: null };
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
                if (verified && typeof saved.step === 'number' && saved.step >= 2 && saved.step <= 4) { state.step = saved.step; }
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
            return { stop: false, message: 'Cannot reach the server. Check that it is running and try again.' };
        }
        if (result.status === 404) {
            if (finished) { window.location.replace('/admin'); } else { window.location.reload(); }
            return { stop: true };
        }
        if (result.status === 401) {
            announce('The setup session ended. Enter the code again.');
            setTimeout(function () { window.location.reload(); }, 1200);
            return { stop: true, message: 'The setup session ended. Enter the code again.' };
        }
        if (method === 'POST' && result.status === 400 && !result.data) {
            setTimeout(function () { window.location.reload(); }, 1500);
            return { stop: true, message: 'This page expired. Reloading...' };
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
            el.classList.remove('hidden');
        } else {
            span.textContent = '';
            el.classList.add('hidden');
        }
        var input = el.previousElementSibling && el.previousElementSibling.tagName === 'INPUT' ? el.previousElementSibling : null;
        var field = { codeError: 'codeInput', usernameError: 'usernameInput', passwordError: 'passwordInput', confirmError: 'confirmInput', advertisedError: 'advertisedInput' }[id];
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
        if (fill) { fill.style.width = ((n - 1) / 3 * 100) + '%'; }
        var caption = $('wizCaption');
        if (caption) { caption.textContent = 'Step ' + n + ' of 4 · ' + STEP_NAMES[n - 1]; }
    }

    function show(n, focus) {
        if (!$('step-' + n)) { n = 1; }
        if (n >= 4 && !$('passwordInput').value && verified) {
            // After a reload the password is gone on purpose.
            n = 2;
            setTimeout(function () { setError('passwordError', 'Enter the password again (it is never kept).'); }, 0);
        }
        currentStep = n;
        for (var i = 1; i <= 4; i++) {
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
        if (n === 4) { fillReview(); }
        announce('Step ' + n + ' of 4: ' + STEP_NAMES[n - 1]);
        if (focus) {
            var heading = section.querySelector('h2');
            if (heading) { heading.focus({ preventScroll: false }); }
        }
    }

    // ---- step 1: code ---------------------------------------------------------------------------------

    function wireCode() {
        var form = $('codeForm');
        var input = $('codeInput');
        var button = $('codeBtn');
        input.addEventListener('input', function () {
            var clean = input.value.toUpperCase().replace(/[^A-Z0-9]/g, '').slice(0, 8);
            input.value = clean.length > 4 ? clean.slice(0, 4) + '-' + clean.slice(4) : clean;
            setError('codeError', '');
        });
        form.addEventListener('submit', function (event) {
            event.preventDefault();
            if (busy) { return; }
            setError('codeError', '');
            if (input.value.replace(/-/g, '').length !== 8) {
                setError('codeError', 'The code has 8 characters, for example ABCD-2345.');
                input.focus();
                return;
            }
            setBusy(button, true, 'Checking...');
            api('POST', '?handler=Verify', { code: input.value }).then(function (result) {
                setBusy(button, false);
                var common = handleCommon(result, 'POST');
                if (common.stop) { if (common.message) { setError('codeError', common.message); } return; }
                if (common.message) { setError('codeError', common.message); return; }
                if (result.status === 200 && result.data && result.data.verified) {
                    state.step = Math.max(2, state.step);
                    saveStore();
                    window.location.reload();
                    return;
                }
                if (result.status === 429) {
                    setError('codeError', (result.data && result.data.message) || 'Too many wrong codes. Wait a few minutes.');
                    button.disabled = true;
                    setTimeout(function () { button.disabled = false; }, 30000);
                    return;
                }
                input.value = '';
                setError('codeError', (result.data && result.data.message) || 'That code is not correct.');
                input.focus();
            });
        });
        input.focus();
    }

    // ---- step 2: administrator ------------------------------------------------------------------------

    function strength(password) {
        var len = password.length;
        if (len === 0) { return { level: 0, text: '10 to 128 characters. A phrase of several words works well.' }; }
        if (len < 10) { return { level: 1, text: 'Too short: ' + (10 - len) + ' more character' + (10 - len === 1 ? '' : 's') + '.' }; }
        var classes = (/[a-z]/.test(password) ? 1 : 0) + (/[A-Z]/.test(password) ? 1 : 0) + (/[0-9]/.test(password) ? 1 : 0) + (/[^A-Za-z0-9]/.test(password) ? 1 : 0);
        if (len >= 16 || (len >= 12 && classes >= 3)) { return { level: 4, text: 'Strong.' }; }
        if (len >= 12) { return { level: 3, text: 'Good.' }; }
        return { level: 2, text: 'Acceptable. Longer is better.' };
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
                button.setAttribute('aria-label', showIt ? 'Hide password' : 'Show password');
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
            if (!/^[A-Za-z0-9._-]{3,32}$/.test(username)) { local = ['usernameError', 'Use 3 to 32 characters: letters, digits, dot, underscore, dash.', user]; }
            else if (pass.value.length < 10) { local = ['passwordError', 'Use at least 10 characters for the password.', pass]; }
            else if (pass.value !== confirm.value) { local = ['confirmError', 'The two passwords do not match.', confirm]; }
            if (local) { setError(local[0], local[1]); local[2].focus(); return; }

            var button = section.querySelector('button[type=submit]');
            setBusy(button, true, 'Checking...');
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
                    if (errors[k]) { setError(k + 'Error', errors[k]); first = first || $(k + 'Input'); }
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
            if (!data) { setError('advertisedError', 'Could not read the current settings. Reload the page.'); return; }
            var net = data.network;
            $('advertisedInput').value = state.advertisedIp !== null ? state.advertisedIp : net.advertisedIp;
            setSwitch(state.dedicatedEnabled !== null ? state.dedicatedEnabled : net.dedicatedEnabled);
            $('netBind').textContent = net.bindIp;
            $('netPort').textContent = String(net.portStart);
            $('netSteamCmd').textContent = (data.steamCmd.found ? 'Found: ' : 'Not found: ') + data.steamCmd.path;
            var chips = $('ipChips');
            chips.textContent = '';
            data.hostIps.forEach(function (ip) {
                var b = document.createElement('button');
                b.type = 'button';
                b.setAttribute('data-ip', ip);
                b.setAttribute('aria-pressed', 'false');
                b.className = 'wiz-chip min-h-[44px] px-4 rounded-lg border border-skynet-border text-xs font-mono text-gray-300 hover:border-gray-500 focus-visible:outline focus-visible:outline-2 focus-visible:outline-skynet-accent';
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
            setBusy(button, true, 'Checking...');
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
                setError('advertisedError', (result.data && result.data.message) || 'That address cannot be used.');
                $('advertisedInput').focus();
            });
        });
        $('networkSkip').addEventListener('click', function () {
            if (init) { $('advertisedInput').value = init.network.advertisedIp; setSwitch(init.network.dedicatedEnabled); paintChips(); }
            state.advertisedIp = null; state.dedicatedEnabled = null; saveStore();
            show(4, true);
        });
    }

    // ---- step 4: review and finish ----------------------------------------------------------------------

    function fillReview() {
        $('sumUser').textContent = $('usernameInput').value.trim();
        var net = 'Unchanged from the current settings';
        if (init && state.advertisedIp !== null && networkDiffers()) {
            net = 'Advertised IP: ' + (state.advertisedIp || 'automatic') + '. Dedicated servers: ' + (state.dedicatedEnabled ? 'on' : 'off');
        }
        $('sumNet').textContent = net;
        setError('finishError', '');
    }

    function wireFinish() {
        var edits = document.querySelectorAll('[data-edit]');
        for (var i = 0; i < edits.length; i++) {
            edits[i].addEventListener('click', function (event) { show(parseInt(event.currentTarget.getAttribute('data-edit'), 10), true); });
        }
        var backs = document.querySelectorAll('[data-back]');
        for (var j = 0; j < backs.length; j++) {
            backs[j].addEventListener('click', function () { show(Math.max(2, currentStep - 1), true); });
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
            setBusy(button, true, 'Creating...');
            api('POST', '?handler=Finish', fields).then(function (result) {
                var common = handleCommon(result, 'POST');
                if (common.stop) { return; }
                if (common.message) { setBusy(button, false); setError('finishError', common.message); return; }
                if (result.data && result.data.success) {
                    finished = true;
                    clearStore();
                    $('reviewView').classList.add('hidden');
                    $('doneView').classList.remove('hidden');
                    var stepper = document.querySelector('nav[aria-label="Setup progress"]');
                    if (stepper) { paintStepper(4); var cap = $('wizCaption'); if (cap) { cap.textContent = 'Setup complete'; } var items = document.querySelectorAll('.wiz-dotitem'); for (var k = 0; k < items.length; k++) { items[k].setAttribute('data-state', 'done'); items[k].removeAttribute('aria-current'); } $('wizFill').style.width = '100%'; }
                    announce('Setup finished. You can go to the panel now.');
                    $('h-done').focus();
                    return;
                }
                setBusy(button, false);
                var message = (result.data && result.data.message) || 'Setup could not be completed.';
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
    if (!verified) {
        wireCode();
        paintStepper(1);
        return;
    }

    wireAdmin();
    wireNetwork();
    wireFinish();
    // The server rendered steps 2-5 because the cookie was valid when the page was built; confirm it still is.
    api('GET', '?handler=Status').then(function (result) {
        var common = handleCommon(result, 'GET');
        if (common.stop) { return; }
        if (result.data && result.data.verified === false) { window.location.reload(); }
    });
    show(state.step >= 2 ? state.step : 2, false);
    var firstHeading = $('step-' + currentStep).querySelector('h2');
    if (firstHeading) { firstHeading.focus({ preventScroll: true }); }
})();
