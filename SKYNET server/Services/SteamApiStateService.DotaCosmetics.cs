using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKYNET_server.Json;
using SKYNET_server.Models;

namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    private const uint DotaUnequipSlot = 0xFFFF;
    private const uint DotaGlobalLoadoutClass = 1000;

    private static readonly JsonSerializerOptions DotaEquipmentJsonOptions = SkynetJsonSerializerOptions.CreateCompatible();

    // Script-facing shape of one equipment entry. ItemId/SteamId/UpdatedAt are
    // intentionally absent: they are recomputed server-side on save so scripts
    // never handle persistence-owned values directly.
    private sealed class DotaEquipmentJsonEntry
    {
        public uint HeroId { get; set; }
        public string? HeroName { get; set; }
        public string? Slot { get; set; }
        public uint SlotId { get; set; }
        public uint DefIndex { get; set; }
        public uint Style { get; set; }
    }


    public ApiDotaCosmeticOverview? GetDotaCosmeticsOverview(string token, string? search, uint? heroId, int take = 300)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return null;
            }

            IEnumerable<ApiDotaItem> items = _state.DotaItems.Values;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var needle = search.Trim();
                items = items.Where(item =>
                    item.DefIndex.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    item.Prefab.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    item.Slot.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    item.HeroNames.Any(hero => hero.Contains(needle, StringComparison.OrdinalIgnoreCase)));
            }

            if (heroId is > 0)
            {
                items = items.Where(item => item.HeroIds.Contains(heroId.Value));
            }

            return new ApiDotaCosmeticOverview
            {
                Summary = BuildDotaCosmeticSummaryLocked(),
                Items = items
                    .OrderBy(item => item.HeroIds.Count == 0)
                    .ThenBy(item => item.HeroNames.FirstOrDefault() ?? string.Empty)
                    .ThenBy(item => item.Slot)
                    .ThenBy(item => item.Name)
                    .Take(Math.Clamp(take, 25, 1000))
                    .Select(CloneDotaItem)
                    .ToList(),
                Equipment = _state.DotaEquipment.Values
                    .SelectMany(item => item)
                    .OrderBy(item => item.HeroName)
                    .ThenBy(item => item.Slot)
                    .Select(CloneDotaEquipment)
                    .ToList(),
                Users = _state.Users.Values.OrderBy(user => user.PersonaName).Select(CloneUser).ToList()
            };
        }
    }

    public ApiDotaItemImportResult ImportDotaCosmetics(string token, ApiDotaImportRequest request)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return new ApiDotaItemImportResult { Success = false, Message = "Not authorized." };
            }
        }

        lock (_importLock)
        {
            return ImportDotaCosmeticsCore(request.DotaPath);
        }
    }

    /// <summary>
    /// The same import as the admin button, run with no token by the server itself after a game update and by the first-run wizard
    /// (behind its setup-session gate) for the folder it just saved. Never waits: if an import
    /// is already running it reports that instead of queueing, and it never throws.
    /// </summary>
    public ApiDotaItemImportResult ImportDotaCosmeticsAfterUpdate()
    {
        if (!Monitor.TryEnter(_importLock))
        {
            return new ApiDotaItemImportResult { Success = false, Message = "another catalog import is running" };
        }

        try
        {
            return ImportDotaCosmeticsCore(null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ApiDotaItemImportResult { Success = false, Message = ex.GetType().Name };
        }
        finally
        {
            Monitor.Exit(_importLock);
        }
    }

    // The facts of an import are stored as separate fields (the admin card shows them as rows); LastImportStatus keeps the sentence
    // other readers use. A failure keeps the facts of the previous successful import and only sets the error.
    private static void RecordImportSuccess(ApiDotaCosmeticSettings settings, string importPath, string pakPath, int itemCount, int heroCount,
        int skippedCount, bool versionDetected, uint detectedClientVersion, string? steamInfPath, string? versionError)
    {
        settings.DotaPath = importPath;
        if (settings.ClientVersion == 0 && versionDetected)
        {
            settings.ClientVersion = detectedClientVersion;
        }
        settings.LastImportAt = DateTime.UtcNow;
        settings.HasImportDetails = true;
        settings.LastImportSource = pakPath;
        settings.LastImportSkipped = skippedCount;
        settings.LastImportError = string.Empty;
        settings.LastImportStatus = versionDetected
            ? $"OK: {itemCount} items, {heroCount} heroes from {pakPath}; {skippedCount} hero items without slot excluded; ClientVersion={settings.ClientVersion} ({steamInfPath})"
            : $"OK: {itemCount} items, {heroCount} heroes from {pakPath}; {skippedCount} hero items without slot excluded; ClientVersion not configured ({versionError})";
    }

    private static void RecordImportFailure(ApiDotaCosmeticSettings settings, string importPath, string message)
    {
        settings.DotaPath = importPath;
        settings.LastImportAt = DateTime.UtcNow;
        settings.LastImportStatus = $"ERROR: {message}";
        settings.LastImportError = message;
    }

    private readonly object _importLock = new();

    private ApiDotaItemImportResult ImportDotaCosmeticsCore(string? dotaPath)
    {
        var requestedPath = string.IsNullOrWhiteSpace(dotaPath) ? GetConfiguredDotaPath() : dotaPath;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return new ApiDotaItemImportResult { Success = false, Message = "Dota 2 was not found automatically. Enter the Dota 2 folder path." };
        }

        var importPath = ResolveDotaContentPath(requestedPath);
        try
        {
            var pakPath = ResolvePakPath(importPath);
            var itemsText = VpkTextReader.ReadText(pakPath, "scripts/items/items_game.txt");
            var heroesText = ReadHeroesText(pakPath);
            var heroIds = DotaItemsGameParser.ParseHeroIds(heroesText);
            var heroSlots = DotaItemsGameParser.ParseHeroSlots(heroesText);
            var parseDiagnostics = new DotaItemsGameParser.ParseDiagnostics();
            var items = DotaItemsGameParser.ParseItems(itemsText, heroIds, parseDiagnostics);
            var versionDetected = DotaSteamInfReader.TryReadClientVersion(importPath, out var detectedClientVersion, out var steamInfPath, out var versionError);

            lock (_sync)
            {
                _state.DotaItems = items.ToDictionary(item => item.DefIndex);
                _state.DotaHeroIds = heroIds;
                _state.DotaHeroSlots = heroSlots;
                RecordImportSuccess(_state.DotaCosmetics, importPath, pakPath, items.Count, heroIds.Count,
                    parseDiagnostics.SlotlessHeroItems.Count, versionDetected, detectedClientVersion, steamInfPath, versionError);
                TouchDotaEquipmentVersionLocked();
                // The item catalog changed: persist it (routine flushes skip it).
                RequestCatalogFlush();
            }

            return new ApiDotaItemImportResult
            {
                Success = true,
                Message = "Item catalog updated.",
                ItemCount = items.Count,
                HeroCount = heroIds.Count,
                SourcePath = pakPath
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            lock (_sync)
            {
                RecordImportFailure(_state.DotaCosmetics, importPath, ex.Message);
                SaveState();
            }

            return new ApiDotaItemImportResult
            {
                Success = false,
                Message = ex.Message,
                SourcePath = importPath
            };
        }
    }

    public bool EquipDotaItemFromAdmin(string token, ApiDotaEquipItemRequest request)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return false;
            }

            var changed = EquipDotaItemLocked(request.SteamId, request.HeroId, request.HeroName, request.SlotId, request.Slot, request.DefIndex, request.Style);
            if (changed == null)
            {
                return false;
            }

            TouchDotaEquipmentVersionLocked();
            SaveState();
            EnqueueFriendEvents(request.SteamId, "dota_equipment_changed", PersonaChangeRichPresence);
            return true;
        }
    }

    public bool ClearDotaEquipmentFromAdmin(string token, ulong steamId)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return false;
            }

            _state.DotaEquipment.Remove(steamId);
            TouchDotaEquipmentVersionLocked();
            SaveState();
            EnqueueFriendEvents(steamId, "dota_equipment_changed", PersonaChangeRichPresence);
            return true;
        }
    }

    private ApiDotaRuntimeInventory GetDotaRuntimeInventory(ulong steamId)
    {
        lock (_sync)
        {
            var items = _state.DotaItems.Values
                .Where(item => !item.IsDefault && !item.IsTool)
                .OrderBy(item => item.DefIndex)
                .Select(CloneDotaItem)
                .ToList();
            var equipment = _state.DotaEquipment.TryGetValue(steamId, out var equipped)
                ? equipped.Select(CloneDotaEquipment).ToList()
                : new List<ApiDotaEquipment>();
            var ownedItems = equipment
                .Where(item => item.DefIndex != 0)
                .Select(item => item.DefIndex)
                .Distinct()
                .Select(defIndex => _state.DotaItems.TryGetValue(defIndex, out var catalogItem) ? CloneDotaItem(catalogItem) : null)
                .OfType<ApiDotaItem>()
                .OrderBy(item => item.DefIndex)
                .ToList();

            return new ApiDotaRuntimeInventory
            {
                SteamId = steamId,
                Items = items,
                OwnedItems = ownedItems,
                Equipment = equipment,
                ItemStyles = _state.DotaItemStyles.TryGetValue(steamId, out var itemStyles)
                    ? itemStyles.Select(CloneDotaItemStyle).ToList()
                    : new List<ApiDotaItemStyle>(),
                Version = BuildDotaInventoryVersionLocked()
            };
        }
    }

    private List<ApiDotaEquipment> EquipDotaItemFromGameCoordinator(ulong steamId, ulong itemId, uint heroId, uint slotId, uint style)
    {
        lock (_sync)
        {
            var defIndex = ResolveDefIndexFromItemIdLocked(steamId, itemId);
            if (defIndex == 0 && itemId != 0)
            {
                return new List<ApiDotaEquipment>();
            }

            var changed = EquipDotaItemLocked(steamId, heroId, string.Empty, slotId, string.Empty, defIndex, style, slotIdIsExplicit: true);
            if (changed == null)
            {
                return new List<ApiDotaEquipment>();
            }

            if (changed.Count == 0)
            {
                return changed;
            }

            TouchDotaEquipmentVersionLocked();
            SaveState();
            return changed;
        }
    }

    private uint ResolveDotaItemDefFromGameCoordinator(ulong steamId, ulong itemId)
    {
        lock (_sync)
        {
            return ResolveDefIndexFromItemIdLocked(steamId, itemId);
        }
    }

    private string GetDotaEquipmentJson(ulong steamId)
    {
        lock (_sync)
        {
            var entries = _state.DotaEquipment.TryGetValue(steamId, out var equipment)
                ? equipment.Select(item => new DotaEquipmentJsonEntry
                {
                    HeroId = item.HeroId,
                    HeroName = item.HeroName,
                    Slot = item.Slot,
                    SlotId = item.SlotId,
                    DefIndex = item.DefIndex,
                    Style = item.Style
                }).ToList()
                : new List<DotaEquipmentJsonEntry>();

            return JsonSerializer.Serialize(entries, DotaEquipmentJsonOptions);
        }
    }

    private bool SetDotaEquipmentJson(ulong steamId, string json)
    {
        lock (_sync)
        {
            if (!_state.Users.ContainsKey(steamId))
            {
                return false;
            }

            // Older script runtimes persisted an empty equipment table as "{}"; treat it as an empty list.
            var trimmed = string.IsNullOrWhiteSpace(json) ? "[]" : json.Trim();
            if (trimmed == "{}")
            {
                trimmed = "[]";
            }

            List<DotaEquipmentJsonEntry>? entries;
            try
            {
                entries = JsonSerializer.Deserialize<List<DotaEquipmentJsonEntry>>(trimmed, DotaEquipmentJsonOptions);
            }
            catch (JsonException)
            {
                return false;
            }

            entries ??= new List<DotaEquipmentJsonEntry>();
            if (entries.Count > 1024)
            {
                return false;
            }

            var now = DateTime.UtcNow;
            var rebuilt = new List<ApiDotaEquipment>();
            foreach (var entry in entries)
            {
                if (entry == null || entry.DefIndex == 0 || !_state.DotaItems.TryGetValue(entry.DefIndex, out var catalogItem))
                {
                    continue;
                }

                var heroName = entry.HeroName;
                if (string.IsNullOrWhiteSpace(heroName))
                {
                    heroName = catalogItem.HeroNames.FirstOrDefault(hero => _state.DotaHeroIds.TryGetValue(hero, out var id) && id == entry.HeroId)
                        ?? catalogItem.HeroNames.FirstOrDefault()
                        ?? $"hero_{entry.HeroId}";
                }

                var slotName = !string.IsNullOrWhiteSpace(entry.Slot)
                    ? entry.Slot!
                    : !string.IsNullOrWhiteSpace(catalogItem.Slot) ? catalogItem.Slot : $"slot_{entry.SlotId}";

                rebuilt.Add(new ApiDotaEquipment
                {
                    SteamId = steamId,
                    HeroId = entry.HeroId,
                    HeroName = heroName,
                    Slot = slotName,
                    SlotId = entry.SlotId,
                    DefIndex = entry.DefIndex,
                    ItemId = BuildDotaItemInstanceId(steamId, entry.DefIndex),
                    Style = entry.Style == 255 ? 0 : entry.Style,
                    UpdatedAt = now
                });
            }

            _state.DotaEquipment[steamId] = NormalizeDotaEquipmentList(rebuilt);
            TouchDotaEquipmentVersionLocked();
            SaveState();
            EnqueueFriendEvents(steamId, "dota_equipment_changed", PersonaChangeRichPresence);
            return true;
        }
    }

    private string GetDotaCatalogItemJson(uint defIndex)
    {
        lock (_sync)
        {
            if (!_state.DotaItems.TryGetValue(defIndex, out var item))
            {
                return string.Empty;
            }

            return JsonSerializer.Serialize(new
            {
                item.DefIndex,
                item.Name,
                item.Slot,
                item.Prefab,
                item.QualityId,
                item.HeroIds,
                item.HeroNames
            }, DotaEquipmentJsonOptions);
        }
    }

    private ApiDotaItemStyle? SetDotaItemStyleFromGameCoordinator(ulong steamId, ulong itemId, uint style) =>
        ChangeDotaItemStyleFromGameCoordinator(steamId, itemId, style, DotaItemStyleRules.Select);

    private ApiDotaItemStyle? UnlockDotaItemStyleFromGameCoordinator(ulong steamId, ulong itemId, uint style) =>
        ChangeDotaItemStyleFromGameCoordinator(steamId, itemId, style, DotaItemStyleRules.Unlock);

    // Selecting or unlocking a style works for any catalog item, equipped or not; it
    // fails (null) only when the user, the item or the style index does not exist.
    private ApiDotaItemStyle? ChangeDotaItemStyleFromGameCoordinator(
        ulong steamId,
        ulong itemId,
        uint style,
        Func<ApiDotaItem, List<ApiDotaItemStyle>, ulong, uint, ApiDotaItemStyle?> change)
    {
        lock (_sync)
        {
            var defIndex = ResolveDefIndexFromItemIdLocked(steamId, itemId);
            if (defIndex == 0 || !_state.Users.ContainsKey(steamId) || !_state.DotaItems.TryGetValue(defIndex, out var item))
            {
                return null;
            }

            if (!_state.DotaItemStyles.TryGetValue(steamId, out var styles))
            {
                styles = new List<ApiDotaItemStyle>();
                _state.DotaItemStyles[steamId] = styles;
            }

            var before = DotaItemStyleRules.Find(styles, defIndex);
            var beforeStyle = before?.Style ?? 0;
            var beforeMask = before?.UnlockMask ?? 0;
            var result = change(item, styles, steamId, style);
            if (result == null)
            {
                return null;
            }

            SyncDotaEquipmentStyleLocked(steamId, defIndex, result.Style);
            if (result.Style != beforeStyle || result.UnlockMask != beforeMask)
            {
                TouchDotaEquipmentVersionLocked();
                SaveState();
            }

            return result;
        }
    }

    // The equipment rows keep a copy of the item style for compatibility.
    private void SyncDotaEquipmentStyleLocked(ulong steamId, uint defIndex, uint style)
    {
        if (!_state.DotaEquipment.TryGetValue(steamId, out var equipment))
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var equipped in equipment.Where(item => item.DefIndex == defIndex && item.Style != style))
        {
            equipped.Style = style;
            equipped.UpdatedAt = now;
        }
    }

    private void UpsertDotaMatchSnapshot(ApiDotaMatch snapshot)
    {
        lock (_sync)
        {
            if (!IsPersistableDotaMatchSnapshot(snapshot))
            {
                if (_state.DotaMatches.Remove(snapshot.LobbyId))
                {
                    SaveState();
                }

                return;
            }

            foreach (var player in snapshot.Players)
            {
                player.Equipment = _state.DotaEquipment.TryGetValue(player.SteamId, out var equipment)
                    ? equipment.Select(CloneDotaEquipment).ToList()
                    : new List<ApiDotaEquipment>();
            }

            _state.DotaMatches[snapshot.LobbyId] = CloneDotaMatch(snapshot);

            var cutoff = DateTime.UtcNow.AddHours(-12);
            foreach (var old in _state.DotaMatches.Where(pair => pair.Value.UpdatedAt < cutoff).Select(pair => pair.Key).ToList())
            {
                _state.DotaMatches.Remove(old);
            }

            SaveState();
        }
    }

    private string GetDotaActiveMatchJson(ulong steamId)
    {
        lock (_sync)
        {
            var match = _state.DotaMatches.Values
                .Where(candidate => IsReconnectableDotaMatch(candidate) &&
                                    candidate.Players.Any(player => player.SteamId == steamId))
                .OrderByDescending(candidate => candidate.UpdatedAt)
                .FirstOrDefault();
            if (match == null)
            {
                return string.Empty;
            }

            return SerializeDotaMatchForScript(match);
        }
    }

    private string GetDotaMatchByLobbyJson(ulong lobbyId)
    {
        if (lobbyId == 0)
        {
            return string.Empty;
        }

        lock (_sync)
        {
            return _state.DotaMatches.TryGetValue(lobbyId, out var match) && IsReconnectableDotaMatch(match)
                ? SerializeDotaMatchForScript(match)
                : string.Empty;
        }
    }

    /// <summary>
    /// npc_heroes.txt used to define every hero. Current Dota builds keep it as an index of
    /// <c>#base "heroes/npc_dota_hero_x.txt"</c> includes, one file per hero, each wrapped in its own
    /// "DOTAHeroes" section. Merge them back into a single section so the parsers see every hero.
    /// A file without includes (older builds) is returned unchanged.
    /// </summary>
    private static string ReadHeroesText(string pakPath)
    {
        return MergeHeroIncludes(
            VpkTextReader.ReadText(pakPath, "scripts/npc/npc_heroes.txt"),
            path =>
            {
                try
                {
                    return VpkTextReader.ReadText(pakPath, "scripts/npc/" + path);
                }
                catch (Exception)
                {
                    return null;
                }
            });
    }

    private static string MergeHeroIncludes(string index, Func<string, string?> readFile)
    {
        var includes = System.Text.RegularExpressions.Regex.Matches(index, "^\\s*#base\\s+\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Multiline);
        if (includes.Count == 0)
        {
            return index;
        }

        var merged = new System.Text.StringBuilder("\"DOTAHeroes\"\n{\n");
        foreach (System.Text.RegularExpressions.Match include in includes)
        {
            var heroText = readFile(include.Groups[1].Value);
            if (heroText == null)
            {
                continue;
            }

            var section = heroText.IndexOf("DOTAHeroes", StringComparison.OrdinalIgnoreCase);
            var open = section < 0 ? -1 : heroText.IndexOf('{', section);
            var close = heroText.LastIndexOf('}');
            if (open >= 0 && close > open)
            {
                merged.Append(heroText, open + 1, close - open - 1).Append('\n');
            }
        }

        return merged.Append("}\n").ToString();
    }

    private (DateTime At, string Path, Workshop.WorkshopDotaBuild? Build) _workshopBuildCache;

    /// <summary>Build date and client version of the Dota copy this server uses (information for the Workshop page); null when unknown. Cached for 60 s.</summary>
    public Workshop.WorkshopDotaBuild? GetWorkshopDotaBuild()
    {
        string dotaPath;
        uint stored;
        lock (_sync)
        {
            dotaPath = GetConfiguredDotaPathLocked();
            stored = _state.DotaCosmetics.ClientVersion;
            if (_workshopBuildCache.Path == dotaPath && DateTime.UtcNow - _workshopBuildCache.At < TimeSpan.FromSeconds(60))
            {
                return _workshopBuildCache.Build;
            }
        }

        Workshop.WorkshopDotaBuild? build = null;
        if (DotaSteamInfReader.TryReadVersionDate(dotaPath, out var date))
        {
            build = new Workshop.WorkshopDotaBuild(date, DotaSteamInfReader.TryReadClientVersion(dotaPath, out var live, out _, out _) ? live : stored);
        }

        lock (_sync)
        {
            _workshopBuildCache = (DateTime.UtcNow, dotaPath, build);
        }

        return build;
    }

    public ApiDotaClientVersionResult AutoDetectDotaClientVersion(string token)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return new ApiDotaClientVersionResult { Message = "Not authorized." };
            }
        }

        return RefreshDotaClientVersionFromSteamInf();
    }

    /// <summary>Same work as Auto Detect, with no web session: used by the server itself after the game was updated.</summary>
    public ApiDotaClientVersionResult RefreshDotaClientVersionFromSteamInf()
    {
        string dotaPath;
        lock (_sync)
        {
            dotaPath = GetConfiguredDotaPathLocked();
        }

        if (!DotaSteamInfReader.TryReadClientVersion(dotaPath, out var clientVersion, out var steamInfPath, out var error))
        {
            return new ApiDotaClientVersionResult { SteamInfPath = steamInfPath, Message = error };
        }

        lock (_sync)
        {
            _state.DotaCosmetics.ClientVersion = clientVersion;
            SaveState();
        }

        return new ApiDotaClientVersionResult
        {
            Success = true,
            ClientVersion = clientVersion,
            SteamInfPath = steamInfPath,
            Message = "ClientVersion detected and saved."
        };
    }

    public ApiDotaClientVersionResult SetDotaClientVersion(string token, uint clientVersion)
    {
        if (clientVersion == 0)
        {
            return new ApiDotaClientVersionResult { Message = "ClientVersion must be greater than zero." };
        }

        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return new ApiDotaClientVersionResult { Message = "Not authorized." };
            }

            _state.DotaCosmetics.ClientVersion = clientVersion;
            SaveState();
            return new ApiDotaClientVersionResult
            {
                Success = true,
                ClientVersion = clientVersion,
                Message = "ClientVersion saved."
            };
        }
    }

    public ApiDotaCosmeticSummary? GetDotaCosmeticSummary(string token)
    {
        lock (_sync)
        {
            return IsWebAdmin(token) ? BuildDotaCosmeticSummaryLocked() : null;
        }
    }

    /// <summary>
    /// Saves the Dota folder from a dota2.exe picked in the admin page. The root is derived here from the exe path
    /// (never taken from the client) and steam.inf of that install is re-read as the source of the ClientVersion.
    /// </summary>
    public ApiDotaPathResult SetDotaPath(string token, string? exePath)
    {
        lock (_sync)
        {
            if (!IsWebAdmin(token))
            {
                return new ApiDotaPathResult { Message = "Not authorized." };
            }
        }

        return SetDotaPathCore(exePath);
    }

    /// <summary>
    /// The same work as <see cref="SetDotaPath"/> with no web session: the first-run wizard calls it (no administrator exists yet)
    /// behind its own setup-session gate. It must never be reachable from any other caller.
    /// </summary>
    /// <summary>True when a Dota folder was explicitly stored (never triggers the automatic detection).</summary>
    public bool HasStoredDotaPath()
    {
        lock (_sync)
        {
            return !string.IsNullOrWhiteSpace(_state.DotaCosmetics.DotaPath);
        }
    }

    public ApiDotaPathResult SetDotaPathDuringSetup(string? exePath) =>
        exePath is { Length: > MaxSetupDotaPathLength }
            ? new ApiDotaPathResult { Message = "The path is too long." }
            : SetDotaPathCore(exePath);

    private const int MaxSetupDotaPathLength = 520;

    private ApiDotaPathResult SetDotaPathCore(string? exePath)
    {
        if (!AdminFileBrowser.ValidateDotaExe(exePath, out var root, out var error))
        {
            return new ApiDotaPathResult { Message = error };
        }

        var versionRead = DotaSteamInfReader.TryReadClientVersion(root, out var clientVersion, out var steamInfPath, out var versionError);
        uint effectiveVersion;
        lock (_sync)
        {
            _state.DotaCosmetics.DotaPath = root;
            if (versionRead)
            {
                _state.DotaCosmetics.ClientVersion = clientVersion;
            }

            effectiveVersion = _state.DotaCosmetics.ClientVersion;
            SaveState();
        }

        return new ApiDotaPathResult
        {
            Success = true,
            DotaExePath = Path.Combine(root, "game", "bin", "win64", "dota2.exe"),
            SteamInfPath = steamInfPath,
            ClientVersion = effectiveVersion,
            Message = versionRead
                ? $"Dota folder saved. ClientVersion {clientVersion} read from steam.inf. Press Update items to refresh the catalog."
                : $"Dota folder saved. ClientVersion not changed ({versionError}). Press Update items to refresh the catalog."
        };
    }

    private uint GetConfiguredDotaClientVersion()
    {
        lock (_sync)
        {
            return _state.DotaCosmetics.ClientVersion;
        }
    }

    /// <summary>
    /// The installed game's steam.inf is the source of truth for the ClientVersion the GC announces in
    /// CMsgClientWelcome: a stale stored value makes the client show "Game client is out of date" after
    /// Dota updates. Run at startup; a value pinned through SetDotaClientVersion only lasts for the session.
    /// </summary>
    private void SyncDotaClientVersionWithSteamInf()
    {
        string dotaPath;
        uint stored;
        lock (_sync)
        {
            dotaPath = GetConfiguredDotaPathLocked();
            if (string.IsNullOrWhiteSpace(dotaPath))
            {
                return;
            }

            stored = _state.DotaCosmetics.ClientVersion;
        }

        if (!DotaSteamInfReader.TryReadClientVersion(dotaPath, out var clientVersion, out var steamInfPath, out _)
            || clientVersion == stored)
        {
            return;
        }

        lock (_sync)
        {
            _state.DotaCosmetics.ClientVersion = clientVersion;
        }

        _logger.LogInformation("Dota ClientVersion {ClientVersion} read from {SteamInfPath} (was {Stored})", clientVersion, steamInfPath, stored);
    }

    private IReadOnlyList<ApiDotaMatch> GetDotaPublishedMatches()
    {
        lock (_sync)
        {
            var cutoff = DateTime.UtcNow.AddHours(-12);
            return _state.DotaMatches.Values
                .Where(match => match.UpdatedAt >= cutoff && IsReconnectableDotaMatch(match))
                .OrderByDescending(match => match.UpdatedAt)
                .Select(CloneDotaMatch)
                .ToList();
        }
    }

    private const int DotaLobbyStateRun = 2;

    private bool IsReconnectableDotaMatch(ApiDotaMatch match)
    {
        if (!IsPersistableDotaMatchSnapshot(match) ||
            string.IsNullOrWhiteSpace(match.Connect) ||
            match.Players.Count == 0)
        {
            return false;
        }

        if (!match.Dedicated)
        {
            return true;
        }

        var status = _dotaDedicatedServers.GetStatus(match.LobbyId);
        return status is not ("not_found" or "failed" or "stopped");
    }

    private static bool IsPersistableDotaMatchSnapshot(ApiDotaMatch match)
    {
        return match.State == DotaLobbyStateRun &&
               !string.IsNullOrWhiteSpace(match.Connect) &&
               match.Players.Count > 0;
    }

    private static string SerializeDotaMatchForScript(ApiDotaMatch match) => JsonSerializer.Serialize(new
    {
        LobbyId = match.LobbyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        MatchId = match.MatchId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ServerSteamId = match.ServerSteamId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        match.Connect,
        match.State,
        match.GameState,
        match.GameStartTime,
        match.Dedicated,
        UpdatedAtUnix = new DateTimeOffset(match.UpdatedAt).ToUnixTimeSeconds(),
        Players = match.Players.Select(player => new
        {
            SteamId = player.SteamId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            player.AccountId,
            player.PersonaName,
            player.Team,
            player.Slot,
            player.CoachTeam,
            player.HeroId
        }).ToList()
    });

    private bool RemoveDotaMatchSnapshot(ulong lobbyId)
    {
        if (lobbyId == 0)
        {
            return false;
        }

        lock (_sync)
        {
            var removed = _state.DotaMatches.Remove(lobbyId);
            if (removed)
            {
                SaveState();
            }

            return removed;
        }
    }

    private List<ApiDotaEquipment>? EquipDotaItemLocked(
        ulong steamId,
        uint heroId,
        string heroName,
        uint slotId,
        string slot,
        uint defIndex,
        uint style,
        bool slotIdIsExplicit = false)
    {
        if (!_state.Users.ContainsKey(steamId))
        {
            return null;
        }

        ApiDotaItem? item = null;
        if (defIndex != 0 && !_state.DotaItems.TryGetValue(defIndex, out item))
        {
            return null;
        }

        if (item != null)
        {
            // Only the admin flow depends on the catalog slot name; the GC flow
            // carries an explicit (class, slot) pair resolved by the game client,
            // and roughly half the catalog has no inferable slot name.
            if (!slotIdIsExplicit && string.IsNullOrWhiteSpace(item.Slot))
            {
                return new List<ApiDotaEquipment>();
            }

            if (heroId == 0 && item.HeroIds.Count == 1)
            {
                heroId = item.HeroIds[0];
            }

            if (string.IsNullOrWhiteSpace(heroName))
            {
                heroName = item.HeroNames.FirstOrDefault(hero => !_state.DotaHeroIds.TryGetValue(hero, out var found) || found == heroId)
                    ?? item.HeroNames.FirstOrDefault()
                    ?? string.Empty;
            }

            if (!slotIdIsExplicit && slotId == 0)
            {
                slotId = ResolveDotaSlotId(heroId, heroName, item.Slot);
            }

            if (string.IsNullOrWhiteSpace(slot))
            {
                slot = item.Slot;
            }
        }

        if (heroId == 0 && !string.IsNullOrWhiteSpace(heroName) && _state.DotaHeroIds.TryGetValue(heroName, out var mappedHeroId))
        {
            heroId = mappedHeroId;
        }

        if (!_state.DotaEquipment.TryGetValue(steamId, out var equipment))
        {
            equipment = new List<ApiDotaEquipment>();
            _state.DotaEquipment[steamId] = equipment;
        }

        var itemInstanceId = defIndex == 0 ? 0 : BuildDotaItemInstanceId(steamId, defIndex);
        bool isUnequip = slotId == DotaUnequipSlot;
        var removed = equipment
            .Where(existing =>
                MatchesDotaUnequip(existing, heroId, defIndex, itemInstanceId, isUnequip) ||
                (!isUnequip && SameDotaEquipmentSlot(existing, heroId, slotId, slot)) ||
                (!isUnequip && defIndex != 0 && existing.HeroId == heroId && (existing.DefIndex == defIndex || existing.ItemId == itemInstanceId)))
            .Select(CloneDotaEquipment)
            .ToList();
        equipment.RemoveAll(existing =>
            MatchesDotaUnequip(existing, heroId, defIndex, itemInstanceId, isUnequip) ||
            (!isUnequip && SameDotaEquipmentSlot(existing, heroId, slotId, slot)) ||
            (!isUnequip && defIndex != 0 && existing.HeroId == heroId && (existing.DefIndex == defIndex || existing.ItemId == itemInstanceId)));

        if (defIndex == 0 || isUnequip)
        {
            return removed;
        }

        var now = DateTime.UtcNow;
        // 255 keeps the stored style of the item; an explicit existing style replaces it.
        var storedStyle = 0u;
        if (_state.DotaItems.TryGetValue(defIndex, out var styledItem))
        {
            if (!_state.DotaItemStyles.TryGetValue(steamId, out var itemStyles))
            {
                itemStyles = new List<ApiDotaItemStyle>();
                _state.DotaItemStyles[steamId] = itemStyles;
            }

            storedStyle = (DotaItemStyleRules.Select(styledItem, itemStyles, steamId, style)
                ?? DotaItemStyleRules.Select(styledItem, itemStyles, steamId, DotaItemStyleRules.KeepStyle))!.Style;
        }

        var equipped = new ApiDotaEquipment
        {
            SteamId = steamId,
            HeroId = heroId,
            HeroName = string.IsNullOrWhiteSpace(heroName) ? $"hero_{heroId}" : heroName,
            Slot = string.IsNullOrWhiteSpace(slot) ? $"slot_{slotId}" : slot,
            SlotId = slotId,
            DefIndex = defIndex,
            ItemId = itemInstanceId,
            Style = storedStyle,
            UpdatedAt = now
        };

        equipment.Add(equipped);
        removed.Add(CloneDotaEquipment(equipped));
        return removed;
    }

    private void NormalizeDotaItemSlotsLocked()
    {
        foreach (var item in _state.DotaItems.Values)
        {
            item.Slot = DotaItemsGameParser.InferItemSlot(item.Slot, item.Prefab);
        }

        foreach (var pair in _state.DotaEquipment.ToList())
        {
            var normalized = new List<ApiDotaEquipment>();
            foreach (var equipped in pair.Value.Where(item => item != null))
            {
                ApiDotaItem? catalogItem = null;
                if (equipped.DefIndex != 0 && _state.DotaItems.TryGetValue(equipped.DefIndex, out var foundCatalogItem))
                {
                    catalogItem = foundCatalogItem;
                    catalogItem.Slot = DotaItemsGameParser.InferItemSlot(catalogItem.Slot, catalogItem.Prefab);
                    if (!string.IsNullOrWhiteSpace(catalogItem.Slot) &&
                        (string.IsNullOrWhiteSpace(equipped.Slot) || equipped.Slot.StartsWith("slot_", StringComparison.OrdinalIgnoreCase)))
                    {
                        equipped.Slot = catalogItem.Slot;
                    }
                }

                if (string.IsNullOrWhiteSpace(equipped.Slot))
                {
                    // GC-equipped entries always carry an explicit SlotId; keep them
                    // even when no slot name could be inferred from the catalog.
                    equipped.Slot = $"slot_{equipped.SlotId}";
                }

                if (!equipped.Slot.StartsWith("slot_", StringComparison.OrdinalIgnoreCase) &&
                    ShouldResolveDotaSlotId(equipped, catalogItem))
                {
                    equipped.SlotId = ResolveDotaSlotId(equipped.HeroId, equipped.HeroName, equipped.Slot);
                }

                normalized.Add(equipped);
            }

            _state.DotaEquipment[pair.Key] = NormalizeDotaEquipmentList(normalized);
        }
    }

    private uint ResolveDefIndexFromItemIdLocked(ulong steamId, ulong itemId)
    {
        if (itemId == 0)
        {
            return 0;
        }

        foreach (var item in _state.DotaItems.Values)
        {
            if (BuildDotaItemInstanceId(steamId, item.DefIndex) == itemId)
            {
                return item.DefIndex;
            }
        }

        return 0;
    }

    private static List<ApiDotaEquipment> NormalizeDotaEquipmentList(List<ApiDotaEquipment> equipment)
    {
        return equipment
            .Where(item => item != null)
            .GroupBy(BuildDotaEquipmentSlotKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.UpdatedAt).First())
            .OrderBy(item => item.HeroId)
            .ThenBy(item => NormalizeDotaSlot(item.Slot))
            .ThenBy(item => item.SlotId)
            .ToList();
    }

    private static string BuildDotaEquipmentSlotKey(ApiDotaEquipment item)
    {
        var slot = NormalizeDotaSlot(item.Slot);
        if (string.IsNullOrWhiteSpace(slot))
        {
            slot = $"slot_id:{item.SlotId}";
        }

        return $"{item.SteamId}:{item.HeroId}:{slot}";
    }

    private static bool SameDotaEquipmentSlot(ApiDotaEquipment existing, uint heroId, uint slotId, string slot)
    {
        if (existing.HeroId != heroId)
        {
            return false;
        }

        var existingSlot = NormalizeDotaSlot(existing.Slot);
        var requestedSlot = NormalizeDotaSlot(slot);
        if (!string.IsNullOrWhiteSpace(existingSlot) && !string.IsNullOrWhiteSpace(requestedSlot))
        {
            return string.Equals(existingSlot, requestedSlot, StringComparison.OrdinalIgnoreCase);
        }

        return existing.SlotId == slotId;
    }

    private static bool MatchesDotaUnequip(
        ApiDotaEquipment existing,
        uint heroId,
        uint defIndex,
        ulong itemInstanceId,
        bool isUnequip)
    {
        if (!isUnequip)
        {
            return false;
        }

        if (heroId != 0 && existing.HeroId != heroId)
        {
            return false;
        }

        return (defIndex != 0 && existing.DefIndex == defIndex) ||
               (itemInstanceId != 0 && existing.ItemId == itemInstanceId);
    }

    private static string NormalizeDotaSlot(string slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
        {
            return string.Empty;
        }

        var normalized = slot.Trim().ToLowerInvariant();

        // "slot_N" is a synthetic name for entries equipped through the GC without a
        // catalog slot name; treat it as unnamed so comparisons fall back to SlotId.
        return normalized.StartsWith("slot_", StringComparison.Ordinal) ? string.Empty : normalized;
    }

    private uint ResolveDotaSlotId(uint heroId, string heroName, string slot)
    {
        var normalizedSlot = NormalizeDotaSlot(slot);
        if (string.IsNullOrWhiteSpace(normalizedSlot))
        {
            return 0;
        }

        foreach (var candidateHeroName in ResolveDotaSlotHeroNames(heroId, heroName))
        {
            if (_state.DotaHeroSlots.TryGetValue(candidateHeroName, out var slots) &&
                slots.TryGetValue(normalizedSlot, out var slotId))
            {
                return slotId;
            }
        }

        return GuessDotaSlotId(normalizedSlot);
    }

    private static bool ShouldResolveDotaSlotId(ApiDotaEquipment equipped, ApiDotaItem? catalogItem)
    {
        if (equipped.SlotId == 0)
        {
            return true;
        }

        if (equipped.HeroId == DotaGlobalLoadoutClass ||
            catalogItem is { HeroIds.Count: 0 })
        {
            // Dota sends account/global cosmetics as CSOEconItem.equipped_state
            // pairs too. The old GC stored that pair exactly: new_class/new_slot
            // was written into Mongo and replayed into the owner/server SO cache
            // after restart. For terrains, couriers, announcers, effects, etc.
            // new_class is the global loadout class (1000) and new_slot is chosen
            // by the client. The catalog slot name is useful for display, but it
            // is not a hero ItemSlots entry and must never replace new_slot.
            return false;
        }

        return true;
    }

    private IEnumerable<string> ResolveDotaSlotHeroNames(uint heroId, string heroName)
    {
        if (!string.IsNullOrWhiteSpace(heroName))
        {
            yield return heroName.Trim();
        }

        if (heroId == 0)
        {
            yield break;
        }

        foreach (var pair in _state.DotaHeroIds)
        {
            if (pair.Value == heroId)
            {
                yield return pair.Key;
            }
        }
    }

    private ulong BuildDotaInventoryVersionLocked()
    {
        var importVersion = _state.DotaCosmetics.LastImportAt == DateTime.MinValue
            ? 0UL
            : (ulong)new DateTimeOffset(_state.DotaCosmetics.LastImportAt).ToUnixTimeMilliseconds();
        return Math.Max(WelcomeVersionSeed(), Math.Max(importVersion, _state.DotaCosmetics.EquipmentVersion));
    }

    private void TouchDotaEquipmentVersionLocked()
    {
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _state.DotaCosmetics.EquipmentVersion = Math.Max(now, _state.DotaCosmetics.EquipmentVersion + 1);
    }

    private void EnsureDotaHeroSlotsLoadedLocked()
    {
        if (_state.DotaHeroSlots.Count > 0)
        {
            return;
        }

        try
        {
            var dotaPath = GetConfiguredDotaPathLocked();
            if (string.IsNullOrWhiteSpace(dotaPath))
            {
                return;
            }

            var pakPath = ResolvePakPath(ResolveDotaContentPath(dotaPath));
            var heroesText = ReadHeroesText(pakPath);
            _state.DotaHeroSlots = DotaItemsGameParser.ParseHeroSlots(heroesText);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FileNotFoundException)
        {
            _state.DotaHeroSlots = new Dictionary<string, Dictionary<string, uint>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The one place that says where Dota 2 is installed. It is the folder saved in the admin page; the catalog import,
    /// the hero slots and the dedicated server launcher all read it from here. When nothing was saved yet it is detected
    /// once from Steam's registry entries and library folders and then stored, so later runs just use the saved value
    /// (and changing it in the admin page changes it for everything).
    /// </summary>
    public string GetConfiguredDotaPath()
    {
        lock (_sync)
        {
            return GetConfiguredDotaPathLocked();
        }
    }

    private bool _dotaPathDetectionTried;

    private string GetConfiguredDotaPathLocked()
    {
        if (string.IsNullOrWhiteSpace(_state.DotaCosmetics.DotaPath) && !_dotaPathDetectionTried)
        {
            _dotaPathDetectionTried = true;
            var detected = DotaInstallDetector.Detect();
            if (!string.IsNullOrWhiteSpace(detected))
            {
                _state.DotaCosmetics.DotaPath = detected;
                _logger.LogInformation("Detected the Dota 2 folder from Steam: {Path}", detected);
                RequestStateFlush();
            }
            else
            {
                _logger.LogWarning("Dota 2 was not found in the Steam libraries; set the Dota folder in the admin page.");
            }
        }

        return _state.DotaCosmetics.DotaPath ?? string.Empty;
    }

    private static string ResolveDotaContentPath(string requestedPath)
    {
        return Path.GetFullPath(requestedPath.Trim().Trim('"'));
    }

    private static string ResolvePakPath(string dotaPath)
    {
        var candidates = new[]
        {
            Path.Combine(dotaPath, "game", "dota", "pak01_dir.vpk"),
            Path.Combine(dotaPath, "dota", "pak01_dir.vpk"),
            Path.Combine(dotaPath, "pak01_dir.vpk")
        };

        var found = candidates.FirstOrDefault(File.Exists);
        if (found == null)
        {
            throw new FileNotFoundException("pak01_dir.vpk not found. Select the Dota 2 root or game\\dota.", candidates[0]);
        }

        return found;
    }

    private static uint GuessDotaSlotId(string slot)
    {
        if (string.IsNullOrWhiteSpace(slot))
        {
            return 0;
        }

        return slot.Trim().ToLowerInvariant() switch
        {
            "weapon" => 0,
            "offhand_weapon" => 1,
            "head" => 2,
            "shoulder" => 3,
            "arms" => 4,
            "back" => 5,
            "belt" => 6,
            "misc" => 7,
            "taunt" => 8,
            "ambient_effects" => 9,
            "summon" => 10,
            "ability" => 11,
            _ => 0
        };
    }

    private static ulong WelcomeVersionSeed() => 20;

    public static bool RunDotaCosmeticParserSelfCheck(Action<string>? write = null)
    {
        // Steam-based detection of the Dota folder: informational (a CI machine has no Dota), but a detected folder must
        // really contain the game executable.
        var detectedDota = DotaInstallDetector.Detect();
        write?.Invoke($"dota folder detection -> {(detectedDota ?? "not found")}");
        if (detectedDota != null && !File.Exists(Path.Combine(detectedDota, "game", "bin", "win64", "dota2.exe")))
        {
            write?.Invoke("dota folder detection returned a folder without dota2.exe");
            return false;
        }

        // Structured import facts: success, failure keeping the previous facts, a later success clearing the error, and a state saved before the fields.
        {
            var cosmetics = new ApiDotaCosmeticSettings { LastImportStatus = "OK: old sentence", ClientVersion = 6000 };
            if (cosmetics.HasImportDetails || cosmetics.LastImportSource.Length != 0 || cosmetics.LastImportSkipped != 0 || cosmetics.LastImportError.Length != 0)
            {
                write?.Invoke("FAIL: a state without the import fields must default to no details");
                return false;
            }

            RecordImportSuccess(cosmetics, "D:\\dota", "D:\\dota\\game\\dota\\pak01_dir.vpk", 1200, 124, 5, true, 7000, "steam.inf", null);
            var okFacts = cosmetics.HasImportDetails && cosmetics.LastImportSource == "D:\\dota\\game\\dota\\pak01_dir.vpk" && cosmetics.LastImportSkipped == 5
                && cosmetics.LastImportError.Length == 0 && cosmetics.ClientVersion == 6000 && cosmetics.LastImportAt != DateTime.MinValue
                && cosmetics.LastImportStatus.StartsWith("OK: 1200 items, 124 heroes from ", StringComparison.Ordinal) && cosmetics.LastImportStatus.Contains("5 hero items without slot excluded");
            RecordImportFailure(cosmetics, "D:\\dota", "pak01_dir.vpk not found");
            var failKept = cosmetics.LastImportError == "pak01_dir.vpk not found" && cosmetics.LastImportStatus == "ERROR: pak01_dir.vpk not found"
                && cosmetics.HasImportDetails && cosmetics.LastImportSource.EndsWith("pak01_dir.vpk") && cosmetics.LastImportSkipped == 5;
            RecordImportSuccess(cosmetics, "D:\\dota", "D:\\dota\\pak01_dir.vpk", 1, 1, 0, false, 0, null, "no steam.inf");
            var cleared = cosmetics.LastImportError.Length == 0 && cosmetics.LastImportSkipped == 0 && cosmetics.LastImportStatus.Contains("ClientVersion not configured");
            if (!okFacts || !failKept || !cleared)
            {
                write?.Invoke($"FAIL: structured import facts (success {okFacts}, failure keeps previous {failKept}, next success clears {cleared})");
                return false;
            }

            write?.Invoke("structured import facts: success, failure keeps previous facts, old state defaults");
        }

        var heroIds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            ["npc_dota_hero_phantom_assassin"] = 44
        };

        // Current Dota keeps npc_heroes.txt as an index of per-hero #base files.
        var heroIndex = "#base \"heroes/a.txt\"\n#base \"heroes/b.txt\"\n";
        var mergedHeroes = MergeHeroIncludes(heroIndex, path => path.EndsWith("a.txt")
            ? "\"DOTAHeroes\"\n{\n\"npc_dota_hero_a\"\n{\n\"HeroID\" \"7\"\n}\n}"
            : "\"DOTAHeroes\"\n{\n\"npc_dota_hero_b\"\n{\n\"HeroID\" \"9\"\n}\n}");
        var mergedIds = DotaItemsGameParser.ParseHeroIds(mergedHeroes);
        if (mergedIds.Count != 2 || mergedIds["npc_dota_hero_b"] != 9)
        {
            write?.Invoke("FAIL: #base hero files were not merged");
            return false;
        }

        const string itemsText = """
            "prefabs"
            {
                "wearable" { "item_slot" "weapon" }
                "bundle" { "item_slot" "weapon" }
                "cycle_a" { "prefab" "cycle_b" }
                "cycle_b" { "prefab" "cycle_a" }
                "nested_head" { "prefab" "base_head" }
                "base_head" { "item_slot" "head" }
                "lvl1" { "prefab" "lvl2" "item_rarity" "rare" }
                "lvl2" { "prefab" "lvl3" }
                "lvl3" { "item_slot" "belt" "item_rarity" "common" "used_by_heroes" { "npc_dota_hero_phantom_assassin" "1" } }
                "slot_a" { "item_slot" "back" }
                "slot_b" { "item_slot" "arms" }
                "noslot" { "item_class" "dota_item_wearable" }
                "hidden_none" { "item_slot" "none" }
                "styled" { "prefab" "wearable" "visuals" { "styles" { "0" { "name" "Base" } "1" { "name" "Gem" "unlock" { "gem" { "def_index" "3006" } } } } } }
            }
            "items"
            {
                "10011"
                {
                    "name" "Self Check Inherited Arcana"
                    "prefab" "wearable"
                    "item_rarity" "arcana"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10012"
                {
                    "name" "Back Hook"
                    "prefab" "wearable"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10013"
                {
                    "name" "Self Check Cyclic Prefab"
                    "prefab" "cycle_a"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10014"
                {
                    "name" "Self Check Nested Head"
                    "prefab" "wearable nested_head"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10015"
                {
                    "name" "Self Check Inherited Bundle"
                    "prefab" "bundle"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10020"
                {
                    "name" "Self Check Three Levels"
                    "prefab" "lvl1"
                }
                "10021"
                {
                    "name" "Self Check Two Prefabs"
                    "prefab" "slot_a slot_b"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10022"
                {
                    "name" "Self Check Own Rarity Overrides"
                    "prefab" "lvl1"
                    "item_rarity" "mythical"
                }
                "10023"
                {
                    "name" "Self Check No Slot Anywhere"
                    "prefab" "noslot"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10024"
                {
                    "name" "Self Check Slot None"
                    "prefab" "hidden_none"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10016"
                {
                    "name" "Self Check Own Slot Wins"
                    "prefab" "wearable"
                    "item_slot" "shoulder"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10001"
                {
                    "name" "Self Check Hero Weapon"
                    "prefab" "wearable"
                    "item_slot" "weapon"
                    "item_quality" "immortal"
                    "used_by_heroes"
                    {
                        "npc_dota_hero_phantom_assassin" "1"
                    }
                }
                "10002"
                {
                    "name" "Self Check Courier"
                    "prefab" "courier"
                    "item_quality" "mythical"
                }
                "10003"
                {
                    "name" "Self Check Terrain"
                    "prefab" "terrain"
                    "item_quality" "unique"
                }
                "10004"
                {
                    "name" "Self Check Teleport Effect"
                    "prefab" "teleport_effect"
                    "item_quality" "rare"
                }
                "10010"
                {
                    "name" "Self Check Loading Screen"
                    "prefab" "loading_screen"
                    "item_slot" "head"
                }
                "10005"
                {
                    "name" "Self Check Tool"
                    "prefab" "tool"
                }
                "10006"
                {
                    "name" "Self Check Bundle"
                    "prefab" "bundle"
                }
                "10007"
                {
                    "name" "Self Check Gem"
                    "prefab" "socket_gem"
                }
                "10008"
                {
                    "name" "Self Check League"
                    "prefab" "league"
                }
                "10030"
                {
                    "name" "Self Check Styled Arcana"
                    "prefab" "styled"
                    "used_by_heroes" { "npc_dota_hero_phantom_assassin" "1" }
                    "visuals"
                    {
                        "styles"
                        {
                            "2" { "name" "Own Gem Style" "unlock" { "gem" { "def_index" "3006" } } }
                        }
                    }
                }
                "10031"
                {
                    "name" "Self Check Styled Free"
                    "prefab" "wearable"
                    "used_by_heroes" { "npc_dota_hero_phantom_assassin" "1" }
                    "visuals" { "styles" { "0" { "name" "A" } "1" { "name" "B" } } }
                }
                "10009"
                {
                    "name" "Self Check Default Courier"
                    "prefab" "courier"
                }
            }
            """;

        var diagnostics = new DotaItemsGameParser.ParseDiagnostics();
        var parsed = DotaItemsGameParser.ParseItems(itemsText, heroIds, diagnostics).ToDictionary(item => item.DefIndex);
        var ok = Expect(parsed.ContainsKey(10001) && parsed[10001].HeroIds.SequenceEqual(new uint[] { 44 }) && parsed[10001].Slot == "weapon", "hero wearable imported with slot and hero id", write)
                 & Expect(parsed.ContainsKey(10002) && parsed[10002].HeroIds.Count == 0 && parsed[10002].Slot == "courier", "global courier imported without hero binding", write)
                 & Expect(parsed.ContainsKey(10003) && parsed[10003].Slot == "terrain", "global terrain imported from prefab", write)
                 & Expect(parsed.ContainsKey(10004) && parsed[10004].Slot == "teleport_effect", "global effect imported from prefab", write)
                 & Expect(parsed.ContainsKey(10010) && parsed[10010].Slot == "loading_screen", "global prefab overrides misleading hero slot", write)
                 & Expect(!ShouldResolveDotaSlotId(new ApiDotaEquipment { HeroId = DotaGlobalLoadoutClass, SlotId = 14, Slot = "terrain", DefIndex = 10003 }, parsed[10003]), "global equipped_state slot preserved on reload", write)
                 & Expect(parsed.ContainsKey(10011) && parsed[10011].Slot == "weapon" && parsed[10011].HeroIds.SequenceEqual(new uint[] { 44 }), "slot inherited from the wearable prefab", write)
                 & Expect(parsed.ContainsKey(10012) && parsed[10012].Slot == "weapon", "prefab slot wins over the name heuristic", write)
                 & Expect(!parsed.ContainsKey(10013), "cyclic prefab terminates without a slot", write)
                 & Expect(parsed.ContainsKey(10014) && parsed[10014].Slot == "head", "nested multi-prefab chain resolved", write)
                 & Expect(!parsed.ContainsKey(10015), "bundle prefab stays excluded", write)
                 & Expect(parsed.ContainsKey(10016) && parsed[10016].Slot == "shoulder", "explicit item_slot unchanged", write)
                 & Expect(parsed.ContainsKey(10020) && parsed[10020].Slot == "belt" && parsed[10020].Rarity == "rare" && parsed[10020].HeroIds.SequenceEqual(new uint[] { 44 }), "three-level inheritance: slot, heroes from the root, nearest rarity wins", write)
                 & Expect(parsed.ContainsKey(10021) && parsed[10021].Slot == "arms", "several prefabs: the later one overrides", write)
                 & Expect(parsed.ContainsKey(10022) && parsed[10022].Rarity == "mythical", "own field overrides the inherited one", write)
                 & Expect(!parsed.ContainsKey(10023) && !parsed.ContainsKey(10024) && diagnostics.SlotlessHeroItems.Count(entry => entry.StartsWith("10023 ") || entry.StartsWith("10024 ")) == 2, "hero item without a slot in the whole chain is excluded and counted, never guessed", write)
                 & Expect(parsed.ContainsKey(10012) && parsed[10012].Slot == "weapon", "no name heuristic: 'Back Hook' takes the prefab slot", write)
                 & Expect(parsed.ContainsKey(10030) && parsed[10030].StyleCount == 3 && parsed[10030].UnlockableStylesMask == 6, "styles merged from the prefab and the item: count 3, gem-gated mask 6", write)
                 & Expect(parsed.ContainsKey(10031) && parsed[10031].StyleCount == 2 && parsed[10031].UnlockableStylesMask == 0, "styles without unlock blocks are free", write)
                 & Expect(parsed.ContainsKey(10001) && parsed[10001].StyleCount == 0 && parsed[10001].UnlockableStylesMask == 0, "item without visuals/styles has no styles", write)
                 & Expect(!parsed.ContainsKey(10005), "tools excluded", write)
                 & Expect(!parsed.ContainsKey(10006), "bundles excluded", write)
                 & Expect(!parsed.ContainsKey(10007), "socket gems excluded", write)
                 & Expect(!parsed.ContainsKey(10008), "league entries excluded", write)
                 & Expect(!parsed.ContainsKey(10009), "default global cosmetics excluded", write);

        ok &= RunRealItemsGameInvariants(detectedDota, write);

        write?.Invoke(ok ? "Dota cosmetic parser self-check passed." : "Dota cosmetic parser self-check failed.");
        return ok;
    }

    // Invariants over the real items_game.txt of the installed Dota (skipped when there is none).
    private static bool RunRealItemsGameInvariants(string? dotaFolder, Action<string>? write)
    {
        if (dotaFolder == null)
        {
            write?.Invoke("real items_game invariants skipped: no Dota folder");
            return true;
        }

        try
        {
            var pak = ResolvePakPath(ResolveDotaContentPath(dotaFolder));
            var heroesText = ReadHeroesText(pak);
            var heroIds = DotaItemsGameParser.ParseHeroIds(heroesText);
            var diagnostics = new DotaItemsGameParser.ParseDiagnostics();
            var items = DotaItemsGameParser.ParseItems(VpkTextReader.ReadText(pak, "scripts/items/items_game.txt"), heroIds, diagnostics);

            // Hero wearables without a slot anywhere in their chain: an explicit, justified list only.
            // 34012 (Battleforged Brute_v2) inherits item_slot "none" from the misc prefab.
            var allowedSlotless = new HashSet<string> { "34012" };
            var unexpected = diagnostics.SlotlessHeroItems.Where(entry => !allowedSlotless.Contains(entry.Split(' ')[0])).ToList();
            var perHero = heroIds.Values
                .Select(id => items.Count(item => item.HeroIds.Contains(id)))
                .OrderBy(count => count)
                .ToList();
            var median = perHero.Count == 0 ? 0 : perHero[perHero.Count / 2];
            var heroesWithItems = perHero.Count(count => count > 0);
            write?.Invoke($"real items_game: {items.Count} items, {heroIds.Count} heroes, slotless hero items {diagnostics.SlotlessHeroItems.Count}, per-hero median {median}, max {perHero.LastOrDefault()}");

            return Expect(unexpected.Count == 0, $"real items_game: no unexplained hero item without slot ({string.Join("; ", unexpected.Take(5))})", write)
                   & Expect(diagnostics.UnresolvedPrefabs.Count == 0, $"real items_game: every prefab reference resolves ({string.Join(",", diagnostics.UnresolvedPrefabs.Take(5))})", write)
                   & Expect(items.All(item => !string.IsNullOrWhiteSpace(item.Slot)), "real items_game: every imported item has a slot", write)
                   & Expect(heroIds.Count == 0 || heroesWithItems * 100 >= heroIds.Count * 90, "real items_game: at least 90% of heroes have cosmetics", write)
                   & Expect(median >= 40, "real items_game: per-hero median of cosmetics is reasonable", write);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            write?.Invoke($"real items_game invariants skipped: {ex.Message}");
            return true;
        }
    }

    private static bool Expect(bool condition, string message, Action<string>? write)
    {
        write?.Invoke($"{(condition ? "OK" : "FAIL")}: {message}");
        return condition;
    }

    private static class VpkTextReader
    {
        private const uint Signature = 0x55AA1234;

        public static string ReadText(string dirPath, string vpkPath)
        {
            var wanted = vpkPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            using var stream = File.OpenRead(dirPath);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            var signature = reader.ReadUInt32();
            if (signature != Signature)
            {
                throw new InvalidDataException($"Invalid VPK: signature {signature:X8}.");
            }

            var version = reader.ReadUInt32();
            var treeLength = reader.ReadUInt32();
            if (version == 2)
            {
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt32();
            }

            var treeStart = stream.Position;
            while (stream.Position < treeStart + treeLength)
            {
                var extension = ReadNullString(reader);
                if (extension.Length == 0)
                {
                    break;
                }

                while (true)
                {
                    var directory = ReadNullString(reader);
                    if (directory.Length == 0)
                    {
                        break;
                    }

                    while (true)
                    {
                        var fileName = ReadNullString(reader);
                        if (fileName.Length == 0)
                        {
                            break;
                        }

                        _ = reader.ReadUInt32();
                        var preloadBytes = reader.ReadUInt16();
                        var archiveIndex = reader.ReadUInt16();
                        var entryOffset = reader.ReadUInt32();
                        var entryLength = reader.ReadUInt32();
                        _ = reader.ReadUInt16();

                        var preload = preloadBytes > 0 ? reader.ReadBytes(preloadBytes) : Array.Empty<byte>();
                        var fullPath = BuildPath(directory, fileName, extension);
                        if (!string.Equals(fullPath, wanted, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var payload = new byte[preload.Length + entryLength];
                        Buffer.BlockCopy(preload, 0, payload, 0, preload.Length);

                        if (entryLength > 0)
                        {
                            var archivePath = archiveIndex == 0x7FFF
                                ? dirPath
                                : Path.Combine(Path.GetDirectoryName(dirPath)!,
                                    $"{Path.GetFileNameWithoutExtension(dirPath).Replace("_dir", string.Empty)}_{archiveIndex:D3}.vpk");

                            using var archive = File.OpenRead(archivePath);
                            archive.Position = entryOffset;
                            archive.ReadExactly(payload, preload.Length, (int)entryLength);
                        }

                        return Encoding.UTF8.GetString(payload);
                    }
                }
            }

            throw new FileNotFoundException($"{vpkPath} not found inside {dirPath}.", vpkPath);
        }

        private static string BuildPath(string directory, string fileName, string extension)
        {
            var name = extension == " " ? fileName : $"{fileName}.{extension}";
            return directory == " " ? name.ToLowerInvariant() : $"{directory}/{name}".ToLowerInvariant();
        }

        private static string ReadNullString(BinaryReader reader)
        {
            var bytes = new List<byte>(64);
            while (true)
            {
                var b = reader.ReadByte();
                if (b == 0)
                {
                    return Encoding.UTF8.GetString(bytes.ToArray());
                }

                bytes.Add(b);
            }
        }
    }

    private static class DotaItemsGameParser
    {

        private static readonly Dictionary<string, uint> QualityIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["normal"] = 0,
            ["genuine"] = 1,
            ["vintage"] = 3,
            ["unusual"] = 5,
            ["unique"] = 6,
            ["community"] = 7,
            ["developer"] = 8,
            ["selfmade"] = 9,
            ["customized"] = 10,
            ["strange"] = 11,
            ["completed"] = 12,
            ["haunted"] = 13,
            ["tournament"] = 14,
            ["favored"] = 15,
            ["ascendant"] = 16,
            ["autographed"] = 17,
            ["legacy"] = 18,
            ["exalted"] = 19,
            ["frozen"] = 20,
            ["corrupted"] = 21,
            ["lucky"] = 22,
            ["infused"] = 23
        };

        private static readonly Dictionary<string, uint> RarityIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["common"] = 1,
            ["uncommon"] = 2,
            ["rare"] = 3,
            ["mythical"] = 4,
            ["legendary"] = 5,
            ["immortal"] = 6,
            ["arcana"] = 7,
            ["ancient"] = 8,
            ["seasonal"] = 9
        };

        // ---------------------------------------------------------------------
        // KeyValues reading. items_game.txt is Valve KeyValues: quoted tokens,
        // // comments, nested blocks, case-insensitive keys, and when a key is
        // repeated inside one block the FIRST occurrence wins (KeyValues::FindKey).
        // Nothing below reads the file with text patterns.
        // ---------------------------------------------------------------------
        private sealed class KvNode
        {
            public KvNode(string key) { Key = key; }
            public string Key { get; }
            public string Value { get; set; } = string.Empty;
            public List<KvNode>? Children { get; set; }
            public bool IsObject => Children != null;

            public KvNode? Find(string key)
            {
                if (Children == null)
                {
                    return null;
                }

                foreach (var child in Children)
                {
                    if (string.Equals(child.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        return child;
                    }
                }

                return null;
            }

            public string Str(string key)
            {
                var node = Find(key);
                return node != null && !node.IsObject ? node.Value : string.Empty;
            }
        }

        // Parses one "{ ... }" block (text starting at the opening brace).
        private static KvNode ParseKvBlock(string key, string blockText)
        {
            var index = 0;
            SkipTrivia(blockText, ref index);
            if (index < blockText.Length && blockText[index] == '{')
            {
                index++;
            }

            return ParseKvBody(key, blockText, ref index);
        }

        private static KvNode ParseKvBody(string key, string text, ref int index)
        {
            var node = new KvNode(key) { Children = new List<KvNode>() };
            while (true)
            {
                SkipTrivia(text, ref index);
                if (index >= text.Length)
                {
                    return node;
                }

                if (text[index] == '}')
                {
                    index++;
                    return node;
                }

                var childKey = ReadToken(text, ref index);
                SkipTrivia(text, ref index);
                if (index >= text.Length)
                {
                    return node;
                }

                if (text[index] == '{')
                {
                    index++;
                    node.Children.Add(ParseKvBody(childKey, text, ref index));
                }
                else
                {
                    node.Children.Add(new KvNode(childKey) { Value = ReadToken(text, ref index) });
                }
            }
        }

        // ---------------------------------------------------------------------
        // Prefab inheritance, as the game applies it: an item's effective
        // definition is the merge of every prefab in its "prefab" field (space
        // separated, each prefab inheriting from its own "prefab" field), and the
        // item's own fields override whatever it inherits. Sub-blocks merge
        // key by key. Cycles and runaway depth are cut.
        // ---------------------------------------------------------------------
        private const int MaxPrefabDepth = 16;

        // When an item lists several prefabs, the later ones override the earlier ones.
        public static bool LaterPrefabOverrides = true;

        private sealed class EffectiveItem
        {
            public KvNode Fields { get; set; } = new KvNode(string.Empty) { Children = new List<KvNode>() };
            // Every prefab name visited while resolving (resolved or not), item first.
            public HashSet<string> Chain { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> UnresolvedPrefabs { get; } = new();
        }

        private static Dictionary<string, KvNode> ParsePrefabs(string text)
        {
            var prefabs = new Dictionary<string, KvNode>(StringComparer.OrdinalIgnoreCase);
            var section = FindTopLevelBlock(text, "prefabs");
            if (section == null)
            {
                return prefabs;
            }

            foreach (var child in EnumerateObjectChildren(section, 1))
            {
                prefabs.TryAdd(child.Key, ParseKvBlock(child.Key, child.Value));
            }

            return prefabs;
        }

        private static EffectiveItem ResolveItem(KvNode definition, Dictionary<string, KvNode> prefabs)
        {
            var result = new EffectiveItem();
            result.Fields = ResolveFields(definition, prefabs, result, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
            return result;
        }

        private static KvNode ResolveFields(KvNode definition, Dictionary<string, KvNode> prefabs, EffectiveItem diagnostics, HashSet<string> visiting, int depth)
        {
            var effective = new KvNode(definition.Key) { Children = new List<KvNode>() };
            var names = definition.Str("prefab").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (!LaterPrefabOverrides)
            {
                Array.Reverse(names);
            }

            foreach (var name in names)
            {
                diagnostics.Chain.Add(name);
                if (!prefabs.TryGetValue(name, out var prefab))
                {
                    diagnostics.UnresolvedPrefabs.Add(name);
                    continue;
                }

                if (depth >= MaxPrefabDepth || !visiting.Add(name))
                {
                    continue; // cycle or too deep: keep what was merged so far
                }

                MergeKv(effective, ResolveFields(prefab, prefabs, diagnostics, visiting, depth + 1));
                visiting.Remove(name);
            }

            MergeKv(effective, definition);
            return effective;
        }

        // Copies src over target: scalars replace, blocks merge recursively.
        // Only the first occurrence of a repeated key inside src counts.
        private static void MergeKv(KvNode target, KvNode src)
        {
            if (src.Children == null)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in src.Children)
            {
                if (!seen.Add(child.Key))
                {
                    continue;
                }

                var existing = target.Find(child.Key);
                if (child.IsObject)
                {
                    if (existing == null || !existing.IsObject)
                    {
                        if (existing != null)
                        {
                            target.Children!.Remove(existing);
                        }

                        existing = new KvNode(child.Key) { Children = new List<KvNode>() };
                        target.Children!.Add(existing);
                    }

                    MergeKv(existing, child);
                }
                else if (existing != null && !existing.IsObject)
                {
                    existing.Value = child.Value;
                }
                else
                {
                    if (existing != null)
                    {
                        target.Children!.Remove(existing);
                    }

                    target.Children!.Add(new KvNode(child.Key) { Value = child.Value });
                }
            }
        }

        // Returns the text of a direct child block of the file's root ("items_game"
        // when present, otherwise the file itself), or null.
        private static string? FindTopLevelBlock(string text, string name)
        {
            var rootBody = GetRootBodyStart(text);
            foreach (var child in EnumerateObjectChildren(text, rootBody))
            {
                if (string.Equals(child.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return child.Value;
                }
            }

            return null;
        }

        private static int GetRootBodyStart(string text)
        {
            var index = 0;
            var first = ReadToken(text, ref index);
            SkipTrivia(text, ref index);
            if (string.Equals(first, "items_game", StringComparison.OrdinalIgnoreCase) && index < text.Length && text[index] == '{')
            {
                return index + 1;
            }

            return 0;
        }

        public static Dictionary<string, uint> ParseHeroIds(string text)
        {
            var heroes = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var bodyStart = FindSectionBodyStart(text, "DOTAHeroes");
            if (bodyStart < 0)
            {
                return heroes;
            }

            foreach (var child in EnumerateObjectChildren(text, bodyStart))
            {
                if (!child.Key.StartsWith("npc_dota_hero_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var idText = ParseKvBlock(child.Key, child.Value).Str("HeroID");
                if (uint.TryParse(idText, out var heroId) && heroId != 0)
                {
                    heroes[child.Key] = heroId;
                }
            }

            return heroes;
        }

        public static Dictionary<string, Dictionary<string, uint>> ParseHeroSlots(string text)
        {
            var heroes = new Dictionary<string, Dictionary<string, uint>>(StringComparer.OrdinalIgnoreCase);
            var bodyStart = FindSectionBodyStart(text, "DOTAHeroes");
            if (bodyStart < 0)
            {
                return heroes;
            }

            foreach (var hero in EnumerateObjectChildren(text, bodyStart))
            {
                if (!hero.Key.StartsWith("npc_dota_hero_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var slotsNode = ParseKvBlock(hero.Key, hero.Value).Find("ItemSlots");
                if (slotsNode?.Children == null)
                {
                    continue;
                }

                var slots = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                foreach (var slotBlock in slotsNode.Children.Where(child => child.IsObject))
                {
                    var slotName = slotBlock.Str("SlotName");
                    if (!string.IsNullOrWhiteSpace(slotName) &&
                        uint.TryParse(slotBlock.Str("SlotIndex"), out var slotIndex))
                    {
                        slots[slotName.Trim().ToLowerInvariant()] = slotIndex;
                    }
                }

                if (slots.Count > 0)
                {
                    heroes[hero.Key] = slots;
                }
            }

            return heroes;
        }

        // What the last ParseItems call found that the caller may want to report.
        public sealed class ParseDiagnostics
        {
            // Hero items (used_by_heroes set) whose whole prefab chain defines no
            // item_slot/loadout_slot. They are excluded and never given a guessed slot.
            public List<string> SlotlessHeroItems { get; } = new();
            public HashSet<string> UnresolvedPrefabs { get; } = new(StringComparer.OrdinalIgnoreCase);
            public int ExcludedDefault { get; set; }
            public int ExcludedBundle { get; set; }
            public int ExcludedTool { get; set; }
            public int ExcludedOther { get; set; }
        }

        public static List<ApiDotaItem> ParseItems(string text, Dictionary<string, uint> heroIds, ParseDiagnostics? diagnostics = null)
        {
            diagnostics ??= new ParseDiagnostics();
            var items = new List<ApiDotaItem>();
            var itemsBlock = FindTopLevelBlock(text, "items");
            if (itemsBlock == null)
            {
                throw new InvalidDataException("items_game.txt does not contain the items section.");
            }

            var prefabs = ParsePrefabs(text);
            foreach (var child in EnumerateObjectChildren(itemsBlock, 1))
            {
                if (!uint.TryParse(child.Key, out var defIndex) || defIndex == 0)
                {
                    continue;
                }

                var effective = ResolveItem(ParseKvBlock(child.Key, child.Value), prefabs);
                foreach (var unresolved in effective.UnresolvedPrefabs)
                {
                    diagnostics.UnresolvedPrefabs.Add(unresolved);
                }

                // Everything below comes from the effective (inherited) definition.
                var fields = effective.Fields;
                var name = FirstNonEmpty(fields.Str("name"), child.Key);
                var prefab = fields.Str("prefab");
                var imageInventory = fields.Str("image_inventory");
                var rawSlot = FirstNonEmpty(fields.Str("item_slot"), fields.Str("loadout_slot"));
                var quality = FirstNonEmpty(fields.Str("item_quality"), "unique");
                var rarity = fields.Str("item_rarity");
                var heroNames = ReadUsedByHeroes(fields);
                var heroIdList = heroNames
                    .Select(hero => heroIds.TryGetValue(hero, out var heroId) ? heroId : 0)
                    .Where(heroId => heroId != 0)
                    .Distinct()
                    .OrderBy(heroId => heroId)
                    .ToList();

                var normalizedPrefab = NormalizeImportedSlot(prefab);
                var globalPrefab = GlobalPrefabOf(normalizedPrefab, effective.Chain);
                var slot = ResolveSlot(rawSlot, globalPrefab);

                // Exclusion rules (single place): items that are never loadout cosmetics.
                //  - default items (name / prefab contains "default"): the stock look.
                //  - bundles: any prefab in the chain whose name contains "bundle".
                //  - tools: any prefab in the chain listed in BlockedPrefabs, or a blocked slot
                //    (tool, socket_gem): chests, keys, gems, stickers, leagues, recipes...
                var isDefault = name.Contains("default", StringComparison.OrdinalIgnoreCase) ||
                                prefab.Contains("default_item", StringComparison.OrdinalIgnoreCase);
                var isBundle = effective.Chain.Any(IsBundlePrefab);
                var isTool = effective.Chain.Any(IsBlockedPrefab) || IsBlockedSlot(slot);
                if (isDefault || isBundle || isTool)
                {
                    if (isDefault) diagnostics.ExcludedDefault++;
                    else if (isBundle) diagnostics.ExcludedBundle++;
                    else diagnostics.ExcludedTool++;
                    continue;
                }

                // Dota has two catalog families that both become type 1
                // CSOEconItem objects. Hero cosmetics declare used_by_heroes
                // and a slot. Account/global loadout cosmetics (couriers,
                // terrains, HUDs, announcers, effects) do not declare
                // used_by_heroes; their slot comes from the prefab. Both stay in
                // the owned catalog so the TS GC can send the complete SO cache.
                if (!IsEquipableCosmetic(globalPrefab, slot, heroIdList))
                {
                    if (heroIdList.Count > 0 && string.IsNullOrWhiteSpace(slot))
                    {
                        diagnostics.SlotlessHeroItems.Add($"{defIndex} {name} [{prefab}]");
                    }
                    else
                    {
                        diagnostics.ExcludedOther++;
                    }

                    continue;
                }

                ReadStyles(fields, out var styleCount, out var unlockableStylesMask);
                items.Add(new ApiDotaItem
                {
                    DefIndex = defIndex,
                    Name = name,
                    Prefab = prefab,
                    Slot = slot,
                    Quality = quality,
                    QualityId = QualityIds.TryGetValue(quality, out var qualityId) ? qualityId : 6,
                    Rarity = rarity,
                    RarityId = RarityIds.TryGetValue(rarity, out var rarityId) ? rarityId : 0,
                    ImageInventory = imageInventory,
                    IsBundle = false,
                    IsDefault = false,
                    IsTool = false,
                    HeroNames = heroNames,
                    HeroIds = heroIdList,
                    StyleCount = styleCount,
                    UnlockableStylesMask = unlockableStylesMask
                });
            }

            return items
                .GroupBy(item => item.DefIndex)
                .Select(group => group.First())
                .OrderBy(item => item.DefIndex)
                .ToList();
        }

        // The attribute 400 bitmask is a uint32 and bit 31 would not survive the signed
        // host boundary, so only style indices below this limit are tracked.
        public const uint MaxStyleIndex = 30;

        // visuals/styles of the effective definition: StyleCount is the highest declared
        // style index + 1, the mask holds the styles (other than 0) with an unlock block.
        private static void ReadStyles(KvNode fields, out uint styleCount, out uint unlockableStylesMask)
        {
            styleCount = 0;
            unlockableStylesMask = 0;
            var styles = fields.Find("visuals")?.Find("styles");
            if (styles?.Children == null)
            {
                return;
            }

            foreach (var style in styles.Children)
            {
                if (!style.IsObject || !uint.TryParse(style.Key, out var index) || index > MaxStyleIndex)
                {
                    continue;
                }

                styleCount = Math.Max(styleCount, index + 1);
                if (index != 0 && style.Find("unlock") != null)
                {
                    unlockableStylesMask |= 1u << (int)index;
                }
            }
        }

        // The item's own prefab name decides first (as before); otherwise the
        // first inherited prefab that is a global loadout prefab.
        private static string GlobalPrefabOf(string normalizedPrefab, HashSet<string> chain)
        {
            if (GlobalLoadoutPrefabSlots.ContainsKey(normalizedPrefab))
            {
                return normalizedPrefab;
            }

            foreach (var name in chain)
            {
                var normalized = NormalizeImportedSlot(name);
                if (GlobalLoadoutPrefabSlots.ContainsKey(normalized))
                {
                    return normalized;
                }
            }

            return normalizedPrefab;
        }

        private static string ResolveSlot(string slot, string normalizedGlobalPrefab)
        {
            if (GlobalLoadoutPrefabSlots.TryGetValue(normalizedGlobalPrefab, out var globalSlot))
            {
                var normalizedSlot = NormalizeImportedSlot(slot ?? string.Empty);
                return !string.IsNullOrWhiteSpace(normalizedSlot) && GlobalLoadoutSlots.Contains(normalizedSlot)
                    ? normalizedSlot
                    : globalSlot;
            }

            // "none" is the explicit "does not go in any slot" marker (the misc prefab default).
            var normalized = string.IsNullOrWhiteSpace(slot) ? string.Empty : NormalizeImportedSlot(slot);
            return normalized == "none" ? string.Empty : normalized;
        }

        // Used when a stored catalog is reloaded: only normalises the stored slot
        // (and applies the global prefab slot); it never guesses from names.
        public static string InferItemSlot(string slot, string prefab)
        {
            return ResolveSlot(slot, NormalizeImportedSlot(prefab ?? string.Empty));
        }

        private static List<string> ReadUsedByHeroes(KvNode fields)
        {
            var node = fields.Find("used_by_heroes");
            if (node?.Children == null)
            {
                return new List<string>();
            }

            return node.Children
                .Where(child => !child.IsObject &&
                                child.Key.StartsWith("npc_dota_hero_", StringComparison.OrdinalIgnoreCase) &&
                                child.Value == "1")
                .Select(child => child.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(hero => hero)
                .ToList();
        }

        private static string NormalizeImportedSlot(string slot)
        {
            return slot.Trim()
                .ToLowerInvariant()
                .Replace(' ', '_');
        }

        private static readonly string[] KnownSlotNames =
        {
            "offhand_weapon",
            "ambient_effects",
            "ability_effects_1",
            "ability_effects_2",
            "ability_effects_3",
            "ability_effects_4",
            "persona_selector",
            "hero_effigy",
            "hero_base",
            "weapon_persona_1",
            "offhand_weapon_persona_1",
            "head_persona_1",
            "armor_persona_1",
            "back_persona_1",
            "arms_persona_1",
            "tail_persona_1",
            "taunt_persona_1",
            "weapon",
            "head",
            "shoulder",
            "arms",
            "back",
            "belt",
            "misc",
            "taunt",
            "summon",
            "mount",
            "ability2",
            "ability",
            "ability1",
            "ability3",
            "ability4",
            "ability_ultimate",
            "armor",
            "neck",
            "legs",
            "tail",
            "costume",
            "voice",
            "announcer",
            "mega_kills",
            "courier",
            "courier_effect",
            "ward",
            "terrain",
            "weather",
            "hud_skin",
            "loading_screen",
            "cursor_pack",
            "music",
            "emblem",
            "versus_screen",
            "teleport_effect",
            "blink_effect",
            "streak_effect",
            "map_effect",
            "death_effect",
            "head_effect",
            "radiantcreeps",
            "direcreeps",
            "radiantsiegecreeps",
            "diresiegecreeps",
            "radianttowers",
            "diretowers",
            "roshan",
            "tormentor",
            "ancient",
            "summons",
            "heroic_statue",
            "pet_effigy",
            "multikill_banner"
        };

        private static readonly Dictionary<string, string> GlobalLoadoutPrefabSlots = new(StringComparer.OrdinalIgnoreCase)
        {
            ["announcer"] = "announcer",
            ["courier"] = "courier",
            ["courier_wearable"] = "courier",
            ["courier_effect"] = "courier_effect",
            ["cursor_pack"] = "cursor_pack",
            ["death_effect"] = "death_effect",
            ["direcreeps"] = "direcreeps",
            ["diresiegecreeps"] = "diresiegecreeps",
            ["diretowers"] = "diretowers",
            ["emblem"] = "emblem",
            ["head_effect"] = "head_effect",
            ["hud_skin"] = "hud_skin",
            ["loading_screen"] = "loading_screen",
            ["map_effect"] = "map_effect",
            ["music"] = "music",
            ["radiantcreeps"] = "radiantcreeps",
            ["radiantsiegecreeps"] = "radiantsiegecreeps",
            ["radianttowers"] = "radianttowers",
            ["roshan"] = "roshan",
            ["streak_effect"] = "streak_effect",
            ["terrain"] = "terrain",
            ["tormentor"] = "tormentor",
            ["versus_screen"] = "versus_screen",
            ["ward"] = "ward",
            ["weather"] = "weather",
            ["teleport_effect"] = "teleport_effect",
            ["blink_effect"] = "blink_effect"
        };

        private static readonly HashSet<string> BlockedPrefabs = new(StringComparer.OrdinalIgnoreCase)
        {
            "autograph_rune",
            "battle_pass",
            "compendium",
            "dynamic_recipe",
            "emoticon_tool",
            "event_game",
            "fantasy_ticket",
            "gift",
            "key",
            "league",
            "misc_tool",
            "pennant",
            "player_card",
            "recipe",
            "retired_treasure_chest",
            "socket_gem",
            "sticker",
            "sticker_capsule",
            "tool",
            "treasure_chest"
        };

        private static readonly HashSet<string> BlockedSlots = new(StringComparer.OrdinalIgnoreCase)
        {
            "tool",
            "socket_gem"
        };

        private static readonly HashSet<string> GlobalLoadoutSlots = new(KnownSlotNames.Where(slot =>
            GlobalLoadoutPrefabSlots.ContainsValue(slot) ||
            slot is "ancient" or "heroic_statue" or "multikill_banner" or "pet_effigy" or "summons"), StringComparer.OrdinalIgnoreCase);

        private static bool IsEquipableCosmetic(string normalizedPrefab, string slot, List<uint> heroIds)
        {
            if (GlobalLoadoutPrefabSlots.ContainsKey(normalizedPrefab) || GlobalLoadoutSlots.Contains(slot))
            {
                return true;
            }

            return heroIds.Count > 0 && !string.IsNullOrWhiteSpace(slot);
        }

        private static bool IsBundlePrefab(string normalizedPrefab)
        {
            return normalizedPrefab.Contains("bundle", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBlockedPrefab(string normalizedPrefab)
        {
            return BlockedPrefabs.Contains(normalizedPrefab);
        }

        private static bool IsBlockedSlot(string slot)
        {
            return BlockedSlots.Contains(slot);
        }

        private static string FirstNonEmpty(params string[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        private static int FindSectionBodyStart(string text, string sectionName)
        {
            var token = $"\"{sectionName}\"";
            var sectionIndex = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (sectionIndex < 0)
            {
                return -1;
            }

            var braceIndex = text.IndexOf('{', sectionIndex + token.Length);
            return braceIndex < 0 ? -1 : braceIndex + 1;
        }

        private static IEnumerable<KeyValuePair<string, string>> EnumerateObjectChildren(string text, int bodyStart)
        {
            var index = bodyStart;
            while (index < text.Length)
            {
                SkipTrivia(text, ref index);
                if (index >= text.Length || text[index] == '}')
                {
                    yield break;
                }

                var key = ReadToken(text, ref index);
                if (string.IsNullOrEmpty(key))
                {
                    yield break;
                }

                SkipTrivia(text, ref index);
                if (index >= text.Length)
                {
                    yield break;
                }

                if (text[index] != '{')
                {
                    _ = ReadToken(text, ref index);
                    continue;
                }

                var blockStart = index;
                var blockEnd = FindMatchingBrace(text, index);
                if (blockEnd <= blockStart)
                {
                    yield break;
                }

                yield return new KeyValuePair<string, string>(key, text.Substring(blockStart, blockEnd - blockStart + 1));
                index = blockEnd + 1;
            }
        }

        private static int FindMatchingBrace(string text, int openBrace)
        {
            var depth = 0;
            var inString = false;
            for (var i = openBrace; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"' && (i == 0 || text[i - 1] != '\\'))
                {
                    inString = !inString;
                    continue;
                }

                if (inString)
                {
                    continue;
                }

                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        private static void SkipTrivia(string text, ref int index)
        {
            while (index < text.Length)
            {
                if (char.IsWhiteSpace(text[index]))
                {
                    index++;
                    continue;
                }

                if (index + 1 < text.Length && text[index] == '/' && text[index + 1] == '/')
                {
                    index += 2;
                    while (index < text.Length && text[index] != '\n')
                    {
                        index++;
                    }

                    continue;
                }

                break;
            }
        }

        private static string ReadToken(string text, ref int index)
        {
            SkipTrivia(text, ref index);
            if (index >= text.Length)
            {
                return string.Empty;
            }

            if (text[index] == '"')
            {
                index++;
                var start = index;
                while (index < text.Length && !(text[index] == '"' && text[index - 1] != '\\'))
                {
                    index++;
                }

                var value = text.Substring(start, Math.Max(0, index - start));
                if (index < text.Length)
                {
                    index++;
                }

                return value;
            }

            var tokenStart = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] != '{' && text[index] != '}')
            {
                index++;
            }

            return text.Substring(tokenStart, index - tokenStart);
        }
    }
}




