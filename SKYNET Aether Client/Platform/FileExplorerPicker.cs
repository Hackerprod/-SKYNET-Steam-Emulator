using System.Globalization;
using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Services;
namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// The client's own file explorer (tree + toolbar + list), the <see cref="IFilePicker"/> that replaced the OS
/// <c>OpenFileDialog</c> (<c>RealFilePicker</c>, deleted). Ports the server's <c>_FileExplorer.cshtml</c>/
/// <c>file-explorer.js</c> pair (browsing THIS machine's local disks through <see cref="LocalFileBrowser"/> instead of
/// fetching a different machine's over HTTP) onto a fourth <see cref="ModalController"/> (<c>ShellView</c>'s
/// <c>_fileExplorerModal</c>), the same way <c>GameScreen</c>/<c>OptionsScreen</c>/<c>ProfileNameModal</c> already host
/// their own card content. <c>PickFileAsync</c> is the only member <see cref="PickGate"/>/<c>AddGame</c>/<c>GameForm</c>/
/// <c>AvatarEditor</c> ever call; their code does not change at all.
/// <para>
/// Two counters guard background work (the one genuinely new piece of cancellation handling this C# port needs over
/// the server's JS, which only ever talks to one browser tab): <c>_gen</c> (session generation, bumped at the start of
/// every <see cref="PickFileAsync"/> call and at the start of every state-ending transition -- Cancel, Open, and
/// <see cref="ClosedExternally"/>) and <c>_navSeq</c> (main-pane navigate sequence only, mirroring the server's own
/// <c>fxSeq</c>). A background continuation whose captured counter no longer matches is dropped silently: no state
/// mutation, no <c>invalidate()</c>. Tree-expand completions are gated by <c>_gen</c> only (not <c>_navSeq</c>), exactly
/// as the server's own JS gates <c>fxLoadTreeChildren</c> by nothing but its own cache key -- an older main-pane
/// navigate cannot invalidate a newer tree-expand or vice versa. Neither counter cancels the underlying
/// <c>Directory</c>/<c>DriveInfo</c> call mid-syscall; closing the modal mid-enumeration leaves it to finish on the
/// thread pool and throws its result away, it does not stop it instantly.
/// </para>
/// Ids: fx-title, fx-hint, fx-close, fx-back, fx-forward, fx-up, fx-crumbs (+ fx-crumb-{n}), fx-err, fx-tree
/// (+ fx-tree-{n} / fx-tree-{n}-disc, fx-root / fx-root-disc), fx-list (+ fx-list-{n}), fx-picked-text,
/// fx-filter-label, fx-open, fx-cancel. UI thread only (background work always re-enters through the UI
/// <c>SynchronizationContext</c> captured by <c>await</c>, never a raw <c>ContinueWith</c>).
/// </summary>
internal sealed class FileExplorerPicker : IFilePicker
{
    /// <summary>
    /// The off-UI-thread browse call. The default (every real caller) is <see cref="LocalFileBrowser.TryBrowse"/> on the thread pool.
    /// A verification harness can substitute its own async wrapper around that same real call (e.g. to insert a <c>Task.Delay</c> for a
    /// specific test path, so it -- not <see cref="LocalFileBrowser"/> or real timing -- controls which background navigate finishes
    /// first); production code never passes this parameter.
    /// </summary>
    internal delegate Task<(bool Ok, LocalFileBrowser.Listing? Listing, LocalFileBrowser.BrowseError Error)> BrowseFunc(string? path, IReadOnlySet<string>? extensions);

    private readonly ModalController _modal;
    private readonly Action _invalidate;
    private readonly BrowseFunc _browse;

    private int _gen;
    private int _navSeq;
    private TaskCompletionSource<string?>? _pending;

    private string _titleKey = "";
    private string _filterLabel = "";
    private HashSet<string> _extensions = new(StringComparer.OrdinalIgnoreCase);

    private string _currentPath = "";
    private string _parentPath = "";
    private List<LocalFileBrowser.Entry> _entries = new();
    private bool _truncated;
    private LocalFileBrowser.BrowseError _error = LocalFileBrowser.BrowseError.None;

    private readonly List<string> _history = new();
    private int _historyIndex = -1;

    private readonly Dictionary<string, List<LocalFileBrowser.Entry>> _treeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _treeExpanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _treeLoading = new(StringComparer.OrdinalIgnoreCase);

    private string? _pickedPath;

    // Reset at the top of every Render call (§1's engine-mandated id deviation: a full filesystem path is not a safe
    // id suffix, so dynamic rows get a sequential counter instead).
    private int _crumbSeq, _treeSeq, _listSeq;

    public FileExplorerPicker(ModalController modal, Action invalidate, BrowseFunc? browse = null)
    {
        _modal = modal;
        _invalidate = invalidate;
        _browse = browse ?? ((path, extensions) => Task.Run(() => LocalFileBrowser.TryBrowse(path, extensions)));
    }

    public Task<string?> PickFileAsync(string titleKey, string filterKey)
    {
        _gen++;
        _navSeq = 0;
        _pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        _titleKey = titleKey;
        (_extensions, _filterLabel) = ParseFilter(filterKey);

        _currentPath = "";
        _parentPath = "";
        _entries = new();
        _truncated = false;
        _error = LocalFileBrowser.BrowseError.None;
        _history.Clear();
        _historyIndex = -1;
        _treeCache.Clear();
        _treeExpanded.Clear();
        _treeLoading.Clear();
        _pickedPath = null;

        _modal.Show(Render);
        _ = NavigateAsync("", record: true);
        ToggleTreeNode("");   // the synthetic root (This PC): eagerly expanded/loaded, same as the server's own fxBuildTreeRoot
        return _pending.Task;
    }

    /// <summary>The backdrop/Escape case: <see cref="ModalController.Close"/> already ran before this is called (ShellView's self-heal check, same idiom as <c>ProfileNameModal.Closed</c>). Idempotent.</summary>
    public void ClosedExternally() => EndSession(null);

    // ---- read-only introspection (a verification harness asserts against these; nothing in ShellView/PickGate needs them)
    internal string CurrentPath => _currentPath;
    internal bool IsSessionOpen => _pending is not null;

    // ---- session end (Cancel / Open / backdrop-Escape), all the same idempotent shape
    internal void Cancel() => EndSession(null);

    internal void Open()
    {
        if (_pickedPath is null) return;
        EndSession(_pickedPath);
    }

    private void EndSession(string? result)
    {
        if (_pending is null) return;   // already ended; a stale render's button or a repeated self-heal check
        _gen++;
        var pending = _pending;
        _pending = null;
        _modal.Close();   // no-op if a backdrop/Escape click already closed it
        pending.TrySetResult(result);
    }

    // ---- main pane navigation (back / forward / up / breadcrumb / row click), mirrors file-explorer.js's fxNavigate/fxSeq
    internal bool CanBack => _historyIndex > 0;
    internal bool CanForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

    internal void Back()
    {
        if (!CanBack) return;
        _historyIndex--;
        _ = NavigateAsync(_history[_historyIndex], record: false);
    }

    internal void Forward()
    {
        if (!CanForward) return;
        _historyIndex++;
        _ = NavigateAsync(_history[_historyIndex], record: false);
    }

    internal void Up() => _ = NavigateAsync(_parentPath, record: true);

    internal void RowClick(LocalFileBrowser.Entry entry)
    {
        if (entry.Type == "file") { _pickedPath = entry.FullPath; _invalidate(); }
        else _ = NavigateAsync(entry.FullPath, record: true);
    }

    internal Task NavigateAsync(string path, bool record)
    {
        var gen = _gen;
        var seq = ++_navSeq;
        return RunNavigate(path, record, gen, seq);
    }

    private async Task RunNavigate(string path, bool record, int gen, int seq)
    {
        var result = await _browse(path, _extensions);
        if (gen != _gen || seq != _navSeq) return;   // a stray session, or an overtaken double-click back/forward: dropped silently
        var (ok, listing, err) = result;
        if (!ok || listing is null)
        {
            _error = err;
        }
        else
        {
            _error = LocalFileBrowser.BrowseError.None;
            _currentPath = listing.Path;
            _parentPath = listing.Parent;
            _entries = listing.Entries;
            _truncated = listing.Truncated;
            if (record) PushHistory(listing.Path);
        }
        _invalidate();
    }

    private void PushHistory(string path)
    {
        if (_historyIndex + 1 < _history.Count) _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add(path);
        _historyIndex = _history.Count - 1;
    }

    // ---- tree pane (lazy-expanding disclosure per node; the row click also navigates the main pane), mirrors fxLoadTreeChildren/fxToggleChildren.
    // Not gated by _navSeq: each node's fetch is independent and cache-keyed by its own path, same as the server's own JS.
    internal void ToggleTreeNode(string path)
    {
        if (_treeExpanded.Contains(path))
        {
            _treeExpanded.Remove(path);
            _invalidate();
            return;
        }

        _treeExpanded.Add(path);
        EnsureTreeLoaded(path);
    }

    internal void TreeRowClick(string path)
    {
        _ = NavigateAsync(path, record: true);
        _treeExpanded.Add(path);
        EnsureTreeLoaded(path);
    }

    private void EnsureTreeLoaded(string path)
    {
        if (_treeCache.ContainsKey(path) || _treeLoading.Contains(path))
        {
            _invalidate();
            return;
        }

        _treeLoading.Add(path);
        var gen = _gen;
        _ = LoadTreeAsync(path, gen);
    }

    private async Task LoadTreeAsync(string path, int gen)
    {
        var result = await _browse(path, null);   // the tree is dirs-only, regardless of the picker's own file filter
        if (gen != _gen) return;   // a stray session: dropped silently, including the loading flag (the next session already cleared it)
        _treeLoading.Remove(path);
        var (ok, listing, _) = result;
        if (ok && listing is not null) _treeCache[path] = listing.Entries;
        _invalidate();
    }

    // ---- filter parsing (plan §3 step 2): the existing WinForms filter format, "<label> (<pattern>)|<pattern>|...", first group only (no switcher)
    internal static (HashSet<string> Extensions, string Label) ParseFilter(string filterKey)
    {
        var raw = Loc.T(filterKey);
        var groups = raw.Split('|');
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (groups.Length < 2) return (exts, groups.Length > 0 ? groups[0] : "");   // unparsable: no extension filter, as plain as that can be stated

        foreach (var token in groups[1].Split(';'))
        {
            var t = token.Trim();
            if (t.StartsWith("*.", StringComparison.Ordinal)) t = t.Substring(2);
            else if (t.StartsWith("*", StringComparison.Ordinal)) t = t.Substring(1);
            if (t.Length > 0 && t != "*") exts.Add(t.ToLowerInvariant());
        }

        return (exts, groups[0]);
    }

    // ---- markup (FileExplorerPicker.Render, the ModalController content delegate)
    private static string E(string s) => WebUtility.HtmlEncode(s);

    public void Render(MarkupWriter w)
    {
        _crumbSeq = 0;
        _treeSeq = 0;
        _listSeq = 0;

        w.WriteLiteral("<div class=\"ui-card ui-dialog--list fx-dialog\" role=\"dialog\" aria-modal=\"true\" aria-labelledby=\"fx-title\"><div class=\"dota-row-2\">");
        w.WriteLiteral("<h2 id=\"fx-title\" class=\"ui-title\">" + E(Loc.T(_titleKey)) + "</h2>");
        w.WriteLiteral("<button type=\"button\" id=\"fx-close\" class=\"ui-icon-btn dota-btn\" aria-label=\"" + E(Loc.T("Common.Close")) + "\"");
        w.WriteEventAttribute("onclick", (Action)Cancel);
        w.WriteLiteral("><i class=\"fas fa-times\"></i></button></div>");
        w.WriteLiteral("<p id=\"fx-hint\" class=\"dota-hint\">" + E(Loc.T("Client.Explorer.Hint")) + "</p>");

        w.WriteLiteral("<div class=\"fx-toolbar\">");
        w.WriteLiteral("<button type=\"button\" id=\"fx-back\" class=\"ui-icon-btn fx-nav-btn\" aria-label=\"" + E(Loc.T("Client.Explorer.Back")) + "\"" + (CanBack ? "" : " disabled"));
        if (CanBack) w.WriteEventAttribute("onclick", (Action)Back);
        w.WriteLiteral("><i class=\"fas fa-chevron-left\"></i></button>");
        w.WriteLiteral("<button type=\"button\" id=\"fx-forward\" class=\"ui-icon-btn fx-nav-btn\" aria-label=\"" + E(Loc.T("Client.Explorer.Forward")) + "\"" + (CanForward ? "" : " disabled"));
        if (CanForward) w.WriteEventAttribute("onclick", (Action)Forward);
        w.WriteLiteral("><i class=\"fas fa-chevron-right\"></i></button>");
        var canUp = _currentPath.Length > 0;
        w.WriteLiteral("<button type=\"button\" id=\"fx-up\" class=\"ui-btn ui-btn--outline ui-btn--md fx-nav-btn\"" + (canUp ? "" : " disabled"));
        if (canUp) w.WriteEventAttribute("onclick", (Action)Up);
        w.WriteLiteral(">" + E(Loc.T("Client.Explorer.Up")) + "</button>");
        w.WriteLiteral("<div id=\"fx-crumbs\" class=\"ui-browse-path fx-crumbs\">");
        RenderCrumbs(w);
        w.WriteLiteral("</div></div>");

        if (_error != LocalFileBrowser.BrowseError.None)
            w.WriteLiteral("<p id=\"fx-err\" class=\"ui-alert ui-alert--danger ui-alert--strong fx-err\">" + E(Loc.T(ErrorKey(_error))) + "</p>");

        w.WriteLiteral("<div class=\"fx-body\">");
        w.WriteLiteral("<ul id=\"fx-tree\" class=\"ui-browse-list fx-tree\">");
        RenderTreeRoot(w);
        w.WriteLiteral("</ul>");
        w.WriteLiteral("<ul id=\"fx-list\" class=\"ui-browse-list fx-list\">");
        RenderList(w);
        w.WriteLiteral("</ul></div>");

        w.WriteLiteral("<div class=\"dota-form\">");
        var pickedText = _pickedPath ?? Loc.T("Client.Explorer.NoneSelected");
        w.WriteLiteral("<div id=\"fx-picked-text\" class=\"ui-input dota-dota-picked-text\">" + E(pickedText) + "</div>");
        w.WriteLiteral("<p id=\"fx-filter-label\" class=\"fx-filter-label\">" + E(_filterLabel) + "</p>");
        w.WriteLiteral("<div class=\"dota-row-4\">");
        w.WriteLiteral("<button type=\"button\" id=\"fx-cancel\" class=\"ui-btn ui-btn--outline dota-cancel\"");
        w.WriteEventAttribute("onclick", (Action)Cancel);
        w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button>");
        var canOpen = _pickedPath is not null;
        w.WriteLiteral("<button type=\"button\" id=\"fx-open\" class=\"ui-btn ui-btn--primary ui-btn--dims ui-btn--md dota-dota-picked-btn\"" + (canOpen ? "" : " disabled"));
        if (canOpen) w.WriteEventAttribute("onclick", (Action)Open);
        w.WriteLiteral(">" + E(Loc.T("Client.Explorer.Open")) + "</button></div></div></div>");
    }

    private static string ErrorKey(LocalFileBrowser.BrowseError e) => e switch
    {
        LocalFileBrowser.BrowseError.NotFound => "Client.Explorer.Err.NotFound",
        LocalFileBrowser.BrowseError.DriveNotReady => "Client.Explorer.Err.DriveNotReady",
        _ => "Client.Explorer.Err.AccessDenied",
    };

    private void RenderCrumbs(MarkupWriter w)
    {
        var path = _currentPath;
        if (path.Length == 0) return;
        var drive = path.Substring(0, 2);
        var rest = path.Length > 3 ? path.Substring(3).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
        var acc = drive + "\\";
        WriteCrumb(w, drive + "\\", acc);
        foreach (var segment in rest)
        {
            acc = acc.EndsWith('\\') ? acc + segment : acc + "\\" + segment;
            WriteCrumb(w, segment, acc);
        }
    }

    private void WriteCrumb(MarkupWriter w, string label, string full)
    {
        w.WriteLiteral("<button type=\"button\" id=\"fx-crumb-" + _crumbSeq++ + "\" class=\"ui-btn ui-btn--outline fx-crumb\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _ = NavigateAsync(full, record: true); }));
        w.WriteLiteral(">" + E(label) + "</button>");
    }

    private void RenderList(MarkupWriter w)
    {
        if (_entries.Count == 0)
        {
            w.WriteLiteral("<li class=\"ui-empty-row\">" + E(Loc.T("Client.Explorer.Empty")) + "</li>");
        }

        foreach (var entry in _entries)
        {
            var isFile = entry.Type == "file";
            var captured = entry;
            w.WriteLiteral("<li><button type=\"button\" id=\"fx-list-" + _listSeq++ + "\" class=\"dota-row " + (isFile ? "dota-box" : "dota-box-2") + "\"");
            w.WriteEventAttribute("onclick", (Action)(() => RowClick(captured)));
            w.WriteLiteral("><i class=\"fas " + (isFile ? "fa-file" : entry.Type == "drive" ? "fa-hdd" : "fa-folder") + " dota-box-3\"></i>");
            w.WriteLiteral("<span class=\"dota-box-4\">" + E(entry.Name) + "</span>");
            w.WriteLiteral("<span class=\"fx-meta\">" + E(MetaText(entry)) + "</span></button></li>");
        }

        if (_truncated) w.WriteLiteral("<li class=\"ui-empty-row\">" + E(Loc.T("Client.Explorer.Truncated")) + "</li>");
    }

    private static string MetaText(LocalFileBrowser.Entry e)
    {
        var bits = new List<string>();
        if (e.Type == "file" && e.SizeBytes is { } sz) bits.Add(FormatSize(sz));
        if (e.ModifiedUtc is { } m) bits.Add(m.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
        return string.Join(" · ", bits);
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
    }

    /// <summary>The synthetic root (This PC), always shown; its own disclosure only toggles visibility (its children, the drive list, are loaded eagerly by <see cref="PickFileAsync"/>), mirroring the server's <c>fxBuildTreeRoot</c>.</summary>
    private void RenderTreeRoot(MarkupWriter w)
    {
        var open = _treeExpanded.Contains("");
        w.WriteLiteral("<li id=\"fx-root\"><button type=\"button\" id=\"fx-root-disc\" class=\"dota-row dota-box-2 fx-tree-row\"");
        w.WriteEventAttribute("onclick", (Action)(() => ToggleTreeNode("")));
        w.WriteLiteral("><i class=\"fas fa-chevron-right fx-disclosure" + (open ? " fx-disclosure--open" : "") + "\"></i>");
        w.WriteLiteral("<i class=\"fas fa-server dota-box-3\"></i><span class=\"dota-box-4\">" + E(Loc.T("Client.Explorer.ThisPC")) + "</span></button>");
        if (open) RenderTreeChildren(w, "");
        w.WriteLiteral("</li>");
    }

    private void RenderTreeChildren(MarkupWriter w, string path)
    {
        w.WriteLiteral("<ul class=\"fx-tree-children\">");
        if (_treeCache.TryGetValue(path, out var kids))
        {
            foreach (var entry in kids)
            {
                var id = "fx-tree-" + _treeSeq++;
                var childOpen = _treeExpanded.Contains(entry.FullPath);
                var captured = entry.FullPath;
                w.WriteLiteral("<li><button type=\"button\" id=\"" + id + "\" class=\"dota-row dota-box-2 fx-tree-row\"");
                w.WriteEventAttribute("onclick", (Action)(() => TreeRowClick(captured)));
                w.WriteLiteral("><i id=\"" + id + "-disc\" class=\"fas fa-chevron-right fx-disclosure" + (childOpen ? " fx-disclosure--open" : "") + "\"");
                w.WriteEventAttribute("onclick", (UiEventHandler)(e => { e.StopPropagation(); ToggleTreeNode(captured); }));
                w.WriteLiteral("></i><i class=\"fas " + (entry.Type == "drive" ? "fa-hdd" : "fa-folder") + " dota-box-3\"></i>");
                w.WriteLiteral("<span class=\"dota-box-4\">" + E(entry.Name) + "</span></button>");
                if (childOpen) RenderTreeChildren(w, entry.FullPath);
                w.WriteLiteral("</li>");
            }
        }

        w.WriteLiteral("</ul>");
    }
}
