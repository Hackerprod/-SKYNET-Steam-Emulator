/* The Dota 2 folder browser (server-side listing, modal #dotaBrowse from Pages/Shared/_DotaBrowser.cshtml). Shared by the admin Dota page
   and the first-run wizard. The page decides what "Use this" does; the listing comes from the URL in data-browse-url on #dotaBrowse. */
var dotaBrowseSeq = 0, dotaBrowseParent = '', dotaBrowseCurrent = '';

function dotaBrowseUrl(path) {
    return document.getElementById('dotaBrowse').getAttribute('data-browse-url') + '&path=' + encodeURIComponent(path || '');
}
function showDotaBrowse(show) {
    document.getElementById('dotaBrowse').classList.toggle('is-hidden', !show);
}
function openDotaBrowse() {
    document.getElementById('dotaPickedExe').value = '';
    document.getElementById('dotaPickedText').textContent = SN.t('Js.Admin.Dota.NoneSelected');
    document.getElementById('dotaPickedBtn').disabled = true;
    dotaBrowseError('');
    showDotaBrowse(true);
    loadDotaDir('');
}
function closeDotaBrowse() {
    var el = document.getElementById('dotaBrowse');
    if (el && !el.classList.contains('is-hidden')) { showDotaBrowse(false); dotaBrowseSeq++; }
}
function dotaBrowseError(text) {
    var el = document.getElementById('dotaBrowseErr');
    el.textContent = text || '';
    el.classList.toggle('is-hidden', !text);
}
function dotaBrowseUp() {
    loadDotaDir(dotaBrowseParent);
}
async function loadDotaDir(path) {
    var seq = ++dotaBrowseSeq;
    dotaBrowseError('');
    try {
        var resp = await fetch(dotaBrowseUrl(path), {
            credentials: 'include',
            cache: 'no-store',
            headers: { 'X-Requested-With': 'XMLHttpRequest' }
        });
        var data = await resp.json();
        if (seq !== dotaBrowseSeq) return;
        if (!data || !data.success) {
            dotaBrowseError(data && data.message ? data.message : SN.t('Js.Admin.Common.OpenFolderFailed'));
            return;
        }
        renderDotaDir(data);
    } catch (e) {
        if (seq === dotaBrowseSeq) dotaBrowseError(SN.t('Js.Admin.Common.ServerUnreachable'));
    }
}
function renderDotaDir(data) {
    dotaBrowseCurrent = data.path || '';
    dotaBrowseParent = data.parent || '';
    document.getElementById('dotaBrowsePath').textContent = dotaBrowseCurrent || SN.t('Js.Admin.Common.Drives');
    document.getElementById('dotaBrowseUp').disabled = !dotaBrowseCurrent;
    var list = document.getElementById('dotaBrowseList');
    list.textContent = '';
    if (!data.entries.length) {
        var empty = document.createElement('li');
        empty.className = 'ui-empty-row';
        empty.textContent = SN.t('Js.Admin.Common.NoFolders');
        list.appendChild(empty);
    }
    data.entries.forEach(function (entry) {
        var li = document.createElement('li');
        var b = document.createElement('button');
        b.type = 'button';
        var isFile = entry.type === 'file';
        b.className = 'dota-row ' +
            (isFile ? 'dota-box' : 'dota-box-2');
        var icon = document.createElement('i');
        icon.className = 'fas ' + (isFile ? 'fa-file' : entry.type === 'drive' ? 'fa-hdd' : 'fa-folder') + ' dota-box-3';
        var label = document.createElement('span');
        label.className = 'dota-box-4';
        label.textContent = entry.name;
        b.appendChild(icon);
        b.appendChild(label);
        b.onclick = function () { isFile ? pickDotaExe(entry.fullPath) : loadDotaDir(entry.fullPath); };
        li.appendChild(b);
        list.appendChild(li);
    });
    if (data.truncated) {
        var more = document.createElement('li');
        more.className = 'ui-empty-row';
        more.textContent = SN.t('Js.Admin.Common.ListTruncated');
        list.appendChild(more);
    }
}
function pickDotaExe(fullPath) {
    document.getElementById('dotaPickedExe').value = fullPath;
    document.getElementById('dotaPickedText').textContent = fullPath;
    document.getElementById('dotaPickedBtn').disabled = false;
}
