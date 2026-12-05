using System.ComponentModel;
using System.Windows.Media;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.ViewModels;

/// <summary>View model for one user card in the Users view.</summary>
public sealed class UserItemVm : INotifyPropertyChanged
{
    private static readonly SolidColorBrush Online = new((Color)ColorConverter.ConvertFromString("#3B82F6"));
    private static readonly SolidColorBrush Offline = new((Color)ColorConverter.ConvertFromString("#888888"));
    private static readonly SolidColorBrush InGame = new((Color)ColorConverter.ConvertFromString("#4ADE80"));

    private readonly PresenceLevel _level;
    private readonly WebUser _user;
    private readonly Func<uint, string?>? _gameNameResolver;

    public UserItemVm(WebUser user, Func<uint, string?>? gameNameResolver = null)
    {
        _user = user;
        _gameNameResolver = gameNameResolver;
        _level = user.Level;
        IsOnline = _level != PresenceLevel.Offline;
        Avatar = Images.FromBytes(user.AvatarPng);
        AvatarBrush = Avatar != null
            ? new ImageBrush(Avatar) { Stretch = Stretch.UniformToFill }
            : null;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(_user.DisplayName) ? Loc.T("User.Player") : _user.DisplayName;
    public bool IsOnline { get; }
    public ImageSource? Avatar { get; }
    public ImageBrush? AvatarBrush { get; }
    public bool HasAvatar => Avatar != null;
    public bool NoAvatar => Avatar == null;
    public string Initial => DisplayName.Substring(0, 1).ToUpperInvariant();
    public string StatusText => BuildStatusText(_user, _gameNameResolver);
    public Brush StatusBrush => _level == PresenceLevel.InGame ? InGame : _level == PresenceLevel.Online ? Online : Offline;
    public Brush DotBrush => StatusBrush;

    /// <summary>The status line and the fallback name are built from the current language each time; this tells the card to read them again.</summary>
    public void RefreshLanguage()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Initial)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string BuildStatusText(WebUser user, Func<uint, string?>? gameNameResolver)
    {
        switch (user.Level)
        {
            case PresenceLevel.Offline:
                return Loc.T("Status.Offline");
            case PresenceLevel.Online:
                return Loc.T("Status.Online");
        }

        var name = user.AppId != 0 ? gameNameResolver?.Invoke(user.AppId) : null;
        if (string.IsNullOrWhiteSpace(name))
            name = user.AppId != 0 ? Loc.T("User.App", user.AppId) : Loc.T("User.InGame");
        var text = Loc.T("User.Playing", name);
        return string.IsNullOrWhiteSpace(user.PresenceDetail) ? text : text + " - " + user.PresenceDetail;
    }
}
