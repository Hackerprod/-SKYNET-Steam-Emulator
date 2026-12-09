/* The server's file explorer (tree + toolbar + list), modal #fxExplorer from Pages/Shared/_FileExplorer.cshtml. Shared
   by the admin Dota page, the first-run wizard, and Workshop's two folder pickers (steamcmd path, import folder - the
   hosting page wires #fxFolderBtn itself, since there are two different targets to fill). The listing comes from
   data-browse-url (+"&ext=" for pickMode="file", never for the tree's own dirs-only expand calls). */
var fxSeq = 0, fxParent = '', fxCurrent = '', fxTreeCache = {};
var fxHistory = [], fxHistoryIndex = -1;

function fxEl() { return document.getElementById('fxExplorer'); }
function fxMode() { return fxEl().getAttribute('data-pick-mode'); }
function fxExt() { return fxEl().getAttribute('data-ext') || ''; }
function fxBaseUrl() { return fxEl().getAttribute('data-browse-url'); }
function fxUrl(path, dirsOnly) {
    var url = fxBaseUrl() + (fxBaseUrl().indexOf('?') >= 0 ? '&' : '?') + 'path=' + encodeURIComponent(path || '');
    var ext = fxExt();
    if (!dirsOnly && ext) { url += '&ext=' + encodeURIComponent(ext); }
    return url;
}
function fxShow(show) { fxEl().classList.toggle('is-hidden', !show); }

function openFileExplorer() {
    document.getElementById('fxPickedPath').value = '';
    var text = document.getElementById('fxPickedText');
    if (text) { text.textContent = SN.t('Js.Admin.Explorer.NoneSelected'); }
    var openBtn = document.getElementById('fxOpenBtn');
    if (openBtn) { openBtn.disabled = true; }
    var folderBtn = document.getElementById('fxFolderBtn');
    if (folderBtn) { folderBtn.disabled = true; }
    var filterLabel = document.getElementById('fxFilterLabel');
    if (filterLabel) { var ext = fxExt(); filterLabel.textContent = ext ? '*.' + ext : ''; }
    fxError('');
    fxHistory = []; fxHistoryIndex = -1;
    fxTreeCache = {};
    fxBuildTreeRoot();
    fxUpdateNavButtons();
    fxShow(true);
    fxNavigate('', true);
}
function closeFileExplorer() {
    var el = fxEl();
    if (el && !el.classList.contains('is-hidden')) { fxShow(false); fxSeq++; }
}
function fxError(text) {
    var el = document.getElementById('fxErr');
    el.textContent = text || '';
    el.classList.toggle('is-hidden', !text);
}

// ---- back / forward / up / breadcrumb -------------------------------------------------------------------------
function fxNavigate(path, record) {
    var seq = ++fxSeq;
    fxError('');
    fetch(fxUrl(path, false), {
        credentials: 'include',
        cache: 'no-store',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    }).then(function (resp) {
        return resp.json();
    }).then(function (data) {
        if (seq !== fxSeq) return;
        if (!data || !data.success) {
            fxError(data && data.message ? data.message : SN.t('Js.Admin.Common.OpenFolderFailed'));
            return;
        }
        fxRenderList(data);
        if (record) { fxPushHistory(data.path || ''); }
    }).catch(function () {
        if (seq === fxSeq) fxError(SN.t('Js.Admin.Common.ServerUnreachable'));
    });
}
function fxPushHistory(path) {
    fxHistory = fxHistory.slice(0, fxHistoryIndex + 1);
    fxHistory.push(path);
    fxHistoryIndex = fxHistory.length - 1;
    fxUpdateNavButtons();
}
function fxUpdateNavButtons() {
    document.getElementById('fxBack').disabled = fxHistoryIndex <= 0;
    document.getElementById('fxForward').disabled = fxHistoryIndex < 0 || fxHistoryIndex >= fxHistory.length - 1;
}
function fxBack() {
    if (fxHistoryIndex <= 0) return;
    fxHistoryIndex--;
    fxNavigate(fxHistory[fxHistoryIndex], false);
    fxUpdateNavButtons();
}
function fxForward() {
    if (fxHistoryIndex < 0 || fxHistoryIndex >= fxHistory.length - 1) return;
    fxHistoryIndex++;
    fxNavigate(fxHistory[fxHistoryIndex], false);
    fxUpdateNavButtons();
}
function fxUp() { fxNavigate(fxParent, true); }

function fxRenderCrumbs(path) {
    var crumbs = document.getElementById('fxCrumbs');
    crumbs.textContent = '';
    if (!path) { return; }
    var drive = path.substring(0, 2);
    var rest = path.substring(3).split(/[\\/]/).filter(function (s) { return s.length > 0; });
    var acc = drive + '\\';
    addCrumb(drive + '\\', acc);
    rest.forEach(function (segment) {
        acc = acc + (acc.charAt(acc.length - 1) === '\\' ? '' : '\\') + segment;
        addCrumb(segment, acc);
    });
    function addCrumb(label, full) {
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'ui-btn ui-btn--outline fx-crumb';
        b.textContent = label;
        b.onclick = function () { fxNavigate(full, true); };
        crumbs.appendChild(b);
    }
}

// ---- list pane --------------------------------------------------------------------------------------------------
function fxSize(bytes) {
    if (bytes < 1024) return bytes + ' B';
    if (bytes < 1048576) return (bytes / 1024).toFixed(1) + ' KB';
    if (bytes < 1073741824) return (bytes / 1048576).toFixed(1) + ' MB';
    return (bytes / 1073741824).toFixed(1) + ' GB';
}
function fxRenderList(data) {
    fxCurrent = data.path || '';
    fxParent = data.parent || '';
    document.getElementById('fxUp').disabled = !fxCurrent;
    fxRenderCrumbs(fxCurrent);
    if (fxMode() === 'folder') {
        document.getElementById('fxPickedText').textContent = fxCurrent || SN.t('Js.Admin.Common.Drives');
        var folderBtn = document.getElementById('fxFolderBtn');
        if (folderBtn) { folderBtn.disabled = !fxCurrent; }
    }
    var list = document.getElementById('fxList');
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
        b.className = 'dota-row ' + (isFile ? 'dota-box' : 'dota-box-2');
        var icon = document.createElement('i');
        icon.className = 'fas ' + (isFile ? 'fa-file' : entry.type === 'drive' ? 'fa-hdd' : 'fa-folder') + ' dota-box-3';
        var label = document.createElement('span');
        label.className = 'dota-box-4';
        label.textContent = entry.name;
        var meta = document.createElement('span');
        meta.className = 'fx-meta';
        var bits = [];
        if (isFile && entry.sizeBytes !== null && entry.sizeBytes !== undefined) { bits.push(fxSize(entry.sizeBytes)); }
        if (entry.modifiedUtc) { bits.push(new Date(entry.modifiedUtc).toLocaleDateString()); }
        meta.textContent = bits.join(' · ');
        b.appendChild(icon);
        b.appendChild(label);
        b.appendChild(meta);
        b.onclick = function () { isFile ? fxPickFile(entry.fullPath) : fxNavigate(entry.fullPath, true); };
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
function fxPickFile(fullPath) {
    document.getElementById('fxPickedPath').value = fullPath;
    document.getElementById('fxPickedText').textContent = fullPath;
    document.getElementById('fxOpenBtn').disabled = false;
}

// ---- tree pane: one synthetic root (the server's disks), lazy-expanding drive/folder rows below it --------------
function fxToggleChildren(ul, disc) {
    var opening = ul.classList.contains('is-hidden');
    ul.classList.toggle('is-hidden', !opening);
    disc.classList.toggle('fx-disclosure--open', opening);
}
function fxLoadTreeChildren(path, ul) {
    if (fxTreeCache[path]) {
        fxRenderTreeChildren(ul, fxTreeCache[path]);
        return;
    }
    fetch(fxUrl(path, true), {
        credentials: 'include',
        cache: 'no-store',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    }).then(function (resp) {
        return resp.json();
    }).then(function (data) {
        if (!data || !data.success) { return; }
        fxTreeCache[path] = data.entries;
        fxRenderTreeChildren(ul, data.entries);
    }).catch(function () { });
}
function fxRenderTreeChildren(ul, entries) {
    ul.textContent = '';
    entries.forEach(function (entry) {
        var li = document.createElement('li');
        var row = document.createElement('button');
        row.type = 'button';
        row.className = 'dota-row dota-box-2 fx-tree-row';
        var disc = document.createElement('i');
        disc.className = 'fas fa-chevron-right fx-disclosure';
        var icon = document.createElement('i');
        icon.className = 'fas ' + (entry.type === 'drive' ? 'fa-hdd' : 'fa-folder') + ' dota-box-3';
        var label = document.createElement('span');
        label.className = 'dota-box-4';
        label.textContent = entry.name;
        var childUl = document.createElement('ul');
        childUl.className = 'fx-tree-children is-hidden';
        disc.onclick = function (e) {
            e.stopPropagation();
            if (childUl.classList.contains('is-hidden')) { fxLoadTreeChildren(entry.fullPath, childUl); }
            fxToggleChildren(childUl, disc);
        };
        row.onclick = function () {
            fxNavigate(entry.fullPath, true);
            fxLoadTreeChildren(entry.fullPath, childUl);
            childUl.classList.remove('is-hidden');
            disc.classList.add('fx-disclosure--open');
        };
        row.appendChild(disc);
        row.appendChild(icon);
        row.appendChild(label);
        li.appendChild(row);
        li.appendChild(childUl);
        ul.appendChild(li);
    });
}
function fxBuildTreeRoot() {
    var tree = document.getElementById('fxTree');
    tree.textContent = '';
    var rootLi = document.createElement('li');
    rootLi.id = 'fxRoot';
    var rootRow = document.createElement('button');
    rootRow.type = 'button';
    rootRow.className = 'dota-row dota-box-2 fx-tree-row';
    var disc = document.createElement('i');
    disc.className = 'fas fa-chevron-right fx-disclosure fx-disclosure--open';
    var icon = document.createElement('i');
    icon.className = 'fas fa-server dota-box-3';
    var label = document.createElement('span');
    label.className = 'dota-box-4';
    label.textContent = SN.t('Js.Admin.Explorer.ServerRoot');
    var childUl = document.createElement('ul');
    childUl.className = 'fx-tree-children';
    rootRow.onclick = function () { fxToggleChildren(childUl, disc); };
    rootRow.appendChild(disc);
    rootRow.appendChild(icon);
    rootRow.appendChild(label);
    rootLi.appendChild(rootRow);
    rootLi.appendChild(childUl);
    tree.appendChild(rootLi);
    fxLoadTreeChildren('', childUl);
}
