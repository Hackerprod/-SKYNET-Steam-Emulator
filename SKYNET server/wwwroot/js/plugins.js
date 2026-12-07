// Export, import and rollback of Game Coordinator plugins and backend modules: the /admin/plugins handlers, shared by the coordinators card
// and the Backends pages. A page that uses it carries a form with an antiforgery token (any <form method="post"> of the Razor tag helpers).
var SnPlugins = (function () {
    var PAGE = '/admin/plugins';

    function token() {
        var input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function post(handler, body) {
        return fetch(PAGE + '?handler=' + handler, {
            method: 'POST', body: body, credentials: 'include',
            headers: { 'RequestVerificationToken': token(), 'X-Requested-With': 'XMLHttpRequest' }
        }).then(function (resp) {
            return resp.json().catch(function () { return null; });
        }).catch(function () { return null; });
    }

    // Shows the answer as a toast and tells whether it was a success.
    function report(data) {
        if (!data) { showToast(SN.t('Js.Plugins.Unreachable'), 'error'); return false; }
        showToast(data.message || SN.t('Js.Plugins.NotCompleted'), data.success ? 'success' : 'error');
        return !!data.success;
    }

    function exportPlugin(kind, id) {
        var url = PAGE + '?handler=Export&kind=' + encodeURIComponent(kind) + '&id=' + encodeURIComponent(id);
        return fetch(url, { credentials: 'include', headers: { 'X-Requested-With': 'XMLHttpRequest' } }).then(function (resp) {
            if (!resp.ok) {
                return resp.json().then(report, function () { report(null); });
            }
            return resp.blob().then(function (blob) {
                var link = document.createElement('a');
                link.href = URL.createObjectURL(blob);
                link.download = kind + '-' + id + '.zip';
                document.body.appendChild(link);
                link.click();
                link.remove();
                setTimeout(function () { URL.revokeObjectURL(link.href); }, 10000);
            });
        }).catch(function () { report(null); });
    }

    var MAX_ZIP_MIB = 64;

    function importZip(kind, file, done) {
        // The server refuses a larger upload; saying so here avoids sending it at all.
        if (file.size > MAX_ZIP_MIB * 1024 * 1024) {
            showToast(SN.t('Js.Plugins.ZipTooLarge', MAX_ZIP_MIB), 'error');
            if (done) done();
            return Promise.resolve();
        }
        var body = new FormData();
        body.append('kind', kind);
        body.append('zipFile', file, file.name);
        return post('Import', body).then(function (data) { report(data); if (done) done(); }); // i18n-ignore: handler name
    }

    // Opens the file chooser, then imports the chosen zip. done() runs when the answer is in (success or not).
    function pick(kind, done) {
        var input = document.createElement('input');
        input.type = 'file';
        input.accept = '.zip,application/zip';
        input.onchange = function () { if (input.files.length) importZip(kind, input.files[0], done); };
        input.click();
    }

    function rollback(kind, id, done) {
        var body = new FormData();
        body.append('kind', kind);
        body.append('id', id);
        return post('Rollback', body).then(function (data) { report(data); if (done) done(); }); // i18n-ignore: handler name
    }

    return { exportPlugin: exportPlugin, pick: pick, rollback: rollback };
})();
