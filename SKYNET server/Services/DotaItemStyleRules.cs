using SKYNET_server.Models;

namespace SKYNET_server.Services;

/// <summary>
/// Per user and item style rules shared by the state service and the GC self-check
/// fixture: the selected style and the unlocked-styles mask live in
/// <see cref="ApiDotaItemStyle"/> rows, independent of the equipment rows.
/// </summary>
public static class DotaItemStyleRules
{
    /// <summary>Wire value meaning "no change" (CMsgAdjustItemEquippedState.style_index default).</summary>
    public const uint KeepStyle = 255;

    /// <summary>Highest style index tracked in the 32-bit unlock mask.</summary>
    public const uint MaxStyleIndex = 30;

    /// <summary>A style exists when it is the default style or below the declared style count.</summary>
    public static bool StyleExists(ApiDotaItem item, uint style) =>
        style == 0 || (style <= MaxStyleIndex && style < item.StyleCount);

    public static ApiDotaItemStyle? Find(List<ApiDotaItemStyle>? styles, uint defIndex) =>
        styles?.FirstOrDefault(entry => entry.DefIndex == defIndex);

    /// <summary>
    /// Selects a style. <see cref="KeepStyle"/> keeps the stored one. Returns the resulting
    /// state, or null when the style does not exist for the item.
    /// </summary>
    public static ApiDotaItemStyle? Select(ApiDotaItem item, List<ApiDotaItemStyle> styles, ulong steamId, uint style)
    {
        if (style == KeepStyle)
        {
            return Clone(Find(styles, item.DefIndex) ?? new ApiDotaItemStyle { SteamId = steamId, DefIndex = item.DefIndex });
        }

        if (!StyleExists(item, style))
        {
            return null;
        }

        var entry = GetOrAdd(styles, steamId, item.DefIndex);
        entry.Style = style;
        return Clone(entry);
    }

    /// <summary>
    /// Unlocks a style (ORs its bit into the stored mask) and selects it. Returns the
    /// resulting state, or null when the style does not exist for the item.
    /// </summary>
    public static ApiDotaItemStyle? Unlock(ApiDotaItem item, List<ApiDotaItemStyle> styles, ulong steamId, uint style)
    {
        if (style == KeepStyle || !StyleExists(item, style))
        {
            return null;
        }

        var entry = GetOrAdd(styles, steamId, item.DefIndex);
        if (style != 0)
        {
            entry.UnlockMask |= 1u << (int)style;
        }

        entry.Style = style;
        return Clone(entry);
    }

    public static ApiDotaItemStyle Clone(ApiDotaItemStyle entry) => new()
    {
        SteamId = entry.SteamId,
        DefIndex = entry.DefIndex,
        Style = entry.Style,
        UnlockMask = entry.UnlockMask
    };

    private static ApiDotaItemStyle GetOrAdd(List<ApiDotaItemStyle> styles, ulong steamId, uint defIndex)
    {
        var entry = Find(styles, defIndex);
        if (entry == null)
        {
            entry = new ApiDotaItemStyle { SteamId = steamId, DefIndex = defIndex };
            styles.Add(entry);
        }

        return entry;
    }
}
