// Deleting a capture session from the captures pages: asks with the site's confirm dialog, calls the API with the web cookie
// and reports the outcome with a toast. onDone runs only after the server removed the session.
function deleteCapture(session, label, onDone) {
    showConfirm(SN.t('Js.Captures.DeleteTitle'), SN.t('Js.Captures.DeleteBody', label), SN.t('Js.Captures.DeleteButton'), 'bg-red-500 text-white hover:bg-red-600', function () {
        fetch('/api/captures/' + encodeURIComponent(session), { method: 'DELETE', credentials: 'same-origin' }).then(function (r) {
            if (r.status === 204 || r.status === 404) {
                showToast(r.status === 204 ? SN.t('Js.Captures.Deleted') : SN.t('Js.Captures.AlreadyGone'), 'success');
                if (onDone) onDone();
                return;
            }
            showToast(r.status === 401 ? SN.t('Js.Captures.NotAdmin') : SN.t('Js.Captures.DeleteFailed', r.status), 'error');
        }).catch(function () {
            showToast(SN.t('Js.Captures.Unreachable'), 'error');
        });
    });
}
