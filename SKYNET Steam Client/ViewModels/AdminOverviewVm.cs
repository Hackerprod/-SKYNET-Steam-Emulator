using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.ViewModels;

/// <summary>Display-ready wrapper around <see cref="AdminOverview"/> for the Admin view. Its texts are fixed in the language current when it is built; the window builds a new one when the language changes.</summary>
public sealed class AdminOverviewVm
{
    public AdminOverviewVm(AdminOverview data)
    {
        var uptime = DateTime.UtcNow - data.ServerStartTime;
        UptimeText = uptime.TotalDays >= 1
            ? Loc.T("Admin.UptimeDays", (int)uptime.TotalDays, uptime.Hours, uptime.Minutes)
            : Loc.T("Admin.UptimeHours", (int)uptime.TotalHours, uptime.Minutes);
        StartedAtText = data.ServerStartTime.ToLocalTime().ToString("g");
        HostAddressesText = data.HostAddresses.Count > 0 ? string.Join(", ", data.HostAddresses) : Loc.T("Admin.None");

        AdvertisedIp = string.IsNullOrWhiteSpace(data.GameServerSettings.AdvertisedServerIp)
            ? Loc.T("Admin.NotSet")
            : data.GameServerSettings.AdvertisedServerIp;
        DedicatedEnabledText = Loc.T(data.GameServerSettings.DedicatedEnabled ? "Common.Yes" : "Common.No");
        DedicatedBindIp = data.GameServerSettings.DedicatedBindIp;
        DedicatedPortStart = data.GameServerSettings.DedicatedPortStart;

        Users = data.Users
            .Select(u => new AdminRowVm(
                string.IsNullOrWhiteSpace(u.PersonaName) ? $"#{u.SteamId}" : u.PersonaName,
                string.Equals(u.GameState, "offline", StringComparison.OrdinalIgnoreCase) ? Loc.T("Admin.UserOffline") : u.GameState))
            .ToList();
        UsersCountText = Loc.N("Users.Count.one", "Users.Count.other", Users.Count);

        Lobbies = data.Lobbies
            .Select(l => new AdminRowVm(
                Loc.T("Admin.Lobby.Title", l.SteamId),
                Loc.N("Admin.Lobby.Sub.one", "Admin.Lobby.Sub.other", l.Members.Count, l.OwnerSteamId, l.AppId)))
            .ToList();
        LobbiesCountText = Loc.N("Admin.Lobbies.one", "Admin.Lobbies.other", Lobbies.Count);

        GameServers = data.GameServers
            .Select(g => new AdminRowVm(
                string.IsNullOrWhiteSpace(g.ServerName) ? Loc.T("Admin.Server.Title", g.SteamId) : g.ServerName,
                Loc.T("Admin.Server.Sub", Loc.T(g.Dedicated ? "Admin.Dedicated" : "Admin.Listen"), string.IsNullOrWhiteSpace(g.MapName) ? "?" : g.MapName, g.Port, g.AppId)))
            .ToList();
        GameServersCountText = Loc.N("Admin.Servers.one", "Admin.Servers.other", GameServers.Count);
    }

    public string UptimeText { get; }
    public string StartedAtText { get; }
    public string HostAddressesText { get; }
    public string AdvertisedIp { get; }
    public string DedicatedEnabledText { get; }
    public string DedicatedBindIp { get; }
    public int DedicatedPortStart { get; }
    public string UsersCountText { get; }
    public string LobbiesCountText { get; }
    public string GameServersCountText { get; }
    public List<AdminRowVm> Users { get; }
    public List<AdminRowVm> Lobbies { get; }
    public List<AdminRowVm> GameServers { get; }
}

public sealed class AdminRowVm
{
    public AdminRowVm(string title, string subtitle)
    {
        Title = title;
        Subtitle = subtitle;
    }

    public string Title { get; }
    public string Subtitle { get; }
}
