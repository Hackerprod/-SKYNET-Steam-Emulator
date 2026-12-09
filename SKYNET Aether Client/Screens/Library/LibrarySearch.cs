using System.Globalization;
using SKYNET.Client.Models;

namespace SKYNET.Aether.Client.Screens.Library;

/// <summary>
/// The library search, the WPF launcher's rule (FilterCard): the typed text is trimmed; a game matches when its displayed name contains it (case-insensitive, ordinal) or
/// when its AppID in decimal contains it; empty text matches everything. Pure: no state, no engine types.
/// </summary>
internal static class LibrarySearch
{
    /// <summary>The name a card shows: the game's own, or <paramref name="unnamed"/> (the <c>Card.Unnamed</c> text) when it is empty or white space.</summary>
    public static string DisplayName(GameEntry game, string unnamed) => string.IsNullOrWhiteSpace(game.Name) ? unnamed : game.Name;

    public static bool Matches(GameEntry game, string? text, string unnamed)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return true;
        return DisplayName(game, unnamed).Contains(q, StringComparison.OrdinalIgnoreCase)
            || game.AppId.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<GameEntry> Filter(IEnumerable<GameEntry> games, string? text, string unnamed) => games.Where(g => Matches(g, text, unnamed));

    /// <summary>
    /// What the grid shows: <paramref name="sorted"/> (already in the chosen order: the sort applies to the filtered set) filtered by the text, and which text goes with it. No games at all is
    /// <see cref="LibraryList.Empty"/>; games but none matching is <see cref="LibraryList.NoMatch"/>. <paramref name="total"/> is every game (the count text stays the total, as the launcher's).
    /// </summary>
    public static LibraryView View(IEnumerable<GameEntry> sorted, int total, string? text, string unnamed)
    {
        var shown = Filter(sorted, text, unnamed).ToList();
        return new LibraryView(shown, total == 0 ? LibraryList.Empty : shown.Count == 0 ? LibraryList.NoMatch : LibraryList.Games);
    }
}

internal enum LibraryList { Games, Empty, NoMatch }

internal sealed record LibraryView(List<GameEntry> Shown, LibraryList State);
