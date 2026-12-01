// Helpers shared by the Backends admin pages: DOM building, formatting and the cookie-authenticated JSON fetch.
var Bk = (function () {
    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text !== undefined && text !== null) e.textContent = text;
        return e;
    }

    function chip(text, tone, icon) {
        var c = el('span', 'bk-chip' + (tone ? ' ' + tone : ''));
        if (icon) c.appendChild(el('i', 'fas ' + icon));
        c.appendChild(document.createTextNode(text));
        return c;
    }

    function api(path, options) {
        return fetch(path, Object.assign({ credentials: 'same-origin' }, options || {})).then(function (r) {
            if (r.status === 401) throw new Error('Session expired. Sign in again.');
            if (r.status === 404) throw new Error('Not found');
            if (!r.ok) throw new Error('Request failed (' + r.status + ')');
            return r.json();
        });
    }

    function pad(n) { return n < 10 ? '0' + n : '' + n; }

    function clock(iso) {
        var d = new Date(iso);
        return pad(d.getHours()) + ':' + pad(d.getMinutes()) + ':' + pad(d.getSeconds());
    }

    function ago(iso) {
        if (!iso) return 'never';
        var s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000));
        if (s < 5) return 'just now';
        if (s < 60) return s + ' s ago';
        if (s < 3600) return Math.floor(s / 60) + ' min ago';
        if (s < 86400) return Math.floor(s / 3600) + ' h ago';
        return Math.floor(s / 86400) + ' d ago';
    }

    function size(chars) {
        if (chars < 1024) return chars + ' B';
        if (chars < 1048576) return (chars / 1024).toFixed(1) + ' KB';
        return (chars / 1048576).toFixed(1) + ' MB';
    }

    function copy(text) {
        function done() { if (window.showToast) showToast('Copied.', 'success'); }
        if (navigator.clipboard && window.isSecureContext) {
            navigator.clipboard.writeText(text).then(done);
            return;
        }
        var t = document.createElement('textarea');
        t.value = text;
        t.style.position = 'fixed';
        t.style.opacity = '0';
        document.body.appendChild(t);
        t.select();
        try { document.execCommand('copy'); done(); } catch (e) { }
        document.body.removeChild(t);
    }

    var hotSeen = {};

    var STATE_TONE = { loaded: 'green', error: 'red', disabled: '' };
    var STATE_ICON = { loaded: 'fa-circle-check', error: 'fa-triangle-exclamation', disabled: 'fa-ban' };

    // Chips that describe a module: state, hot-reload indication, conflicts.
    function stateChips(m) {
        var box = el('div', 'bk-chips');
        box.appendChild(chip(m.state, STATE_TONE[m.state] || '', STATE_ICON[m.state] || 'fa-circle'));
        if (m.loadedUtc) {
            var key = m.id + m.loadedUtc;
            var fresh = Date.now() - new Date(m.loadedUtc).getTime() < 15000 && !hotSeen[key];
            hotSeen[key] = true;
            box.appendChild(chip('loaded ' + clock(m.loadedUtc) + (m.reloads > 1 ? ' / ' + m.reloads + ' loads' : ''), 'blue' + (fresh ? ' hot' : ''), 'fa-rotate'));
        }
        (m.conflicts || []).forEach(function (c) { box.appendChild(chip('conflict: ' + c, 'yellow', 'fa-triangle-exclamation')); });
        return box;
    }

    function hostChips(m) {
        var box = el('div', 'bk-chips');
        if (!m.hosts.length) box.appendChild(chip('no hosts', ''));
        m.hosts.forEach(function (h) { var c = chip(h, 'host'); c.title = h; box.appendChild(c); });
        return box;
    }

    function stat(label, value, tone) {
        var wrap = el('div', 'bk-stat');
        wrap.appendChild(el('dt', '', label));
        var dd = el('dd', tone || '', value);
        dd.title = value;
        wrap.appendChild(dd);
        return wrap;
    }

    function stats(m) {
        var c = m.counters;
        var grid = el('dl', 'bk-stats');
        grid.appendChild(stat('Requests', c.requests.toLocaleString()));
        grid.appendChild(stat('Emulated', c.emulated.toLocaleString()));
        grid.appendChild(stat('Forwarded', c.forwarded.toLocaleString()));
        grid.appendChild(stat('Errors', c.errors.toLocaleString(), c.errors > 0 ? 'red' : ''));
        grid.appendChild(stat('WS open', c.wsActive.toLocaleString(), c.wsActive > 0 ? 'green' : ''));
        grid.appendChild(stat('WS opened', c.wsOpened.toLocaleString()));
        grid.appendChild(stat('WS frames', c.wsFrames.toLocaleString()));
        grid.appendChild(stat('Last request', ago(c.lastRequestUtc)));
        grid.appendChild(stat('Data', m.data.documents + (m.data.documents === 1 ? ' doc / ' : ' docs / ') + size(m.data.chars)));
        return grid;
    }

    return { el: el, chip: chip, api: api, clock: clock, ago: ago, size: size, copy: copy, stateChips: stateChips, hostChips: hostChips, stats: stats };
})();
