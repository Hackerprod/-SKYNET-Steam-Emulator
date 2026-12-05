using System.ComponentModel;
using System.Windows.Media;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.ViewModels;

/// <summary>View model for one game card in the dashboard grid.</summary>
public sealed class GameCardVm : INotifyPropertyChanged
{
    public GameEntry Game { get; }

    public GameCardVm(GameEntry game)
    {
        Game = game;
        Icon = Images.FromBytes(game.IconPng);
    }

    public string Name => string.IsNullOrWhiteSpace(Game.Name) ? Loc.T("Card.Unnamed") : Game.Name;

    public string Subtitle
    {
        get
        {
            return Game.AppId > 0 ? Loc.T("Card.AppId", Game.AppId) : Loc.T("Card.NoAppId");
        }
    }

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; Raise(nameof(Icon)); Raise(nameof(HasIcon)); Raise(nameof(NoIcon)); }
    }

    public bool HasIcon => _icon != null;
    public bool NoIcon => _icon == null;

    /// <summary>The live process while running, so STOP can terminate it.</summary>
    public System.Diagnostics.Process? RunningProcess { get; set; }

    private bool _isRunning;
    /// <summary>True while a launched instance of this game is alive.</summary>
    public bool IsRunning
    {
        get => _isRunning;
        set { _isRunning = value; Raise(nameof(IsRunning)); Raise(nameof(NotRunning)); Raise(nameof(PlayLabel)); }
    }
    public bool NotRunning => !_isRunning;

    /// <summary>Primary button label: PLAY when idle, STOP while running.</summary>
    public string PlayLabel => _isRunning ? Loc.T("Card.Stop") : Loc.T("Card.Play");

    private Func<string>? _diagStatus;
    /// <summary>One muted line under the game while it is running with "Diagnose problems" on ("Diagnosing... ok", "hung: ..."); empty and hidden otherwise.</summary>
    public string DiagStatus
    {
        get => _diagStatus?.Invoke() ?? "";
        set { var v = value ?? ""; _diagStatus = v.Length == 0 ? null : () => v; Raise(nameof(DiagStatus)); Raise(nameof(HasDiagStatus)); }
    }
    public bool HasDiagStatus => DiagStatus.Length > 0;

    /// <summary>The same line, produced from the current language each time it is read, so it follows a language change (see <see cref="RefreshLanguage"/>).</summary>
    public void SetDiagStatus(Func<string> text)
    {
        _diagStatus = text;
        Raise(nameof(DiagStatus)); Raise(nameof(HasDiagStatus));
    }

    /// <summary>First letter fallback when no icon is available.</summary>
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Substring(0, 1).ToUpperInvariant();

    public void Refresh()
    {
        Icon = Images.FromBytes(Game.IconPng);
        Raise(nameof(Name));
        Raise(nameof(Subtitle));
        Raise(nameof(Initial));
    }

    /// <summary>The texts built in code (name fallback, subtitle, button label, diagnostics line) are read again after a language change.</summary>
    public void RefreshLanguage()
    {
        Raise(nameof(Name));
        Raise(nameof(Subtitle));
        Raise(nameof(Initial));
        Raise(nameof(PlayLabel));
        Raise(nameof(DiagStatus));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
