using System.Text;
using Overlay.Core;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamTimeline (STEAMTIMELINE_INTERFACE_V001..V004), every override of the interface in one place. Follows the legacy steam_api SteamTimeline
/// (tag legacy-steam-api): a metadata-only timeline (there is no video recorder). The tooltip, game mode, events and game phases are kept in memory and
/// written as JSON to &lt;data dir&gt;\Timeline\&lt;appid&gt;\&lt;session&gt;.json by a background writer that coalesces bursts of changes
/// (<see cref="CoalescedWriter"/>); the game thread never waits for the disk. DoesEventRecordingExist / DoesGamePhaseRecordingExist complete a call
/// at once with "no recording" (6002, 16 bytes; 6001, 88 bytes). OpenOverlayToGamePhase / OpenOverlayToTimelineEvent show the stored metadata in the
/// overlay (<see cref="OverlayHost.ShowTimeline"/>).
/// Versions: V001 names the tooltip calls SetTimelineStateDescription / ClearTimelineStateDescription; V001-V003 have AddTimelineEvent (not in the
/// legacy, same meaning as AddRangeTimelineEvent with a duration of 0 meaning instant; V001 lists icon, title, description and V002/V003 title,
/// description, icon, so the positions come from the parameter names); V003+ has SetGamePhaseAttribute; V004 has the Instantaneous/Range calls.
/// Client-only (the call results go to the client queue). r[0] = this; handles are u64.
/// Floats: parameters at position 1..3 arrive through the float delegates of the factory (tooltip offset r[2], clear offset r[1], end offset r[2]); the
/// start/duration offsets of the Add*/Start* calls are stack parameters, read from the low 32 bits of their slot.
/// </summary>
internal static class SteamTimeline
{
    private const int MaxPhaseIdBytes = 64;
    private static readonly object Gate = new object();
    private static readonly Dictionary<ulong, Ev> Events = new Dictionary<ulong, Ev>();
    private static readonly List<Phase> Phases = new List<Phase>();
    private static readonly string SessionId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
    private static ulong _nextHandle = 1;
    private static Phase? _active;
    private static string _tooltip = "";
    private static float _tooltipOffset;
    private static int _gameMode;
    private static CoalescedWriter? _writer;

    private sealed class Ev
    {
        public ulong Handle; public string Title = "", Description = "", Icon = ""; public uint Priority; public float StartOffset, EndOffset;
        public double? Duration; public int Clip; public long Created, Updated; public long? Ended;
    }

    private sealed class Phase
    {
        public int Sequence; public string Id = ""; public long Started; public long? Ended;
        public List<string[]> Tags = new List<string[]>();                                          // name, icon, group, priority
        public Dictionary<string, KeyValuePair<string, uint>> Attributes = new Dictionary<string, KeyValuePair<string, uint>>(StringComparer.Ordinal);
    }

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // the call results complete on the client queue
        switch (row.Name)
        {
            case "SetTimelineTooltip": case "SetTimelineStateDescription": return (o, r) => { lock (Gate) { _tooltip = N.ReadStr(r[1]); _tooltipOffset = F(r[2]); Persist(); } return 0; };
            case "ClearTimelineTooltip": case "ClearTimelineStateDescription": return (o, r) => { lock (Gate) { _tooltip = ""; _tooltipOffset = F(r[1]); Persist(); } return 0; };
            case "SetTimelineGameMode": return (o, r) => { lock (Gate) { _gameMode = (int)r[1]; Persist(); } return 0; };
            case "AddInstantaneousTimelineEvent": return (o, r) => (long)AddEvent(N.ReadStr(r[1]), N.ReadStr(r[2]), N.ReadStr(r[3]), (uint)r[4], F(r[5]), 0, (int)r[6], false);
            case "AddRangeTimelineEvent": return (o, r) => (long)AddEvent(N.ReadStr(r[1]), N.ReadStr(r[2]), N.ReadStr(r[3]), (uint)r[4], F(r[5]), F(r[6]), (int)r[7], false);
            case "StartRangeTimelineEvent": return (o, r) => (long)AddEvent(N.ReadStr(r[1]), N.ReadStr(r[2]), N.ReadStr(r[3]), (uint)r[4], F(r[5]), null, (int)r[6], true);
            case "AddTimelineEvent":
            {
                var t = Array.IndexOf(row.ParamNames, "pchTitle") + 1; var d = Array.IndexOf(row.ParamNames, "pchDescription") + 1; var i = Array.IndexOf(row.ParamNames, "pchIcon") + 1;
                if (t == 0 || d == 0 || i == 0) return null;
                return (o, r) => (long)AddEvent(N.ReadStr(r[t]), N.ReadStr(r[d]), N.ReadStr(r[i]), (uint)r[4], F(r[5]), F(r[6]), (int)r[7], false);
            }
            case "UpdateRangeTimelineEvent": return (o, r) => { Update((ulong)r[1], r[2], r[3], r[4], (uint)r[5], (int)r[6]); return 0; };
            case "EndRangeTimelineEvent": return (o, r) => { End((ulong)r[1], F(r[2])); return 0; };
            case "RemoveTimelineEvent": return (o, r) => { lock (Gate) if (Events.Remove((ulong)r[1])) Persist(); return 0; };
            case "DoesEventRecordingExist": return (o, r) =>
            {
                var call = Hub.NewCall();
                Hub.CompleteCall(call, 6002, N.Struct(16, b => N.W64(b, 0, (ulong)r[1])));   // { u64 event id; bool recording exists = false }
                return (long)call;
            };
            case "StartGamePhase": return (o, r) => { lock (Gate) { EndActive(); NewPhase(); Persist(); } return 0; };
            case "EndGamePhase": return (o, r) => { lock (Gate) { EndActive(); Persist(); } return 0; };
            case "SetGamePhaseID": return (o, r) => { lock (Gate) { Active().Id = Truncate(N.ReadStr(r[1]), MaxPhaseIdBytes - 1); Persist(); } return 0; };
            case "DoesGamePhaseRecordingExist": return (o, r) =>
            {
                var call = Hub.NewCall();
                var id = Encoding.UTF8.GetBytes(Truncate(N.ReadStr(r[1]), MaxPhaseIdBytes - 1));
                Hub.CompleteCall(call, 6001, N.Struct(88, b => id.CopyTo(b, 0)));   // { char id[64]; u64 recording ms; u64 longest clip ms; u32 clips; u32 screenshots } all 0
                return (long)call;
            };
            case "AddGamePhaseTag": return (o, r) => { lock (Gate) { var tags = Active().Tags; tags.Add(new[] { N.ReadStr(r[1]), N.ReadStr(r[2]), N.ReadStr(r[3]), ((uint)r[4]).ToString() }); if (tags.Count > MaxTags) tags.RemoveAt(0); Persist(); } return 0; };
            case "SetGamePhaseAttribute": return (o, r) => { lock (Gate) { Active().Attributes[N.ReadStr(r[1])] = new KeyValuePair<string, uint>(N.ReadStr(r[2]), (uint)r[3]); Persist(); } return 0; };
            case "OpenOverlayToGamePhase": return (o, r) => { ShowPhase(N.ReadStr(r[1])); return 0; };
            case "OpenOverlayToTimelineEvent": return (o, r) => { ShowEvent((ulong)r[1]); return 0; };
        }
        return null;
    }

    private static float F(long v) => BitConverter.ToSingle(BitConverter.GetBytes((int)v), 0);
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static ulong AddEvent(string title, string desc, string icon, uint prio, float start, double? duration, int clip, bool open)
    {
        lock (Gate)
        {
            var h = _nextHandle++; var now = Now();
            Events[h] = new Ev { Handle = h, Title = title, Description = desc, Icon = icon, Priority = prio, StartOffset = start, Duration = duration, Clip = clip, Created = now, Updated = now, Ended = open ? (long?)null : now + (long)((duration ?? 0) * 1000) };
            if (Events.Count > MaxEvents) foreach (var old in Events.Keys.OrderBy(k => k).Take(Events.Count - MaxEvents).ToList()) Events.Remove(old);
            Persist();
            return h;
        }
    }

    private static void Update(ulong h, long title, long desc, long icon, uint prio, int clip)
    {
        lock (Gate)
        {
            if (!Events.TryGetValue(h, out var e)) return;
            if (title != 0) e.Title = N.ReadStr(title);
            if (desc != 0) e.Description = N.ReadStr(desc);
            if (icon != 0) e.Icon = N.ReadStr(icon);
            e.Priority = prio; e.Clip = clip; e.Updated = Now();
            Persist();
        }
    }

    private static void End(ulong h, float endOffset)
    {
        lock (Gate)
        {
            if (!Events.TryGetValue(h, out var e) || e.Ended.HasValue) return;
            e.EndOffset = endOffset; e.Ended = Now(); e.Duration = Math.Max(0, (e.Ended.Value - e.Created) / 1000d);
            Persist();
        }
    }

    // A long session keeps the newest entries only: 10000 events, 1000 phases, 1000 tags per phase (the oldest are dropped).
    private const int MaxEvents = 10000, MaxPhases = 1000, MaxTags = 1000;
    private static int _phaseSequence;

    private static Phase NewPhase()
    {
        var p = new Phase { Sequence = ++_phaseSequence, Started = Now() }; Phases.Add(p); _active = p;
        if (Phases.Count > MaxPhases) Phases.RemoveRange(0, Phases.Count - MaxPhases);
        return p;
    }
    private static Phase Active() => _active ?? NewPhase();
    private static void EndActive() { if (_active == null) return; _active.Ended = Now(); _active = null; }

    private static string Truncate(string s, int maxBytes)
    {
        while (s.Length > 0 && Encoding.UTF8.GetByteCount(s) > maxBytes) s = s.Substring(0, s.Length - 1);
        return s;
    }

    private static void Persist()   // called under Gate
    {
        _writer ??= new CoalescedWriter(N.DataPath("Timeline", Srv.C.AppId.ToString(), SessionId + ".json"), Render);
        _writer.MarkDirty();
    }

    private static string Render()
    {
        Dictionary<string, object> snapshot;
        lock (Gate)
            snapshot = new Dictionary<string, object>
            {
                ["AppId"] = Srv.C.AppId, ["SessionId"] = SessionId, ["GameMode"] = _gameMode, ["Tooltip"] = _tooltip, ["TooltipOffsetSeconds"] = _tooltipOffset,
                ["Events"] = Events.Values.OrderBy(e => e.Handle).Select(e => (object)new Dictionary<string, object?>
                {
                    ["Handle"] = e.Handle, ["Title"] = e.Title, ["Description"] = e.Description, ["Icon"] = e.Icon, ["Priority"] = e.Priority, ["StartOffsetSeconds"] = e.StartOffset,
                    ["EndOffsetSeconds"] = e.EndOffset, ["DurationSeconds"] = e.Duration, ["ClipPriority"] = e.Clip, ["CreatedAtUnixMs"] = e.Created, ["UpdatedAtUnixMs"] = e.Updated, ["EndedAtUnixMs"] = e.Ended,
                }).ToList(),
                ["Phases"] = Phases.Select(p => (object)new Dictionary<string, object?>
                {
                    ["Sequence"] = p.Sequence, ["PhaseId"] = p.Id, ["StartedAtUnixMs"] = p.Started, ["EndedAtUnixMs"] = p.Ended,
                    ["Tags"] = p.Tags.Select(t => (object)new Dictionary<string, object> { ["Name"] = t[0], ["Icon"] = t[1], ["Group"] = t[2], ["Priority"] = uint.Parse(t[3]) }).ToList(),
                    ["Attributes"] = p.Attributes.ToDictionary(a => a.Key, a => (object)new Dictionary<string, object> { ["Value"] = a.Value.Key, ["Priority"] = a.Value.Value }),
                }).ToList(),
            };
        return J.Dump(snapshot);   // serialised outside the lock
    }

    // ---- overlay ----

    private static OverlaySummaryItem Item(string label, string value) => new OverlaySummaryItem { Label = label, Value = value, Tone = "accent" };

    private static string Duration(TimeSpan d) => d.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00}", (int)d.TotalHours, d.Minutes, d.Seconds) : string.Format("{0}:{1:00}", (int)d.TotalMinutes, d.Seconds);

    private static DateTime Local(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;

    private static void ShowPhase(string id)
    {
        List<OverlayActivityItem> details; Phase? p; TimeSpan span;
        lock (Gate)
        {
            p = Phases.LastOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            if (p == null) { OverlayHost.ShowTimeline("Game Phase", "The requested phase is not available in this session.", new List<OverlaySummaryItem>(), new List<OverlayActivityItem>()); return; }
            span = TimeSpan.FromMilliseconds(Math.Max(0, (p.Ended ?? Now()) - p.Started));
            var at = Local(p.Started);
            details = p.Attributes.OrderByDescending(a => a.Value.Value).Select(a => new OverlayActivityItem { Title = a.Key, Detail = a.Value.Key, Timestamp = at })
                .Concat(p.Tags.OrderByDescending(t => uint.Parse(t[3])).Select(t => new OverlayActivityItem { Title = string.IsNullOrWhiteSpace(t[2]) ? "Tag" : t[2], Detail = t[0], Timestamp = at })).ToList();
            OverlayHost.ShowTimeline(string.IsNullOrWhiteSpace(p.Id) ? "Game Phase" : p.Id, "Timeline metadata for the selected game phase.",
                new List<OverlaySummaryItem> { Item("DURATION", Duration(span)), Item("ATTRIBUTES", p.Attributes.Count.ToString()), Item("TAGS", p.Tags.Count.ToString()) }, details);
        }
    }

    private static void ShowEvent(ulong h)
    {
        lock (Gate)
        {
            if (!Events.TryGetValue(h, out var e)) { OverlayHost.ShowTimeline("Timeline Event", "The requested event is not available in this session.", new List<OverlaySummaryItem>(), new List<OverlayActivityItem>()); return; }
            OverlayHost.ShowTimeline(string.IsNullOrWhiteSpace(e.Title) ? "Timeline Event" : e.Title, e.Description,
                new List<OverlaySummaryItem> { Item("EVENT ID", e.Handle.ToString()), Item("DURATION", Duration(TimeSpan.FromSeconds(e.Duration ?? 0))), Item("PRIORITY", e.Priority.ToString()) },
                new List<OverlayActivityItem> { new OverlayActivityItem { Title = string.IsNullOrWhiteSpace(e.Title) ? "Timeline event" : e.Title, Detail = e.Description, Timestamp = Local(e.Created) } });
        }
    }
}
