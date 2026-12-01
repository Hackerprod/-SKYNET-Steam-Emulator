// Deleting a capture session from the captures pages: asks with the site's confirm dialog, calls the API with the web cookie
// and reports the outcome with a toast. onDone runs only after the server removed the session.
function deleteCapture(session, label, onDone) {
    showConfirm('Delete Capture', 'Delete ' + label + '? All its recorded data is removed and this cannot be undone.', 'Delete', 'bg-red-500 text-white hover:bg-red-600', function () {
        fetch('/api/captures/' + encodeURIComponent(session), { method: 'DELETE', credentials: 'same-origin' }).then(function (r) {
            if (r.status === 204 || r.status === 404) {
                showToast(r.status === 204 ? 'Capture deleted.' : 'Capture was already gone.', 'success');
                if (onDone) onDone();
                return;
            }
            showToast(r.status === 401 ? 'Not signed in as an administrator.' : 'Could not delete the capture (' + r.status + ').', 'error');
        }).catch(function () {
            showToast('Could not reach the server.', 'error');
        });
    });
}
