using TypeSharp.VM.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;

namespace SKYNET_server.Services;

public static partial class GcScriptSelfCheck
{
    private const uint DotaAppId = 570;
    private const ulong TestSteamId = 76561197960287930UL;

    public static bool Run(Action<string> write)
    {
        var contentRoot = ResolveContentRoot(Directory.GetCurrentDirectory());
        write($"GC self-check content root: {contentRoot}");

        var trace = new GameCoordinatorTraceService();
        var plugin = new GameCoordinatorScriptPlugin(
            new SelfCheckEnvironment(contentRoot),
            NullLogger<GameCoordinatorScriptPlugin>.Instance,
            trace);

        var context = new GameCoordinatorContext
        {
            AppId = DotaAppId,
            SteamId = TestSteamId,
            AccountId = 15892202,
            PersonaName = "GcScriptSelfCheck",
            ClientIp = "127.0.0.1"
        };
        var serverContext = new GameCoordinatorContext
        {
            AppId = DotaAppId,
            SteamId = 85568397966950859UL,
            AccountId = 0,
            PersonaName = "GcScriptSelfCheck Dedicated",
            ClientIp = "192.168.212.252"
        };
        var friendContext = new GameCoordinatorContext
        {
            AppId = DotaAppId,
            SteamId = 76561197960287931UL,
            AccountId = 15892203,
            PersonaName = "GcScriptFriend",
            ClientIp = "192.168.212.253"
        };
        var queuedMessages = new List<(ulong SteamId, ApiGCMessage Message)>();
        var selfCheckDb = Path.Combine(Path.GetTempPath(), "skynet-gc-selfcheck", Guid.NewGuid().ToString("N"), "dota.db");
        DotaStatsAccountIdentity? ResolveIdentity(uint accountId)
        {
            if (accountId == context.AccountId)
            {
                return new DotaStatsAccountIdentity(context.AccountId, context.SteamId, context.PersonaName);
            }

            if (accountId == friendContext.AccountId)
            {
                return new DotaStatsAccountIdentity(friendContext.AccountId, friendContext.SteamId, friendContext.PersonaName);
            }

            return null;
        }

        DotaGcRuntimeServices.StatsStore = new DotaStatsStore(selfCheckDb, ResolveIdentity);
        DotaGcRuntimeServices.GuildStore = new DotaGuildStore(selfCheckDb, ResolveIdentity);
        DotaGcRuntimeServices.PendingMessageQueued = (steamId, message) =>
            queuedMessages.Add((steamId, message));
        DotaGcRuntimeServices.TeamJsonProvider = teamId => teamId == 7733573
            ? """
              {
                "teamId":"7733573",
                "name":"SKYNET",
                "tag":"",
                "teamJson":"{\"teamLogo\":\"3255294647392078090\",\"teamBaseLogo\":\"7163376947542189088\",\"teamBannerLogo\":\"7954877705993612385\",\"teamLogoUrl\":\"\",\"teamAbbreviation\":\"\"}"
              }
              """
            : "{}";
        DotaGcRuntimeServices.TeamsForAccountJsonProvider = accountId => accountId == context.AccountId
            ? """
              [
                {
                  "teamId":"7733573",
                  "name":"SKYNET",
                  "tag":"",
                  "teamJson":"{\"teamLogo\":\"3255294647392078090\",\"teamBaseLogo\":\"7163376947542189088\",\"teamBannerLogo\":\"7954877705993612385\",\"teamLogoUrl\":\"\",\"teamAbbreviation\":\"\"}",
                  "role":1
                }
              ]
              """
            : "[]";
        var inventoryFixture = new SelfCheckInventoryFixture();
        DotaGcRuntimeServices.InventoryProvider = inventoryFixture.GetInventory;
        DotaGcRuntimeServices.EquipItemSink = inventoryFixture.EquipItem;
        DotaGcRuntimeServices.SetItemStyleSink = inventoryFixture.SetItemStyle;
        DotaGcRuntimeServices.UnlockItemStyleSink = inventoryFixture.UnlockItemStyle;
        DotaGcRuntimeServices.ClientVersionProvider = () => 6860;
        SeedSocialMatchData(DotaGcRuntimeServices.StatsStore, context);

        var ok = true;
        ok &= ExpectLobbyDotaTvDelayValues(write);
        ok &= ExpectSequence(plugin, context, 4006, new uint[] { 4009, 4004, 4009 }, write);
        ok &= ExpectWelcomeInventoryFlow(plugin, context, write);
        ok &= ExpectResponse(plugin, context, 2536, 2537, 1, write);
        ok &= ExpectResponse(plugin, context, 2581, 2582, 1, write);
        ok &= ExpectResponse(plugin, context, 2569, 2570, 1, write);
        ok &= ExpectResponse(plugin, context, 2577, 2578, 1, write);
        ok &= ExpectHandled(plugin, context, 2617, 0, write);
        ok &= ExpectResponse(plugin, context, 4501, 4502, 1, write);
        ok &= ExpectHandled(plugin, context, 4523, 0, write);
        ok &= ExpectResponse(plugin, context, 7009, 7010, 1, write);
        ok &= ExpectChatFlow(plugin, context, friendContext, queuedMessages, write);
        ok &= ExpectGameServerWelcomeFlow(plugin, serverContext, write);
        ok &= ExpectCreateLobbyFlow(plugin, context, write);
        ok &= ExpectLobbyBotScriptFlow(plugin, context, write);
        ok &= ExpectLobbyDiscoveryFlow(plugin, friendContext, write);
        ok &= ExpectLobbyInviteFlow(plugin, context, queuedMessages, write);
        ok &= ExpectLobbyJoinFlow(plugin, context, friendContext, queuedMessages, write);
        ok &= ExpectApplyTeamFlow(plugin, context, friendContext, queuedMessages, write);
        ok &= ExpectTeamLogoRoundTrip(plugin, context, contentRoot, write);
        ok &= ExpectLaunchFlow(plugin, context, friendContext, queuedMessages, write);
        ok &= ExpectEquipBeforeServerFlow(plugin, context, serverContext.SteamId, queuedMessages, write);
        ok &= ExpectDedicatedAttachFlow(plugin, context, friendContext, serverContext, queuedMessages, write);
        ok &= ExpectEquipVisibleCatalogItemFlow(plugin, context, serverContext.SteamId, queuedMessages, write);
        ok &= ExpectEquipSwapSequenceFlow(plugin, context, serverContext.SteamId, queuedMessages, write);
        ok &= ExpectEquipRecipientsFlow(plugin, context, friendContext, serverContext.SteamId, queuedMessages, write);
        ok &= ExpectItemStyleFlow(plugin, context, write);
        ok &= ExpectConnectedPlayersFlow(plugin, context, serverContext, queuedMessages, write);
        ok &= ExpectHelloAfterInvitedLobbyGoneFlow(plugin, context, friendContext, queuedMessages, write);
        ok &= ExpectLeaveWithoutSessionFlow(plugin, write);
        ok &= ExpectResponse(plugin, context, 7026, 7546, 1, write);
        ok &= ExpectResponse(plugin, context, 7072, 7087, 1, write);
        ok &= ExpectResponse(plugin, context, 7078, 7079, 1, write);
        ok &= ExpectResponse(plugin, context, 7082, 7083, 1, write);
        ok &= ExpectResponse(plugin, context, 7095, 7096, 1, write);
        ok &= ExpectSocialMatchDetails(plugin, context, 90000000000042UL, write);
        ok &= ExpectResponse(plugin, context, 7200, 7201, 1, write);
        ok &= ExpectResponse(plugin, context, 7274, 7275, 1, write);
        ok &= ExpectResponse(plugin, context, 7381, 7382, 1, write);
        ok &= ExpectResponse(plugin, context, 7387, 7388, 1, write);
        ok &= ExpectTargetedResponse(plugin, context, 15000, 15001, 90000000000150UL, write);
        ok &= ExpectResponse(plugin, context, 7408, 7409, 1, write);
        ok &= ExpectResponse(plugin, context, 7427, 7428, 1, write);
        ok &= ExpectHandled(plugin, context, 7497, 0, write);
        ok &= ExpectResponse(plugin, context, 7503, 7504, 1, write);
        ok &= ExpectResponse(plugin, context, 7531, 7382, 1, write);
        ok &= ExpectResponse(plugin, context, 7536, 7537, 1, write);
        ok &= ExpectResponse(plugin, context, 7541, 7542, 1, write);
        ok &= ExpectResponse(plugin, context, 7543, 7544, 1, write);
        ok &= ExpectResponse(plugin, context, 7550, 7551, 1, write);
        ok &= ExpectResponse(plugin, context, 7552, 7553, 1, write);
        ok &= ExpectResponse(plugin, context, 7521, 7522, 1, write);
        ok &= ExpectResponse(plugin, context, 7527, 7528, 1, write);
        ok &= ExpectResponse(plugin, context, 7534, 7535, 1, write);
        ok &= ExpectResponse(plugin, context, 7538, 7539, 1, write);
        ok &= ExpectProfileCardAndUpdateFlow(plugin, context, write);
        ok &= ExpectResponse(plugin, context, 7584, 7586, 1, write);
        ok &= ExpectResponse(plugin, context, 7606, 7607, 1, write);
        ok &= ExpectResponse(plugin, context, 8078, 8079, 1, write);
        ok &= ExpectResponse(plugin, context, 8082, 8083, 1, write);
        ok &= ExpectResponse(plugin, context, 8095, 8096, 1, write);
        ok &= ExpectConductDefaultsAndOptIn(plugin, context, friendContext, serverContext, selfCheckDb, ResolveIdentity, write);
        ok &= ExpectResponse(plugin, context, 8111, 8112, 1, write);
        ok &= ExpectResponse(plugin, context, 8113, 8114, 1, write);
        ok &= ExpectResponse(plugin, context, 8137, 8136, 1, write);
        ok &= ExpectResponse(plugin, context, 8211, 8212, 1, write);
        ok &= ExpectResponse(plugin, context, 8006, 8007, 1, write);
        ok &= ExpectResponse(plugin, context, 8009, 8010, 1, write);
        ok &= ExpectResponse(plugin, context, 8016, 8017, 1, write);
        ok &= ExpectSocialMatchPostComment(plugin, context, 90000000000042UL, write);
        ok &= ExpectHandled(plugin, context, 8041, 0, write);
        ok &= ExpectResponse(plugin, context, 8034, 8035, 1, write);
        ok &= ExpectResponse(plugin, context, 8073, 8074, 1, write);
        ok &= ExpectResponse(plugin, context, 8124, 8125, 1, write);
        ok &= ExpectHandled(plugin, context, 8255, 0, write);
        ok &= ExpectResponse(plugin, context, 8262, 8263, 1, write);
        ok &= ExpectResponse(plugin, context, 8268, 8269, 1, write);
        ok &= ExpectResponse(plugin, context, 8270, 8271, 1, write);
        ok &= ExpectResponse(plugin, context, 8274, 8275, 1, write);
        ok &= ExpectResponse(plugin, context, 8303, 8304, 1, write);
        ok &= ExpectResponse(plugin, context, 8305, 8306, 1, write);
        ok &= ExpectResponse(plugin, context, 8332, 8333, 1, write);
        ok &= ExpectResponse(plugin, context, 8334, 8335, 1, write);
        ok &= ExpectResponse(plugin, context, 8349, 8350, 1, write);
        ok &= ExpectResponse(plugin, context, 8676, 8677, 1, write);
        ok &= ExpectResponse(plugin, context, 8673, 8674, 1, write);
        ok &= ExpectResponse(plugin, context, 8687, 8688, 1, write);
        ok &= ExpectResponse(plugin, context, 8716, 8717, 1, write);
        ok &= ExpectHandled(plugin, context, 8718, 0, write);
        ok &= ExpectResponse(plugin, context, 8727, 8728, 1, write);
        ok &= ExpectResponse(plugin, context, 8729, 8730, 1, write);
        ok &= ExpectResponse(plugin, context, 8793, 8794, 1, write);
        ok &= ExpectResponse(plugin, context, 8798, 8799, 1, write);
        ok &= ExpectResponse(plugin, context, 8800, 8801, 1, write);
        ok &= ExpectResponse(plugin, context, 8851, 8852, 1, write);
        ok &= ExpectResponse(plugin, context, 8853, 8854, 1, write);
        ok &= ExpectResponse(plugin, context, 8879, 8880, 1, write);
        ok &= ExpectResponse(plugin, context, 8886, 8887, 1, write);
        ok &= ExpectResponse(plugin, context, 8888, 8889, 1, write);
        ok &= ExpectResponse(plugin, context, 8944, 8945, 1, write);
        ok &= ExpectResponse(plugin, context, 9023, 9024, 1, write);
        ok &= ExpectUnhandled(plugin, context, 999999, write);
        ok &= ExpectProtoInt64IsBigInt(contentRoot, write);
        ok &= ExpectUInt64FieldFromUInt32(contentRoot, write);
        ok &= ExpectPartyPingBitmaskFlow(plugin, context, friendContext, queuedMessages, write);

        foreach (var entry in trace.GetSince(0))
        {
            write($"trace {entry.Kind} app={entry.AppId} msg={entry.MessageType} size={entry.Size} {entry.Detail}");
        }

        // after the trace listing: the sweep fills the trace buffer with its own traffic
        ok &= ExpectEmptyBodySweep(plugin, context, serverContext, trace, contentRoot, write);
        ok &= ExpectStorageService(write);
        ok &= ExpectContractsDll(contentRoot, write);

        write(ok ? "PASS" : "FAIL");
        return ok;
    }

    private static bool ExpectSequence(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        uint requestType,
        uint[] expectedResponseTypes,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(requestType));
        var actual = response.Messages.Select(message => message.MessageType).ToArray();
        var ok = response.Handled
            && actual.Length == expectedResponseTypes.Length
            && actual.SequenceEqual(expectedResponseTypes)
            && response.Messages.All(message => message.Protobuf);
        write($"{requestType} -> handled={response.Handled}, messages=[{string.Join(",", actual)}], ok={ok}");
        return ok;
    }

    private static bool ExpectResponse(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        uint requestType,
        uint expectedResponseType,
        int expectedCount,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(requestType));
        var matching = response.Messages.Count(message => message.MessageType == expectedResponseType && message.Protobuf);
        var ok = response.Handled && response.Messages.Count == expectedCount && matching == expectedCount;
        write($"{requestType} -> handled={response.Handled}, messages={response.Messages.Count}, expected={expectedResponseType}, ok={ok}");
        return ok;
    }

    // The numeric values are the game's wire values; the lobby script's default (LobbyDotaTV120) relies on them.
    private static bool ExpectLobbyDotaTvDelayValues(Action<string> write)
    {
        var ok = (int)LobbyDotaTVDelay.LobbyDotaTV10 == 0
            && (int)LobbyDotaTVDelay.LobbyDotaTV60 == 1
            && (int)LobbyDotaTVDelay.LobbyDotaTV120 == 2
            && (int)LobbyDotaTVDelay.LobbyDotaTV300 == 3
            && (int)LobbyDotaTVDelay.LobbyDotaTV900 == 4;
        write($"LobbyDotaTVDelay 10/60/120/300/900 -> {(int)LobbyDotaTVDelay.LobbyDotaTV10}/{(int)LobbyDotaTVDelay.LobbyDotaTV60}/{(int)LobbyDotaTVDelay.LobbyDotaTV120}/{(int)LobbyDotaTVDelay.LobbyDotaTV300}/{(int)LobbyDotaTVDelay.LobbyDotaTV900}, ok={ok}");
        return ok;
    }

    private static bool ExpectHandled(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        uint requestType,
        int expectedCount,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(requestType));
        var ok = response.Handled && response.Messages.Count == expectedCount;
        write($"{requestType} -> handled={response.Handled}, messages={response.Messages.Count}, ok={ok}");
        return ok;
    }

    private static bool ExpectTargetedResponse(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        uint requestType,
        uint expectedResponseType,
        ulong sourceJobId,
        Action<string> write,
        byte[]? body = null)
    {
        var response = plugin.Exchange(context, body == null
            ? Request(requestType, sourceJobId: sourceJobId)
            : Request(requestType, body, sourceJobId: sourceJobId));
        var directReply = response.Messages.SingleOrDefault(message => message.MessageType == expectedResponseType);
        var pushMessagesUntargeted = response.Messages
            .Where(message => message.MessageType != expectedResponseType)
            .All(message => message.TargetJobId == null);
        var ok = response.Handled
            && directReply != null
            && directReply.Protobuf
            && directReply.TargetJobId == sourceJobId
            && pushMessagesUntargeted;
        var actual = response.Messages
            .Select(message => $"{message.MessageType}:{(message.TargetJobId.HasValue ? message.TargetJobId.Value.ToString() : "-")}");
        write(
            $"{requestType} -> handled={response.Handled}, messages=[{string.Join(",", actual)}], expected={expectedResponseType}:{sourceJobId}, ok={ok}");
        return ok;
    }

    private static bool ExpectWelcomeInventoryFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(4006));
        var welcomeMessage = response.Messages.FirstOrDefault(message => message.MessageType == 4004);
        var welcome = welcomeMessage == null ? null : Deserialize<CMsgClientWelcome>(welcomeMessage.PayloadBase64);
        var econCache = welcome?.OutofdateSubscribedCaches.FirstOrDefault(cache => cache.ServiceId == 1);
        var econType = econCache?.Objects.FirstOrDefault(item => item.TypeId == 1);
        var schemaType = econCache?.Objects.FirstOrDefault(item => item.TypeId == 2010);
        var items = econType?.ObjectDatas.Select(DeserializeBytes<CSOEconItem>).ToArray() ?? Array.Empty<CSOEconItem>();
        var equippedItem = items.FirstOrDefault(item => item.DefIndex == 1001);
        var unequippedItem = items.FirstOrDefault(item => item.DefIndex == 1002);
        var globalItem = items.FirstOrDefault(item => item.DefIndex == 1003);
        var expectedEconAccountId = AccountIdFromSteamId(context.SteamId);
        var ok = response.Handled
            && welcome != null
            && econCache != null
            && econCache.OwnerSoid?.Id == context.SteamId
            && schemaType != null
            && schemaType.ObjectDatas.Count == 0
            && items.Length == 4
            && items.Where(item => item.DefIndex != StyledDefIndex).All(item => item.Attributes.Count == 0 && item.Style == 0)
            && equippedItem != null
            && equippedItem.AccountId == expectedEconAccountId
            && equippedItem.EquippedStates.Count == 1
            && equippedItem.EquippedStates[0].NewClass == 1
            && equippedItem.EquippedStates[0].NewSlot == 3
            && equippedItem.Flags == 0
            && unequippedItem != null
            && unequippedItem.EquippedStates.Count == 0
            && globalItem != null
            && globalItem.EquippedStates.Count == 1
            && globalItem.EquippedStates[0].NewClass == 1000
            && globalItem.EquippedStates[0].NewSlot == 14;
        write(
            $"welcome inventory flow -> handled={response.Handled}, items={items.Length}, " +
            $"equippedDef={equippedItem?.DefIndex}, equippedStates={equippedItem?.EquippedStates.Count}, " +
            $"accountId={equippedItem?.AccountId}, class={equippedItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"slot={equippedItem?.EquippedStates.FirstOrDefault()?.NewSlot}, flags={equippedItem?.Flags}, " +
            $"expectedAccountId={expectedEconAccountId}, owner={econCache?.OwnerSoid?.Id}, schemaObjects={schemaType?.ObjectDatas.Count}, " +
            $"expectedOwner={context.SteamId}, unequippedDef={unequippedItem?.DefIndex}, " +
            $"globalDef={globalItem?.DefIndex}, globalClass={globalItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"globalSlot={globalItem?.EquippedStates.FirstOrDefault()?.NewSlot}, ok={ok}");
        return ok;
    }

    private static bool ExpectCreateLobbyFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        Action<string> write)
    {
        const ulong sourceJobId = 61;
        var response = plugin.Exchange(context, Request(7038, PracticeLobbyCreateBody(), sourceJobId: sourceJobId));
        var subscribe = response.Messages.Count >= 1 && response.Messages[0].MessageType == 24
            ? Deserialize<CMsgSOCacheSubscribed>(response.Messages[0].PayloadBase64)
            : null;
        var result = response.Messages.Count >= 2 && response.Messages[1].MessageType == 7055
            ? Deserialize<CMsgGenericResult>(response.Messages[1].PayloadBase64)
            : null;
        var subscribedLobbyPayload = subscribe?.Objects.FirstOrDefault(item => item.TypeId == 2004)?.ObjectDatas.FirstOrDefault();
        var staticLobbyPayload = subscribe?.Objects.FirstOrDefault(item => item.TypeId == 2014)?.ObjectDatas.FirstOrDefault();
        var serverLobbyPayload = subscribe?.Objects.FirstOrDefault(item => item.TypeId == 2015)?.ObjectDatas.FirstOrDefault();
        var serverStaticLobbyPayload = subscribe?.Objects.FirstOrDefault(item => item.TypeId == 2016)?.ObjectDatas.FirstOrDefault();
        var subscribedLobby = subscribedLobbyPayload is { Length: > 0 }
            ? DeserializeBytes<CSODOTALobby>(subscribedLobbyPayload)
            : null;
        var staticLobby = staticLobbyPayload is { Length: > 0 }
            ? DeserializeBytes<CSODOTAStaticLobby>(staticLobbyPayload)
            : null;
        var serverLobby = serverLobbyPayload is { Length: > 0 }
            ? DeserializeBytes<CSODOTAServerLobby>(serverLobbyPayload)
            : null;
        var serverStaticLobby = serverStaticLobbyPayload is { Length: > 0 }
            ? DeserializeBytes<CSODOTAServerStaticLobby>(serverStaticLobbyPayload)
            : null;
        var subscribeTypes = subscribe?.Objects.Select(item => item.TypeId).ToArray() ?? Array.Empty<int>();
        var extraMessage = subscribedLobby?.ExtraMessages.FirstOrDefault();
        var serverStaticMember = serverStaticLobby?.AllMembers.FirstOrDefault();
        var ok = response.Handled
            && response.Messages.Count == 2
            && response.Messages[0].TargetJobId == null
            && response.Messages[1].TargetJobId == sourceJobId
            && subscribe != null
            && subscribeTypes.SequenceEqual([2004, 2013, 2014, 2015, 2016])
            && result?.Eresult == 1
            && subscribedLobby?.AllowSpectating == true
            && subscribedLobby?.LobbyId > 9007199254740991UL
            && subscribedLobby.SeriesType == 0
            && subscribedLobby.TeamDetails.Count == 0
            && extraMessage?.Id == 8821
            && extraMessage.Contents.SequenceEqual(new byte[] { 8, 0 })
            && staticLobby?.AllMembers.Count == 1
            && staticLobby.AllMembers[0].Name == context.PersonaName
            && serverLobby?.AllMembers.Count == 1
            && serverStaticLobby?.AllMembers.Count == 1
            && serverStaticMember?.SteamId == context.SteamId
            && serverStaticMember.IsPlusSubscriber
            && serverStaticMember.FavoriteTeamPacked == 0UL
            && serverStaticMember.BannedHeroIds.SequenceEqual([75, 0, 0, 0]);
        var actual = response.Messages
            .Select(message => $"{message.MessageType}:{(message.TargetJobId.HasValue ? message.TargetJobId.Value.ToString() : "-")}");
        write(
            $"create lobby flow -> handled={response.Handled}, messages=[{string.Join(",", actual)}], " +
            $"subscribeTypes=[{string.Join(",", subscribeTypes)}], " +
            $"lobbyId={subscribedLobby?.LobbyId}, allowSpectating={subscribedLobby?.AllowSpectating}, " +
            $"seriesType={subscribedLobby?.SeriesType}, teamDetails={subscribedLobby?.TeamDetails.Count}, " +
            $"extraMsg={extraMessage?.Id}:{(extraMessage?.Contents is null ? "" : Convert.ToHexString(extraMessage.Contents))}, " +
            $"staticMembers={staticLobby?.AllMembers.Count}, staticName={staticLobby?.AllMembers.FirstOrDefault()?.Name}, " +
            $"serverLobbyMembers={serverLobby?.AllMembers.Count}, serverStaticMembers={serverStaticLobby?.AllMembers.Count}, " +
            $"serverStaticSteamId={serverStaticMember?.SteamId}, plus={serverStaticMember?.IsPlusSubscriber}, " +
            $"result={result?.Eresult}, ok={ok}");
        return ok;
    }

    /// <summary>
    /// Workshop bot script ids (bot_radiant/bot_dire) are opaque uint64 values the lobby stores and echoes back unchanged, defaulting to 0, across the
    /// whole range including values above 2^32 and 2^63.
    /// </summary>
    private static bool ExpectLobbyBotScriptFlow(GameCoordinatorScriptPlugin plugin, GameCoordinatorContext context, Action<string> write)
    {
        // Like every other detail the message replaces the stored value (the game always sends the full details), so each call carries the
        // create-time details plus the bot ids under test.
        CSODOTALobby? SetDetails(ulong botRadiant, ulong botDire)
        {
            var details = Deserialize<CMsgPracticeLobbyCreate>(Convert.ToBase64String(PracticeLobbyCreateBody())).LobbyDetails;
            details.BotRadiant = botRadiant;
            details.BotDire = botDire;
            var response = plugin.Exchange(context, Request(7046, Serialize(details)));
            var update = response.Messages.FirstOrDefault(message => message.MessageType == 26) is { } updateMessage
                ? Deserialize<CMsgSOMultipleObjects>(updateMessage.PayloadBase64)
                : null;
            var payload = update?.ObjectsModifieds.FirstOrDefault(item => item.TypeId == 2004)?.ObjectData;
            return payload is { Length: > 0 } ? DeserializeBytes<CSODOTALobby>(payload) : null;
        }

        var defaults = SetDetails(0UL, 0UL);
        var workshop = SetDetails(3246316298UL, 855965029UL);
        var maxValue = SetDetails(ulong.MaxValue, 9223372036854775808UL);
        var cleared = SetDetails(0UL, 0UL);
        var ok = defaults is { BotRadiant: 0UL, BotDire: 0UL }
            && workshop is { BotRadiant: 3246316298UL, BotDire: 855965029UL }
            && maxValue is { BotRadiant: ulong.MaxValue, BotDire: 9223372036854775808UL }
            && cleared is { BotRadiant: 0UL, BotDire: 0UL };
        write(
            $"lobby bot script ids -> default={defaults?.BotRadiant}/{defaults?.BotDire}, workshop={workshop?.BotRadiant}/{workshop?.BotDire}, " +
            $"max={maxValue?.BotRadiant}/{maxValue?.BotDire}, cleared={cleared?.BotRadiant}/{cleared?.BotDire}, ok={ok}");
        return ok;
    }

    // Regression: a player invited to a lobby that was then destroyed must still be able to say hello to the GC. The
    // GC re-sends pending invitations at every hello; the stale one used to make the script fail (map on a null lobby),
    // which dropped the player's whole GC session start.
    private static bool ExpectHelloAfterInvitedLobbyGoneFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext leaderContext,
        GameCoordinatorContext inviteeContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        plugin.Exchange(leaderContext, RequestFor(leaderContext, 7040));
        var ok = ExpectCreateLobbyFlow(plugin, leaderContext, write);
        plugin.Exchange(leaderContext, Request(4512, Serialize(new CMsgInviteToLobby { SteamId = inviteeContext.SteamId })));
        plugin.Exchange(leaderContext, RequestFor(leaderContext, 7040));
        queuedMessages.Clear();

        var hello = plugin.Exchange(inviteeContext, RequestFor(inviteeContext, 4006, Serialize(new CMsgClientHello())));
        var staleInvite = queuedMessages.Any(message =>
            message.SteamId == inviteeContext.SteamId && message.Message.MessageType == 24
            && Deserialize<CMsgSOCacheSubscribed>(message.Message.PayloadBase64).Objects.Any(item => item.TypeId == 2011))
            || hello.Messages.Any(message =>
                message.MessageType == 24
                && Deserialize<CMsgSOCacheSubscribed>(message.PayloadBase64).Objects.Any(item => item.TypeId == 2011));
        ok &= hello.Handled && hello.Messages.Any(message => message.MessageType == 4004) && !staleInvite;
        write($"hello after invited lobby gone -> handled={hello.Handled}, messages={hello.Messages.Count}, staleInvite={staleInvite}, ok={ok}");
        return ok;
    }

    // Every message id of the generated table (GC/570/generated/dota.ts, Msg) and of extra-message-ids.json is sent with an empty body, as a client and as a game server. An empty body decodes
    // to a message whose sub-messages are all null, so a read through one that a handler did not guard (a TypeError since
    // RT-55 stage 3) ends the script call: the exchange answers "not handled" and the trace records an "error" entry whose
    // text is a TypeError. Only those fail the check. Other script errors (an encode failure, a zero account id: the game
    // server context has none) come from the made-up sender and are listed as notes.
    private static bool ExpectEmptyBodySweep(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        GameCoordinatorContext serverContext,
        GameCoordinatorTraceService trace,
        string contentRoot,
        Action<string> write)
    {
        if (!plugin.TryGetApp(DotaAppId, out _))
        {
            write("empty body sweep -> app 570 missing");
            return false;
        }

        // limit: a TypeError that a handler catches itself never reaches the trace as an error, so this sweep cannot see it
        // the trace keeps the last 1000 entries only: read it after every exchange
        var lastSeq = trace.GetSince(0).LastOrDefault()?.Seq ?? 0;
        var errors = new List<(string Sender, GameCoordinatorTraceService.TraceEntry Entry)>();
        var sent = 0;
        var messageIds = ReadGeneratedMessageIds(contentRoot);
        foreach (var messageType in messageIds)
        {
            foreach (var gameServer in new[] { false, true })
            {
                var sender = gameServer ? serverContext : context;
                plugin.Exchange(sender, RequestFor(sender, messageType, gameServer));
                sent++;
                var fresh = trace.GetSince(lastSeq);
                lastSeq = fresh.LastOrDefault()?.Seq ?? lastSeq;
                errors.AddRange(fresh.Where(entry => entry.Kind == "error").Select(entry => (gameServer ? "server" : "client", entry)));
            }
        }

        var nullish = errors.Where(error => error.Entry.Detail.Contains("TypeError", StringComparison.Ordinal)
            || error.Entry.Detail.Contains("Cannot read properties", StringComparison.Ordinal)
            || error.Entry.Detail.Contains("Cannot set properties", StringComparison.Ordinal)).ToArray();
        foreach (var error in errors.Take(20))
        {
            write($"empty body sweep {(nullish.Contains(error) ? "FAILED" : "note")} {error.Sender} msg={error.Entry.MessageType}: {error.Entry.Detail.Split('\n')[0]}");
        }

        var ok = nullish.Length == 0;
        write($"empty body sweep -> ids={messageIds.Count}, sent={sent}, scriptErrors={errors.Count}, nullishErrors={nullish.Length}, ok={ok}");
        return ok;
    }

    private static List<uint> ReadGeneratedMessageIds(string contentRoot)
    {
        var ids = new SortedSet<uint>();
        var lines = File.ReadAllLines(Path.Combine(contentRoot, "GC", "570", "generated", "dota.ts"));
        var inTable = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("export const Msg: {", StringComparison.Ordinal))
            {
                inTable = false;
            }
            else if (line.StartsWith("} = {", StringComparison.Ordinal) && !inTable)
            {
                inTable = true;
                continue;
            }
            else if (inTable && line.StartsWith("};", StringComparison.Ordinal))
            {
                break;
            }

            if (!inTable)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var comma = line.LastIndexOf(',');
            if (colon > 0 && comma > colon && uint.TryParse(line[(colon + 1)..comma].Trim(), out var id))
            {
                ids.Add(id);
            }
        }

        var extra = Path.Combine(contentRoot, "GC", "570", "contracts", "extra-message-ids.json");
        if (File.Exists(extra))
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(extra));
            foreach (var property in document.RootElement.EnumerateObject())
            {
                ids.Add(property.Value.GetUInt32());
            }
        }

        return ids.ToList();
    }

    // Regression: a client that kept its lobby while the server restarted has no GC session here. Its leave and abandon
    // requests used to be answered with nothing, so the client stayed in a lobby the server no longer knew. The GC now
    // answers "no session" (the client then drops its state and says hello again); with a session they stay silent.
    private static bool ExpectLeaveWithoutSessionFlow(GameCoordinatorScriptPlugin plugin, Action<string> write)
    {
        var stranger = new GameCoordinatorContext
        {
            AppId = DotaAppId,
            SteamId = 76561197960299999UL,
            AccountId = 15899999,
            PersonaName = "GcScriptStranger",
            ClientIp = "192.168.212.254"
        };

        var ok = true;
        foreach (var requestType in new uint[] { 7035, 7040 })
        {
            var response = plugin.Exchange(stranger, RequestFor(stranger, requestType));
            var status = response.Messages.Where(message => message.MessageType == 4009).Select(message => Deserialize<CMsgConnectionStatus>(message.PayloadBase64)).ToArray();
            var noSession = response.Handled && response.Messages.Count == 1 && status.Length == 1 && status[0].Status == GCConnectionStatus.GCConnectionStatusNOSESSION;
            write($"request {requestType} without a session -> handled={response.Handled}, messages={response.Messages.Count}, noSession={noSession}");
            ok &= noSession;
        }

        plugin.Exchange(stranger, RequestFor(stranger, 4006, Serialize(new CMsgClientHello())));
        foreach (var requestType in new uint[] { 7035, 7040 })
        {
            var response = plugin.Exchange(stranger, RequestFor(stranger, requestType));
            var silent = response.Handled && !response.Messages.Any(message => message.MessageType == 4009);
            write($"request {requestType} with a session -> handled={response.Handled}, messages={response.Messages.Count}, silent={silent}");
            ok &= silent;
        }

        write($"leave without a session flow -> ok={ok}");
        return ok;
    }

    private static bool ExpectLobbyInviteFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        const ulong inviteeSteamId = 76561197960287931UL;
        queuedMessages.Clear();

        var response = plugin.Exchange(context, Request(4512, Serialize(new CMsgInviteToLobby { SteamId = inviteeSteamId })));
        var reply = response.Messages.FirstOrDefault(message => message.MessageType == 4502);
        var created = reply == null ? null : Deserialize<CMsgInvitationCreated>(reply.PayloadBase64);
        var queued = queuedMessages.FirstOrDefault(message => message.SteamId == inviteeSteamId && message.Message.MessageType == 24);
        var inviteCache = queued.Message == null ? null : Deserialize<CMsgSOCacheSubscribed>(queued.Message.PayloadBase64);
        var inviteType = inviteCache?.Objects.FirstOrDefault(item => item.TypeId == 2011);
        var invitePayload = inviteType?.ObjectDatas.FirstOrDefault();
        var invite = invitePayload is { Length: > 0 } ? DeserializeBytes<CSODOTALobbyInvite>(invitePayload) : null;
        var inviteMember = invite?.Members.FirstOrDefault();

        var ok = response.Handled
            && created?.GroupId > 0
            && created.SteamId == inviteeSteamId
            && !created.UserOffline
            && queued.Message != null
            && inviteCache?.OwnerSoid?.Type == 4
            && inviteCache.OwnerSoid.Id == created.GroupId
            && inviteType != null
            && inviteType.TypeId == 2011
            && inviteCache.ServiceId == 0
            && inviteCache.SyncVersion == 0
            && invite?.GroupId == created.GroupId
            && invite.SenderId == context.SteamId
            && invite.SenderName == context.PersonaName
            && invite.InviteGid > 0
            && inviteMember?.SteamId == context.SteamId
            && inviteMember.Name == context.PersonaName;

        write(
            $"lobby invite flow -> handled={response.Handled}, queued={queued.Message != null}, " +
            $"replyGroup={created?.GroupId}, ownerType={inviteCache?.OwnerSoid?.Type}, ownerId={inviteCache?.OwnerSoid?.Id}, " +
            $"type={inviteType?.TypeId}, sender={invite?.SenderId}, member={inviteMember?.SteamId}:{inviteMember?.Name}, ok={ok}");
        return ok;
    }

    private static bool ExpectGameServerWelcomeFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext serverContext,
        Action<string> write)
    {
        var response = plugin.Exchange(
            serverContext,
            RequestFor(
                serverContext,
                4007,
                Serialize(new CMsgClientHello { Version = 6863 }),
                gameServer: true));
        var welcome = response.Messages.Count == 1 && response.Messages[0].MessageType == 4005
            ? Deserialize<CMsgClientWelcome>(response.Messages[0].PayloadBase64)
            : null;
        var ok = response.Handled
            && response.Messages.Count == 1
            && response.Messages[0].TargetJobId == null
            && response.Messages[0].Protobuf
            && welcome?.Version == 6860
            && welcome.GcSocacheFileVersion == 20;
        write(
            $"game server welcome flow -> handled={response.Handled}, messages={response.Messages.Count}, " +
            $"version={welcome?.Version}, gcSocache={welcome?.GcSocacheFileVersion}, ok={ok}");
        return ok;
    }

    private static IEnumerable<int> ScanProtoFieldNumbers(byte[] data)
    {
        var fields = new List<int>();
        var i = 0;
        ulong ReadVarint()
        {
            ulong value = 0;
            var shift = 0;
            while (i < data.Length)
            {
                var b = data[i++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return value;
        }

        while (i < data.Length)
        {
            var tag = ReadVarint();
            fields.Add((int)(tag >> 3));
            switch ((int)(tag & 7))
            {
                case 0: ReadVarint(); break;
                case 1: i += 8; break;
                case 2:
                    var length = (int)ReadVarint();
                    i += length;
                    break;
                case 5: i += 4; break;
                default: return fields;
            }
        }
        return fields;
    }

    private static bool ExpectChatFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        GameCoordinatorContext friendContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        var joinResponse = plugin.Exchange(context, Request(7009));
        var joinOk = joinResponse.Handled
            && joinResponse.Messages.Count == 1
            && joinResponse.Messages[0].MessageType == 7010;
        if (!joinOk)
        {
            write($"chat flow -> join handled={joinResponse.Handled}, messages={joinResponse.Messages.Count}, ok=False");
            return false;
        }

        var join = Deserialize<CMsgDOTAJoinChatChannelResponse>(joinResponse.Messages[0].PayloadBase64);
        var channelId = join.ChannelId;
        joinOk = channelId != 0
            && join.Response == 0
            && join.Members.Count == 1
            && join.Members[0].SteamId == context.SteamId
            && join.Members[0].ChannelUserId == join.ChannelUserId;

        var listResponse = plugin.Exchange(context, Request(7060));
        var listBody = listResponse.Messages.Count == 0
            ? null
            : Deserialize<CMsgDOTARequestChatChannelListResponse>(listResponse.Messages[0].PayloadBase64);
        var listOk = listResponse.Handled
            && listResponse.Messages.Count == 1
            && listResponse.Messages[0].MessageType == 7061
            && listBody?.Channels.Any(channel =>
                channel.ChannelName == join.ChannelName
                && channel.ChannelType == join.ChannelType
                && channel.NumMembers == 1) == true;

        // Non-regional channels list every member in the join response and notify the others (7013).
        var lobbyChatName = "lobby_selfcheck";
        var lobbyJoin1 = plugin.Exchange(
            context,
            Request(7009, Serialize(new CMsgDOTAJoinChatChannel { ChannelName = lobbyChatName, ChannelType = DOTAChatChannelTypet.DOTAChannelTypeLobby })));
        queuedMessages.Clear();
        var lobbyJoin2 = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7009,
                Serialize(new CMsgDOTAJoinChatChannel { ChannelName = lobbyChatName, ChannelType = DOTAChatChannelTypet.DOTAChannelTypeLobby })));
        var lobbyJoin2Message = lobbyJoin2.Messages.FirstOrDefault(message => message.MessageType == 7010);
        var lobbyJoin2Body = lobbyJoin2Message == null
            ? null
            : Deserialize<CMsgDOTAJoinChatChannelResponse>(lobbyJoin2Message.PayloadBase64);
        var lobbyJoinOtherJoined = queuedMessages.Any(message =>
            message.SteamId == context.SteamId && message.Message.MessageType == 7013);
        var lobbyJoinOk = lobbyJoin1.Handled
            && lobbyJoin2Body?.Members.Count == 2
            && lobbyJoin2Body.Members.Any(member => member.SteamId == context.SteamId)
            && lobbyJoin2Body.Members.Any(member => member.SteamId == friendContext.SteamId)
            && lobbyJoinOtherJoined;
        if (lobbyJoin2Body != null)
        {
            plugin.Exchange(friendContext, RequestFor(friendContext, 7272, Serialize(new CMsgDOTALeaveChatChannel { ChannelId = lobbyJoin2Body.ChannelId })));
            plugin.Exchange(context, Request(7272, Serialize(new CMsgDOTALeaveChatChannel { ChannelId = lobbyJoin2Body.ChannelId })));
        }
        joinOk &= lobbyJoinOk;
        write($"chat flow -> nonRegionalJoinMembers={lobbyJoin2Body?.Members.Count}, otherJoined={lobbyJoinOtherJoined}, ok={lobbyJoinOk}");

        var chatBody = Serialize(new CMsgDOTAChatMessage { ChannelId = channelId, Text = "hello" });
        var friendChannelJoin = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7009,
                Serialize(new CMsgDOTAJoinChatChannel { ChannelName = join.ChannelName, ChannelType = join.ChannelType })));
        var friendChannelJoinBody = friendChannelJoin.Messages
            .Where(message => message.MessageType == 7010)
            .Select(message => Deserialize<CMsgDOTAJoinChatChannelResponse>(message.PayloadBase64))
            .FirstOrDefault();
        queuedMessages.Clear();
        var chatResponse = plugin.Exchange(context, Request(7273, chatBody));
        var chatOk = chatResponse.Handled
            && chatResponse.Messages.Count == 0;

        // The recipient must get a plain-text message: no share/flag fields present (proto2 has-bits).
        var deliveredChat = queuedMessages.FirstOrDefault(message =>
            message.SteamId == friendContext.SteamId && message.Message.MessageType == 7273);
        var deliveredChatBody = deliveredChat.Message == null
            ? null
            : Deserialize<CMsgDOTAChatMessage>(deliveredChat.Message.PayloadBase64);
        var forbiddenTags = new HashSet<int> { 6, 13, 15, 17, 18, 19, 20, 22, 23 };
        var rawTagsOk = deliveredChat.Message != null
            && !ScanProtoFieldNumbers(Convert.FromBase64String(deliveredChat.Message.PayloadBase64)).Any(forbiddenTags.Contains);
        var chatPlainText = friendChannelJoinBody != null
            && deliveredChatBody != null
            && deliveredChatBody.Text == "hello"
            && deliveredChatBody.AccountId == context.AccountId
            && deliveredChatBody.PersonaName == context.PersonaName
            && deliveredChatBody.ChannelId == friendChannelJoinBody.ChannelId
            && !deliveredChatBody.ShouldSerializeShareProfileAccountId()
            && !deliveredChatBody.ShouldSerializeSharePartyId()
            && !deliveredChatBody.ShouldSerializeShareLobbyId()
            && !deliveredChatBody.ShouldSerializeChatFlags()
            && rawTagsOk;
        write($"chat flow -> chatType plainText={chatPlainText}");
        chatOk &= chatPlainText;

        var leaveResponse = plugin.Exchange(context, Request(7272, Serialize(new CMsgDOTALeaveChatChannel { ChannelId = channelId })));
        var leftMessage = leaveResponse.Messages.FirstOrDefault(message => message.MessageType == 7014);
        var leftBody = leftMessage == null ? null : Deserialize<CMsgDOTAOtherLeftChatChannel>(leftMessage.PayloadBase64);
        var leaveOk = leaveResponse.Handled
            && leaveResponse.Messages.Count == 1
            && leftBody?.SteamId == context.SteamId
            && leftBody.ChannelUserId == join.ChannelUserId;

        var afterLeaveResponse = plugin.Exchange(context, Request(7273, chatBody));
        var afterLeaveOk = afterLeaveResponse.Handled && afterLeaveResponse.Messages.Count == 0;

        queuedMessages.Clear();
        var privateInvite = plugin.Exchange(
            context,
            Request(8084, Serialize(new CMsgClientToGCPrivateChatInvite
            {
                PrivateChatChannelName = "private_selfcheck",
                InvitedAccountId = friendContext.AccountId
            })));
        var privateInviteReply = privateInvite.Messages.FirstOrDefault(message => message.MessageType == 8091);
        var privateInviteQueued = queuedMessages.FirstOrDefault(message =>
            message.SteamId == friendContext.SteamId && message.Message.MessageType == 8091);
        var privateInviteLocal = privateInviteReply == null
            ? null
            : Deserialize<CMsgGCToClientPrivateChatResponse>(privateInviteReply.PayloadBase64);
        var privateInviteRemote = privateInviteQueued.Message == null
            ? null
            : Deserialize<CMsgGCToClientPrivateChatResponse>(privateInviteQueued.Message.PayloadBase64);
        var privateInviteOk = privateInvite.Handled
            && privateInviteLocal?.result == CMsgGCToClientPrivateChatResponse.Result.Success
            && privateInviteLocal.PrivateChatChannelName == "private_selfcheck"
            && privateInviteLocal.Username == friendContext.PersonaName
            && privateInviteRemote?.result == CMsgGCToClientPrivateChatResponse.Result.Success
            && privateInviteRemote.PrivateChatChannelName == "private_selfcheck"
            && privateInviteRemote.Username == context.PersonaName;

        var privateJoin = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7009,
                Serialize(new CMsgDOTAJoinChatChannel
                {
                    ChannelName = "private_selfcheck",
                    ChannelType = DOTAChatChannelTypet.DOTAChannelTypeWhisper
                })));
        var privateJoinResponse = privateJoin.Messages.FirstOrDefault(message => message.MessageType == 7010);
        var privateJoinBody = privateJoinResponse == null
            ? null
            : Deserialize<CMsgDOTAJoinChatChannelResponse>(privateJoinResponse.PayloadBase64);
        queuedMessages.Clear();
        var privateMessage = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7273,
                Serialize(new CMsgDOTAChatMessage { ChannelId = privateJoinBody?.ChannelId ?? 0UL, Text = "privado" })));
        var deliveredPrivate = queuedMessages.FirstOrDefault(message =>
            message.SteamId == context.SteamId && message.Message.MessageType == 7273);
        var deliveredPrivateBody = deliveredPrivate.Message == null
            ? null
            : Deserialize<CMsgDOTAChatMessage>(deliveredPrivate.Message.PayloadBase64);
        var privateMessageOk = privateJoinBody?.ChannelId > 0
            && privateMessage.Handled
            && privateMessage.Messages.Count == 0
            && deliveredPrivateBody?.Text == "privado"
            && deliveredPrivateBody.PersonaName == friendContext.PersonaName
            && deliveredPrivateBody.AccountId == friendContext.AccountId;

        // Each private channel takes the next id of the module counter: the first two channels are reachable by two distinct ids and a third id does not exist yet.
        plugin.Exchange(
            context,
            Request(8084, Serialize(new CMsgClientToGCPrivateChatInvite
            {
                PrivateChatChannelName = "private_selfcheck_two",
                InvitedAccountId = friendContext.AccountId
            })));
        uint DeliveredPrivateChannelId(uint privateChannelId)
        {
            queuedMessages.Clear();
            plugin.Exchange(context, Request(7273, Serialize(new CMsgDOTAChatMessage { PrivateChatChannelId = privateChannelId, Text = "ids" })));
            var delivered = queuedMessages.FirstOrDefault(message => message.SteamId == friendContext.SteamId && message.Message.MessageType == 7273);
            return delivered.Message == null ? 0U : Deserialize<CMsgDOTAChatMessage>(delivered.Message.PayloadBase64).PrivateChatChannelId;
        }

        var privateIdsOk = DeliveredPrivateChannelId(900000) == 900000
            && DeliveredPrivateChannelId(900001) == 900001
            && DeliveredPrivateChannelId(900002) == 0;

        var ok = joinOk && listOk && chatOk && leaveOk && afterLeaveOk && privateInviteOk && privateMessageOk && privateIdsOk;
        write(
            $"chat flow -> join={joinOk}, list={listOk}, noSelfEcho={chatOk}, leave={leaveOk}, afterLeave={afterLeaveOk}, " +
            $"privateInvite={privateInviteOk}, privateMessage={privateMessageOk}, privateIds={privateIdsOk}, ok={ok}");
        return ok;
    }

    private static bool ExpectLobbyDiscoveryFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext friendContext,
        Action<string> write)
    {
        var response = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7042,
                Serialize(new CMsgPracticeLobbyList
                {
                    Region = 0,
                    GameMode = DOTAGameMode.DotaGamemodeNone
                })));
        var listMessage = response.Messages.FirstOrDefault(message => message.MessageType == 7043);
        var list = listMessage == null ? null : Deserialize<CMsgPracticeLobbyListResponse>(listMessage.PayloadBase64);
        var lobby = list?.Lobbies.FirstOrDefault();
        var ok = response.Handled
            && listMessage != null
            && list?.Lobbies.Count > 0
            && lobby?.Name == "Sala 1"
            && lobby.LeaderAccountId == 15892202
            && lobby.Id > 9007199254740991UL
            && lobby.Players == 1
            && lobby.ServerRegion == 0
            && !lobby.RequiresPassKey;
        write(
            $"lobby discovery flow -> handled={response.Handled}, lobbies={list?.Lobbies.Count}, " +
            $"leader={lobby?.LeaderAccountId}, name={lobby?.Name}, ok={ok}");
        return ok;
    }

    private static bool ExpectLobbyJoinFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext leaderContext,
        GameCoordinatorContext friendContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        var listResponse = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7042,
                Serialize(new CMsgPracticeLobbyList
                {
                    Region = 0,
                    GameMode = DOTAGameMode.DotaGamemodeNone
                })));
        var listMessage = listResponse.Messages.FirstOrDefault(message => message.MessageType == 7043);
        var list = listMessage == null ? null : Deserialize<CMsgPracticeLobbyListResponse>(listMessage.PayloadBase64);
        var entry = list?.Lobbies.FirstOrDefault(lobby => lobby.LeaderAccountId == leaderContext.AccountId);
        queuedMessages.Clear();

        var response = plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7044,
                Serialize(new CMsgPracticeLobbyJoin
                {
                    LobbyId = entry?.Id ?? 0UL,
                    ClientVersion = 6856,
                    PassKey = string.Empty
                })));
        var subscribedMessage = response.Messages.FirstOrDefault(message => message.MessageType == 24);
        var joinResponseMessage = response.Messages.FirstOrDefault(message => message.MessageType == 7113);
        var subscribed = subscribedMessage == null ? null : Deserialize<CMsgSOCacheSubscribed>(subscribedMessage.PayloadBase64);
        var joinResponse = joinResponseMessage == null ? null : Deserialize<CMsgPracticeLobbyJoinResponse>(joinResponseMessage.PayloadBase64);
        var subscribeTypes = subscribed?.Objects.Select(item => item.TypeId).ToArray() ?? Array.Empty<int>();
        var lobbyPayload = subscribed?.Objects.FirstOrDefault(item => item.TypeId == 2004)?.ObjectDatas.FirstOrDefault();
        var lobby = lobbyPayload is { Length: > 0 } ? DeserializeBytes<CSODOTALobby>(lobbyPayload) : null;
        var leaderUpdateMessage = queuedMessages.FirstOrDefault(message => message.SteamId == leaderContext.SteamId && message.Message.MessageType == 26);
        var leaderUpdate = leaderUpdateMessage.Message == null ? null : Deserialize<CMsgSOMultipleObjects>(leaderUpdateMessage.Message.PayloadBase64);
        var ok = listResponse.Handled
            && entry != null
            && response.Handled
            && response.Messages.Count == 2
            && response.Messages[0].MessageType == 24
            && response.Messages[1].MessageType == 7113
            && subscribed?.OwnerSoid?.Type == 3
            && subscribed.OwnerSoid.Id == entry.Id
            && subscribeTypes.SequenceEqual([2004, 2013, 2014, 2015, 2016])
            && joinResponse?.Result == DOTAJoinLobbyResult.DotaJoinResultSuccess
            && IsFullLobbyUpdate(leaderUpdate, 2)
            && lobby?.AllMembers.Count == 2
            && lobby.AllMembers.Any(member => member.Id == leaderContext.SteamId)
            && lobby.AllMembers.Any(member => member.Id == friendContext.SteamId)
            && leaderUpdateMessage.Message != null;
        write(
            $"lobby join flow -> handled={response.Handled}, messages={response.Messages.Count}, " +
            $"subscribeTypes=[{string.Join(",", subscribeTypes)}], " +
            $"leaderUpdateTypes=[{string.Join(",", leaderUpdate?.ObjectsModifieds.Select(item => item.TypeId) ?? Array.Empty<int>())}], " +
            $"members={lobby?.AllMembers.Count}, leaderUpdate={leaderUpdateMessage.Message != null}, result={joinResponse?.Result}, ok={ok}");
        // The friend takes a slot: a player left in the pool is dropped when the game is launched.
        plugin.Exchange(
            friendContext,
            RequestFor(
                friendContext,
                7047,
                Serialize(new CMsgPracticeLobbySetTeamSlot { Team = DotaGcTeam.DotaGcTeamBadGuys, Slot = 1 })));
        return ok;
    }

    // The leader created the lobby, so it holds all five lobby objects and the real GC resends the whole set on
    // every update. They index each other by member: updating only 2004 after a join leaves the others one
    // member short and the game reads out of range.
    private static bool IsFullLobbyUpdate(CMsgSOMultipleObjects? update, int? expectedMembers = null)
    {
        if (update == null || update.ObjectsModifieds.Count != 5)
        {
            return false;
        }

        if (!update.ObjectsModifieds.Select(item => item.TypeId).SequenceEqual([2013, 2016, 2004, 2015, 2014]))
        {
            return false;
        }

        byte[]? Payload(int typeId) => update.ObjectsModifieds.First(item => item.TypeId == typeId).ObjectData;
        var lobby = DeserializeBytes<CSODOTALobby>(Payload(2004) ?? Array.Empty<byte>());
        var staticLobby = DeserializeBytes<CSODOTAStaticLobby>(Payload(2014) ?? Array.Empty<byte>());
        var serverLobby = DeserializeBytes<CSODOTAServerLobby>(Payload(2015) ?? Array.Empty<byte>());
        var serverStatic = DeserializeBytes<CSODOTAServerStaticLobby>(Payload(2016) ?? Array.Empty<byte>());
        var members = expectedMembers ?? lobby.AllMembers.Count;
        return members > 0
            && lobby.AllMembers.Count == members
            && staticLobby.AllMembers.Count == members
            && serverLobby.AllMembers.Count == members
            && serverStatic.AllMembers.Count == members;
    }

    private static bool ExpectApplyTeamFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        GameCoordinatorContext friendContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(7142, Serialize(new CMsgApplyTeamToPracticeLobby { TeamId = 7733573 })));
        var result = response.Messages.FirstOrDefault(message => message.MessageType == 2579) is { } resultMessage
            ? Deserialize<CMsgGenericResult>(resultMessage.PayloadBase64)
            : null;
        var updateMessage = response.Messages.FirstOrDefault(message => message.MessageType == 26);
        var update = updateMessage == null ? null : Deserialize<CMsgSOMultipleObjects>(updateMessage.PayloadBase64);
        var ok = response.Handled
            && response.Messages.Count == 2
            && response.Messages[0].MessageType == 26
            && response.Messages[1].MessageType == 2579
            && IsFullLobbyUpdate(update)
            && result?.Eresult == 1;
        write(
            $"apply team flow -> handled={response.Handled}, messages={response.Messages.Count}, queued={queuedMessages.Count}, " +
            $"updateTypes=[{string.Join(",", update?.ObjectsModifieds.Select(item => item.TypeId) ?? Array.Empty<int>())}], result={result?.Eresult}, ok={ok}");
        return ok;
    }

    /// <summary>
    /// Team logos are uint64 handles (ISteamRemoteStorage UGC handles) that can exceed 2^63: they must survive create and edit unchanged through the script
    /// runtime (bigint), the team store (JSON) and the CMsgDOTATeamInfo the client reads back.
    /// </summary>
    private static bool ExpectTeamLogoRoundTrip(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        string contentRoot,
        Action<string> write)
    {
        const ulong createLogo = 12063802382830578945UL, createBase = 70000000000000001UL, createBanner = ulong.MaxValue - 1;
        const ulong editLogo = 18446744073709551557UL, editBase = 9007199254740993UL, editBanner = 9223372036854775809UL;
        var dataRoot = Path.Combine(Path.GetTempPath(), "skynet-gc-selfcheck-teams", Guid.NewGuid().ToString("N"));
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Data:Root"] = dataRoot })
            .Build();
        var db = new SKYNET_server.Services.DotaDB(new SelfCheckEnvironment(contentRoot), configuration);

        var previous = (
            DotaGcRuntimeServices.TeamJsonProvider, DotaGcRuntimeServices.TeamsForAccountJsonProvider, DotaGcRuntimeServices.NextTeamIdProvider,
            DotaGcRuntimeServices.TeamUpsertSink, DotaGcRuntimeServices.TeamMemberUpsertSink, DotaGcRuntimeServices.TeamNameAvailableProvider,
            DotaGcRuntimeServices.TeamTagAvailableProvider);
        try
        {
            DotaGcRuntimeServices.TeamJsonProvider = id => db.GetTeam(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            DotaGcRuntimeServices.TeamsForAccountJsonProvider = id => db.GetTeamsForAccount(id);
            DotaGcRuntimeServices.NextTeamIdProvider = () => db.NextTeamId();
            DotaGcRuntimeServices.TeamUpsertSink = (id, name, tag, json) => db.UpsertTeam(id, name, tag, json);
            DotaGcRuntimeServices.TeamMemberUpsertSink = (id, account, role) => db.AddTeamMember(id, account, role);
            DotaGcRuntimeServices.TeamNameAvailableProvider = (name, except) => db.IsTeamNameAvailable(name, except);
            DotaGcRuntimeServices.TeamTagAvailableProvider = (tag, except) => db.IsTeamTagAvailable(tag, except);

            CMsgDOTATeamInfo? Mine()
            {
                var info = plugin.Exchange(context, Request(8137));
                var message = info.Messages.FirstOrDefault(m => m.MessageType == 8136);
                return message == null ? null : Deserialize<CMsgDOTATeamsInfo>(message.PayloadBase64).Teams.FirstOrDefault();
            }

            var created = plugin.Exchange(context, Request(7115, Serialize(new CMsgDOTACreateTeam
            {
                Name = "LogoTeam", Tag = "LGT", Logo = createLogo, BaseLogo = createBase, BannerLogo = createBanner
            })));
            var createMessage = created.Messages.FirstOrDefault(m => m.MessageType == 7116);
            var createResponse = createMessage == null ? null : Deserialize<CMsgDOTACreateTeamResponse>(createMessage.PayloadBase64);
            var afterCreate = Mine();
            var createdOk = createResponse?.result == CMsgDOTACreateTeamResponse.Result.Success
                && afterCreate?.UgcLogo == createLogo && afterCreate.UgcBaseLogo == createBase && afterCreate.UgcBannerLogo == createBanner;

            var edited = plugin.Exchange(context, Request(7166, Serialize(new CMsgDOTAEditTeamDetails
            {
                TeamId = createResponse?.TeamId ?? 0, Name = "LogoTeam", Tag = "LGT", Logo = editLogo, BaseLogo = editBase, BannerLogo = editBanner
            })));
            var afterEdit = Mine();
            var editedOk = edited.Handled
                && afterEdit?.UgcLogo == editLogo && afterEdit.UgcBaseLogo == editBase && afterEdit.UgcBannerLogo == editBanner;

            var ok = createdOk && editedOk;
            write(
                $"team logo round trip -> create={createResponse?.result} logos={afterCreate?.UgcLogo}/{afterCreate?.UgcBaseLogo}/{afterCreate?.UgcBannerLogo} " +
                $"edit logos={afterEdit?.UgcLogo}/{afterEdit?.UgcBaseLogo}/{afterEdit?.UgcBannerLogo}, ok={ok}");
            return ok;
        }
        finally
        {
            (DotaGcRuntimeServices.TeamJsonProvider, DotaGcRuntimeServices.TeamsForAccountJsonProvider, DotaGcRuntimeServices.NextTeamIdProvider,
                DotaGcRuntimeServices.TeamUpsertSink, DotaGcRuntimeServices.TeamMemberUpsertSink, DotaGcRuntimeServices.TeamNameAvailableProvider,
                DotaGcRuntimeServices.TeamTagAvailableProvider) = previous;
            try { Directory.Delete(dataRoot, recursive: true); } catch { /* best effort */ }
        }
    }

    private static bool ExpectLaunchFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        GameCoordinatorContext friendContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        const ulong sourceJobId = 62;
        var response = plugin.Exchange(
            context,
            Request(7041, Serialize(new CMsgPracticeLobbyLaunch { ClientVersion = 6856 }), sourceJobId: sourceJobId));
        var resultMessage = response.Messages.FirstOrDefault(message => message.MessageType == 2579);
        var result = resultMessage == null
            ? null
            : Deserialize<CMsgGenericResult>(resultMessage.PayloadBase64);
        var updateMessage = response.Messages.FirstOrDefault(message => message.MessageType == 26);
        var update = updateMessage == null ? null : Deserialize<CMsgSOMultipleObjects>(updateMessage.PayloadBase64);
        var ok = response.Handled
            && response.Messages.Count == 2
            && response.Messages[0].MessageType == 26
            && response.Messages[1].MessageType == 2579
            && IsFullLobbyUpdate(update)
            && result?.Eresult == 1
            && resultMessage?.TargetJobId == sourceJobId;
        write(
            $"launch flow -> handled={response.Handled}, messages={response.Messages.Count}, queued={queuedMessages.Count}, " +
            $"updateTypes=[{string.Join(",", update?.ObjectsModifieds.Select(item => item.TypeId) ?? Array.Empty<int>())}], result={result?.Eresult}, ok={ok}");
        return ok;
    }

    private static bool ExpectDedicatedAttachFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext leaderContext,
        GameCoordinatorContext friendContext,
        GameCoordinatorContext serverContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        queuedMessages.Clear();

        var info = new CMsgGameServerInfo
        {
            ServerPublicIpAddr = IpToUInt32(97, 120, 234, 36),
            ServerPrivateIpAddr = IpToUInt32(192, 168, 212, 252),
            ServerPort = 27015,
            ServerTvPort = 37025
        };
        var infoResponse = plugin.Exchange(serverContext, RequestFor(serverContext, 4508, Serialize(info), gameServer: true));
        var availableResponse = plugin.Exchange(serverContext, RequestFor(serverContext, 4506, gameServer: true));
        var lobby = LastDirectLobby(infoResponse.Messages.Concat(availableResponse.Messages))
            ?? LastQueuedClientLobby(queuedMessages);
        var realtimeStatsMessage = availableResponse.Messages.FirstOrDefault(message => message.MessageType == 8042);
        var realtimeStats = realtimeStatsMessage == null
            ? null
            : Deserialize<CMsgGCToServerRealtimeStatsStartStop>(realtimeStatsMessage.PayloadBase64);
        CSODOTALobby? LobbyFor(ulong steamId)
        {
            foreach (var queued in Enumerable.Reverse(queuedMessages))
            {
                if (queued.SteamId != steamId || queued.Message.MessageType != 26)
                {
                    continue;
                }

                var update = Deserialize<CMsgSOMultipleObjects>(queued.Message.PayloadBase64);
                var lobbyObject = update.ObjectsModifieds.FirstOrDefault(item => item.TypeId == 2004);
                if (lobbyObject != null)
                {
                    return DeserializeBytes<CSODOTALobby>(lobbyObject.ObjectData);
                }
            }

            return null;
        }

        var leaderLobby = LobbyFor(leaderContext.SteamId);
        var friendLobby = LobbyFor(friendContext.SteamId);
        var serverItems = ServerEconItems(infoResponse.Messages, queuedMessages, serverContext.SteamId);
        var serverOwnerCaches = ServerOwnerGameCaches(infoResponse.Messages, queuedMessages, serverContext.SteamId);
        var serverHeroItem = serverItems.FirstOrDefault(item => item.DefIndex == 1001);
        var serverGlobalItem = serverItems.FirstOrDefault(item => item.DefIndex == 1003);
        var radiant = lobby?.TeamDetails.Count > 0 ? lobby.TeamDetails[0] : null;
        var ok = infoResponse.Handled
            && availableResponse.Handled
            && realtimeStats?.Delayed == true
            // One owner cache and two items (hero + global) for each player in the lobby: the leader and the friend.
            && serverOwnerCaches.Length == 2
            && serverOwnerCaches[0].ServiceId == 0
            && (serverOwnerCaches[0].ServiceLists?.Contains(1u) ?? false)
            // 4 baseline items + the leader's head item equipped before the server was registered.
            && serverItems.Length == 5
            && serverItems.Any(item => item.DefIndex == 1002 && item.EquippedStates.Count == 1 && item.EquippedStates[0].NewClass == 1 && item.EquippedStates[0].NewSlot == 4)
            && serverHeroItem != null
            && serverHeroItem.EquippedStates.Count == 1
            && serverHeroItem.EquippedStates[0].NewClass == 1
            && serverHeroItem.EquippedStates[0].NewSlot == 3
            && serverGlobalItem != null
            && serverGlobalItem.EquippedStates.Count == 1
            && serverGlobalItem.EquippedStates[0].NewClass == 1000
            && serverGlobalItem.EquippedStates[0].NewSlot == 14
            && lobby != null
            && lobby.state == CSODOTALobby.State.Run
            && lobby.ServerId == serverContext.SteamId
            && lobby.Connect == "97.120.234.36:27015 192.168.212.252:27015"
            // The host (leader) keeps the local view; every other player gets lan=false / server_region=1, like the
            // original GC, so that it connects to the address in Connect.
            && leaderLobby != null && leaderLobby.Lan && leaderLobby.ServerRegion == 0
            && friendLobby != null && !friendLobby.Lan && friendLobby.ServerRegion == 1
            && friendLobby.Connect == leaderLobby.Connect && friendLobby.ServerId == leaderLobby.ServerId
            && lobby.GameStartTime > 0
            && radiant?.TeamId == 7733573
            && !radiant.TeamComplete;
        write(
            $"dedicated attach flow -> infoHandled={infoResponse.Handled}, availableHandled={availableResponse.Handled}, " +
            $"queued={queuedMessages.Count}, state={lobby?.state}, connect={lobby?.Connect}, " +
            $"leaderMembers={leaderLobby?.AllMembers.Count}, leaderLan={leaderLobby?.Lan}/{leaderLobby?.ServerRegion}, friendLan={friendLobby?.Lan}/{friendLobby?.ServerRegion}, " +
            $"recipients=[{string.Join(",", queuedMessages.Select(q => $"{q.SteamId}:{q.Message.MessageType}"))}] leader={leaderContext.SteamId} friend={friendContext.SteamId}, " +
            $"serverOwnerCaches={serverOwnerCaches.Length}, serverItems={serverItems.Length}, " +
            $"heroClass={serverHeroItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"heroSlot={serverHeroItem?.EquippedStates.FirstOrDefault()?.NewSlot}, " +
            $"globalClass={serverGlobalItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"globalSlot={serverGlobalItem?.EquippedStates.FirstOrDefault()?.NewSlot}, " +
            $"realtimeDelayed={realtimeStats?.Delayed}, ok={ok}");
        return ok;
    }

    // An equip while the lobby has no server yet must not reach any server queue; the item has to
    // be in the initial per-player send of GameServerInfo (asserted in ExpectDedicatedAttachFlow).
    private static bool ExpectEquipBeforeServerFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        ulong serverSteamId,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        queuedMessages.Clear();
        var equip = new CMsgClientToGCEquipItems();
        equip.Equips.Add(new CMsgAdjustItemEquippedState
        {
            ItemId = BuildDotaItemInstanceId(context.SteamId, 1002),
            NewClass = 1,
            NewSlot = 4,
            StyleIndex = 0
        });

        var response = plugin.Exchange(context, Request(2569, Serialize(equip)));
        var toServer = queuedMessages.Count(item => item.SteamId == serverSteamId);
        var ok = response.Handled
            && response.Messages.Any(message => message.MessageType == 26)
            && response.Messages.Any(message => message.MessageType == 2570)
            && toServer == 0;
        write($"equip before server flow -> handled={response.Handled}, queuedToServer={toServer}, ok={ok}");
        return ok;
    }

    private static bool ExpectEquipVisibleCatalogItemFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        ulong serverSteamId,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        const ulong sourceJobId = 63;
        queuedMessages.Clear();

        var equip = new CMsgClientToGCEquipItems();
        equip.Equips.Add(new CMsgAdjustItemEquippedState
        {
            ItemId = BuildDotaItemInstanceId(context.SteamId, 1002),
            NewClass = 1,
            NewSlot = 4,
            StyleIndex = 0
        });

        var response = plugin.Exchange(context, Request(2569, Serialize(equip), sourceJobId: sourceJobId));
        var updateMessage = response.Messages.FirstOrDefault(message => message.MessageType == 26);
        var replyMessage = response.Messages.FirstOrDefault(message => message.MessageType == 2570);
        var update = updateMessage == null
            ? null
            : Deserialize<CMsgSOMultipleObjects>(updateMessage.PayloadBase64);
        var updatedItem = update?.ObjectsModifieds
            .Where(item => item.TypeId == 1)
            .Select(item => DeserializeBytes<CSOEconItem>(item.ObjectData))
            .FirstOrDefault(item => item.DefIndex == 1002);
        var reply = replyMessage == null
            ? null
            : Deserialize<CMsgClientToGCEquipItemsResponse>(replyMessage.PayloadBase64);
        var serverItem = ServerSingleEconItems(queuedMessages, serverSteamId)
            .FirstOrDefault(item => item.DefIndex == 1002);
        var expectedAccountId = AccountIdFromSteamId(context.SteamId);
        var toServer = queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message).ToList();
        var serverFinal = toServer.LastOrDefault();
        var serverFinalUpdate = serverFinal?.MessageType == 26
            ? Deserialize<CMsgSOMultipleObjects>(serverFinal.PayloadBase64)
            : null;
        var serverFinalItem = serverFinalUpdate?.ObjectsModifieds
            .Where(item => item.TypeId == 1)
            .Select(item => DeserializeBytes<CSOEconItem>(item.ObjectData))
            .FirstOrDefault(item => item.DefIndex == 1002);
        var clientTypes = response.Messages.Select(message => message.MessageType).ToArray();
        var ok = response.Handled
            // The client sees what the real GC sends: create (21) of the equipped item, the two 26 and the 2570 last.
            && clientTypes.SequenceEqual(new uint[] { 21, 26, 26, 2570 })
            // The dedicated server gets the single create (21) AND the closing 26 with the changed items.
            && toServer.Any(message => message.MessageType == 21)
            && toServer.Count(message => message.MessageType == 26) == 1
            && serverFinalUpdate?.OwnerSoid?.Id == context.SteamId
            && serverFinalUpdate.ServiceId == 1
            && serverFinalItem != null
            && serverFinalItem.EquippedStates.Count == 1
            && serverFinalItem.EquippedStates[0].NewClass == 1
            && serverFinalItem.EquippedStates[0].NewSlot == 4
            && updateMessage?.TargetJobId == null
            && replyMessage?.TargetJobId == sourceJobId
            && update?.OwnerSoid?.Id == context.SteamId
            && update.ServiceId == 1
            && updatedItem != null
            && updatedItem.AccountId == expectedAccountId
            && updatedItem.EquippedStates.Count == 1
            && updatedItem.EquippedStates[0].NewClass == 1
            && updatedItem.EquippedStates[0].NewSlot == 4
            && serverItem != null
            && serverItem.EquippedStates.Count == 1
            && serverItem.EquippedStates[0].NewClass == 1
            && serverItem.EquippedStates[0].NewSlot == 4
            && reply?.SoCacheVersionId > 4242;

        write(
            $"equip visible catalog item flow -> handled={response.Handled}, " +
            $"clientDef={updatedItem?.DefIndex}, clientClass={updatedItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"clientSlot={updatedItem?.EquippedStates.FirstOrDefault()?.NewSlot}, accountId={updatedItem?.AccountId}, " +
            $"serverDef={serverItem?.DefIndex}, serverClass={serverItem?.EquippedStates.FirstOrDefault()?.NewClass}, " +
            $"serverSlot={serverItem?.EquippedStates.FirstOrDefault()?.NewSlot}, version={reply?.SoCacheVersionId}, ok={ok}");
        return ok;
    }

    // Equipping item 1001 into the slot held by 1002 takes the slot from 1002: like the real GC, the client gets
    // a destroy (23) for the old holder and a create (21) for the new one, then two 26 (equipped items; all changed items,
    // the old holder coming back unequipped), then the 2570. The dedicated server gets 23, 21 and one 26.
    private static bool ExpectEquipSwapSequenceFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        ulong serverSteamId,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        queuedMessages.Clear();
        var equip = new CMsgClientToGCEquipItems();
        equip.Equips.Add(new CMsgAdjustItemEquippedState
        {
            ItemId = BuildDotaItemInstanceId(context.SteamId, 1001),
            NewClass = 1,
            NewSlot = 4,
            StyleIndex = 0
        });

        var response = plugin.Exchange(context, Request(2569, Serialize(equip)));
        var types = response.Messages.Select(message => message.MessageType).ToArray();
        CSOEconItem[] Econ26(ApiGCMessage message) => Deserialize<CMsgSOMultipleObjects>(message.PayloadBase64).ObjectsModifieds
            .Select(item => DeserializeBytes<CSOEconItem>(item.ObjectData)).ToArray();
        var destroy = response.Messages.FirstOrDefault(message => message.MessageType == 23);
        var destroyed = destroy == null ? null : DeserializeBytes<CSOEconItem>(Deserialize<CMsgSOSingleObject>(destroy.PayloadBase64).ObjectData);
        var created = response.Messages.Where(message => message.MessageType == 21)
            .Select(message => DeserializeBytes<CSOEconItem>(Deserialize<CMsgSOSingleObject>(message.PayloadBase64).ObjectData)).ToArray();
        var updates = response.Messages.Where(message => message.MessageType == 26).Select(Econ26).ToArray();
        var toServer = queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message.MessageType).ToArray();
        var ok = response.Handled
            && types.Length == 5 && types[^1] == 2570 && types.Count(t => t == 26) == 2 && types.Take(2).OrderBy(t => t).SequenceEqual(new uint[] { 21, 23 })
            && destroyed?.Id == BuildDotaItemInstanceId(context.SteamId, 1002)
            && created.Length == 1 && created[0].DefIndex == 1001 && created[0].EquippedStates.Count == 1 && created[0].EquippedStates[0].NewSlot == 4
            && updates.Length == 2
            && updates[0].Length == 1 && updates[0][0].DefIndex == 1001
            && updates[1].Length == 2 && updates[1].Any(item => item.DefIndex == 1002 && item.EquippedStates.Count == 0)
            && updates[1].Any(item => item.DefIndex == 1001 && item.EquippedStates.Count == 1)
            && toServer.Contains(23u) && toServer.Contains(21u) && toServer.Count(t => t == 26) == 1;
        write($"equip swap sequence flow -> client=[{string.Join(",", types)}], server=[{string.Join(",", toServer)}], ok={ok}");
        return ok;
    }

    // Recipients of an equip: every client gets its own sequence; the lobby's dedicated server gets the changes of each player
    // under that player's owner; a client without a lobby (local game, its own server) gets only its own sequence and nothing
    // is queued for any server.
    private static bool ExpectEquipRecipientsFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext leader,
        GameCoordinatorContext friend,
        ulong serverSteamId,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        CMsgClientToGCEquipItems EquipRequest(ulong steamId)
        {
            var request = new CMsgClientToGCEquipItems();
            request.Equips.Add(new CMsgAdjustItemEquippedState { ItemId = BuildDotaItemInstanceId(steamId, 1002), NewClass = 1, NewSlot = 4, StyleIndex = 0 });
            return request;
        }

        // two clients in one lobby with a server: the friend's change reaches the server under the friend's owner
        queuedMessages.Clear();
        var friendResponse = plugin.Exchange(friend, Request(2569, Serialize(EquipRequest(friend.SteamId))));
        var friendTypes = friendResponse.Messages.Select(message => message.MessageType).ToArray();
        var serverMessages = queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message).ToList();
        var friendFinal = serverMessages.LastOrDefault(message => message.MessageType == 26);
        var friendOwner = friendFinal == null ? 0UL : Deserialize<CMsgSOMultipleObjects>(friendFinal.PayloadBase64).OwnerSoid?.Id ?? 0UL;
        var singles = serverMessages.Where(message => message.MessageType == 21)
            .Select(message => Deserialize<CMsgSOSingleObject>(message.PayloadBase64).OwnerSoid?.Id ?? 0UL).ToArray();
        var twoClients = friendResponse.Handled
            && friendTypes.Contains(2570u) && friendTypes.Count(t => t == 26) == 2
            && friendOwner == friend.SteamId
            && singles.Length > 0 && singles.All(id => id == friend.SteamId)
            && queuedMessages.All(item => item.SteamId == serverSteamId);

        // no lobby (local game): a stranger with no lobby, plus a server info that finds no lobby
        var local = new GameCoordinatorContext { AppId = DotaAppId, SteamId = 76561197960299998UL, AccountId = 15899998, PersonaName = "GcScriptLocal", ClientIp = "192.168.212.250" };
        var localServer = new GameCoordinatorContext { AppId = DotaAppId, SteamId = 85568397966950860UL, AccountId = 0, PersonaName = "GcScriptLocalServer", ClientIp = "192.168.212.250" };
        queuedMessages.Clear();
        var info = plugin.Exchange(localServer, RequestFor(localServer, 4508, Serialize(new CMsgGameServerInfo { ServerPort = 27016 }), gameServer: true));
        var localResponse = plugin.Exchange(local, Request(2569, Serialize(EquipRequest(local.SteamId))));
        var localTypes = localResponse.Messages.Select(message => message.MessageType).ToArray();
        var localOk = info.Handled && info.Messages.Count == 0
            && localResponse.Handled && localTypes.SequenceEqual(new uint[] { 21, 26, 26, 2570 })
            && queuedMessages.Count == 0;

        var ok = twoClients && localOk;
        write($"equip recipients flow -> friend=[{string.Join(",", friendTypes)}], friendServer=[{string.Join(",", serverMessages.Select(m => m.MessageType))}], " +
              $"local=[{string.Join(",", localTypes)}], localQueued={queuedMessages.Count}, twoClients={twoClients}, local={localOk}, ok={ok}");
        return ok;
    }

    private const uint StyledDefIndex = 1004;
    private const uint StyleUnlockAttributeDefIndex = 400;

    // Style support for an item like Phantom Assassin's arcana 7247: three styles, 1 and 2 gem-gated.
    private static bool ExpectItemStyleFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        Action<string> write)
    {
        var itemId = BuildDotaItemInstanceId(context.SteamId, StyledDefIndex);
        CSOEconItem? SubscribedItem()
        {
            var welcomeMessage = plugin.Exchange(context, Request(4006)).Messages.FirstOrDefault(message => message.MessageType == 4004);
            var welcome = welcomeMessage == null ? null : Deserialize<CMsgClientWelcome>(welcomeMessage.PayloadBase64);
            return welcome?.OutofdateSubscribedCaches.FirstOrDefault(cache => cache.ServiceId == 1)
                ?.Objects.FirstOrDefault(item => item.TypeId == 1)
                ?.ObjectDatas.Select(DeserializeBytes<CSOEconItem>)
                .FirstOrDefault(item => item.DefIndex == StyledDefIndex);
        }

        uint MaskOf(CSOEconItem? item) => item == null
            ? uint.MaxValue
            : item.Attributes.Where(attribute => attribute.DefIndex == StyleUnlockAttributeDefIndex)
                .Select(attribute => BitConverter.ToUInt32(attribute.ValueBytes, 0))
                .DefaultIfEmpty(uint.MaxValue)
                .First();

        uint SetStyleResult(uint style)
        {
            var request = new CMsgClientToGCSetItemStyle { ItemId = itemId, StyleIndex = style };
            var reply = plugin.Exchange(context, Request(2577, Serialize(request))).Messages.FirstOrDefault(message => message.MessageType == 2578);
            return reply == null ? uint.MaxValue : (uint)Deserialize<CMsgClientToGCSetItemStyleResponse>(reply.PayloadBase64).Response;
        }

        uint UnlockResult(uint style)
        {
            var request = new CMsgClientToGCUnlockItemStyle { ItemToUnlock = itemId, StyleIndex = style };
            var reply = plugin.Exchange(context, Request(2571, Serialize(request))).Messages.FirstOrDefault(message => message.MessageType == 2572);
            return reply == null ? uint.MaxValue : (uint)Deserialize<CMsgClientToGCUnlockItemStyleResponse>(reply.PayloadBase64).Response;
        }

        void Equip(uint heroId, uint slotId, uint style) => plugin.Exchange(context, Request(2569, Serialize(
            new CMsgClientToGCEquipItems
            {
                Equips =
                {
                    new CMsgAdjustItemEquippedState { ItemId = itemId, NewClass = heroId, NewSlot = slotId, StyleIndex = style }
                }
            })));

        var initial = SubscribedItem();
        var initialMask = MaskOf(initial);

        // SetItemStyle on an unequipped item persists and is returned by a fresh subscribe.
        var setUnequipped = SetStyleResult(1);
        var afterUnequippedSet = SubscribedItem();

        // Equip with 255 keeps the stored style.
        Equip(2, 5, 255);
        var afterKeepEquip = SubscribedItem();

        // Equip with an explicit style replaces it; the same item on a second hero reports one style.
        Equip(2, 5, 2);
        Equip(3, 5, 255);
        var afterTwoHeroes = SubscribedItem();
        var setStyle = SetStyleResult(2);
        var afterSetStyle = SubscribedItem();

        // A style that does not exist for the item fails and changes nothing.
        var setMissing = SetStyleResult(7);
        var afterMissing = SubscribedItem();

        // UnlockItemStyle ORs the bit into the stored mask, selects the style and keeps the static mask.
        var unlock = UnlockResult(1);
        var unlockMissing = UnlockResult(9);
        var afterUnlock = SubscribedItem();

        var ok = initial != null
            && initialMask == 6
            && initial.Style == 0
            && setUnequipped == 0
            && afterUnequippedSet?.Style == 1
            && afterUnequippedSet.EquippedStates.Count == 0
            && afterKeepEquip?.Style == 1
            && afterKeepEquip.EquippedStates.Count == 1
            && afterTwoHeroes?.Style == 2
            && afterTwoHeroes.EquippedStates.Count == 2
            && setStyle == 0
            && afterSetStyle?.Style == 2
            && setMissing == 1
            && afterMissing?.Style == 2
            && unlock == 0
            && unlockMissing != 0
            && afterUnlock?.Style == 1
            && MaskOf(afterUnlock) == 6
            && MaskOf(afterMissing) == 6;
        write(
            $"item style flow -> initialMask={initialMask}, unequippedSet={setUnequipped}/{afterUnequippedSet?.Style}, " +
            $"keepEquip={afterKeepEquip?.Style}, twoHeroes={afterTwoHeroes?.Style}/{afterTwoHeroes?.EquippedStates.Count}, " +
            $"setStyle={setStyle}/{afterSetStyle?.Style}, missing={setMissing}/{afterMissing?.Style}, " +
            $"unlock={unlock}/{unlockMissing}/{afterUnlock?.Style}/{MaskOf(afterUnlock)}, ok={ok}");
        return ok;
    }

    // Conduct is the maximum for everyone by default; reports and abandons are only counted. Computing it from
    // them is an opt-in store setting (GameCoordinator:Dota:ComputeConductFromReports).
    private static bool ExpectConductDefaultsAndOptIn(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext freshContext,
        GameCoordinatorContext penalizedContext,
        GameCoordinatorContext serverContext,
        string dbPath,
        Func<uint, DotaStatsAccountIdentity?> resolveIdentity,
        Action<string> write)
    {
        CMsgPlayerConductScorecard? Scorecard(GameCoordinatorContext who)
        {
            var response = plugin.Exchange(who, RequestFor(who, 8095, Serialize(new CMsgPlayerConductScorecardRequest())));
            var reply = response.Messages.FirstOrDefault(message => message.MessageType == 8096);
            return reply == null ? null : Deserialize<CMsgPlayerConductScorecard>(reply.PayloadBase64);
        }

        bool IsMax(CMsgPlayerConductScorecard? card) =>
            card != null && card.RawBehaviorScore == 10000 && card.OldRawBehaviorScore == 10000 && card.BehaviorRating == 0 && card.Reasons == 0;

        var fresh = Scorecard(freshContext);
        var store = DotaGcRuntimeServices.StatsStore!;
        store.EnsureProfile(penalizedContext.SteamId, penalizedContext.AccountId, penalizedContext.PersonaName);
        for (var i = 0; i < 3; i++)
        {
            store.SaveReport(freshContext.SteamId, freshContext.AccountId, penalizedContext.AccountId, 1, 1, "conduct check");
        }

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            connection.Open();
            var columns = new List<(string Name, string Type)>();
            using (var info = connection.CreateCommand())
            {
                info.CommandText = "SELECT name, type FROM pragma_table_info('match_players') WHERE \"notnull\" = 1 AND dflt_value IS NULL";
                using var reader = info.ExecuteReader();
                while (reader.Read())
                {
                    columns.Add((reader.GetString(0), reader.GetString(1)));
                }
            }

            for (var match = 1; match <= 2; match++)
            {
                using var insert = connection.CreateCommand();
                var values = columns.Select(column => column.Name switch
                {
                    "match_id" => (900000 + match).ToString(),
                    "account_id" => penalizedContext.AccountId.ToString(),
                    "leaver_status" => "1",
                    _ => column.Type.Equals("TEXT", StringComparison.OrdinalIgnoreCase) ? "''" : "0"
                });
                insert.CommandText = $"INSERT INTO match_players ({string.Join(", ", columns.Select(c => c.Name))}) VALUES ({string.Join(", ", values)})";
                insert.ExecuteNonQuery();
            }
        }

        var penalized = Scorecard(penalizedContext);
        var counted = penalized != null && penalized.ReportsCount == 3 && penalized.MatchesAbandoned == 2;

        var batchResponse = plugin.Exchange(
            serverContext,
            RequestFor(
                serverContext,
                7450,
                Serialize(new CMsgServerToGCRequestBatchPlayerResources { AccountIds = new[] { penalizedContext.AccountId, freshContext.AccountId } }),
                gameServer: true));
        var batchReply = batchResponse.Messages.FirstOrDefault(message => message.MessageType == 7451);
        var batch = batchReply == null ? null : Deserialize<CMsgServerToGCRequestBatchPlayerResourcesResponse>(batchReply.PayloadBase64);
        var batchMax = batch != null && batch.Results.Count == 2 && batch.Results.All(resource => !resource.LowPriority && resource.BehaviorScore == 10000 && resource.CommScore == 10000 &&
            resource.BehaviorLevel == (int)DOTABehaviorLevelt.DotaBehaviorLevelCoaching && resource.CommLevel == (int)DOTACommLevelt.DotaCommLevelAlliedAbility);

        var computed = new DotaStatsStore(dbPath, resolveIdentity) { ComputeConductFromReports = true }.GetConduct(penalizedContext.AccountId);
        var freshComputed = new DotaStatsStore(dbPath, resolveIdentity) { ComputeConductFromReports = true }.GetConduct(freshContext.AccountId);
        var optIn = computed.RawBehaviorScore == 10000 - 3 * 500 - 2 * 1000 && computed.BehaviorRating == 1 && freshComputed.RawBehaviorScore == 10000;

        var ok = IsMax(fresh) && counted && IsMax(penalized) && batchMax && optIn;
        write(
            $"conduct -> fresh max={IsMax(fresh)}, recorded reports/abandons counted={counted} and still max={IsMax(penalized)}, " +
            $"batch resources max={batchMax}, opt-in computed={computed.RawBehaviorScore}/rating {computed.BehaviorRating}, ok={ok}");
        return ok;
    }

    private static bool ExpectProfileCardAndUpdateFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        Action<string> write)
    {
        var backgroundItemId = BuildDotaItemInstanceId(context.SteamId, 1003);
        var update = new CMsgProfileUpdate
        {
            BackgroundItemId = backgroundItemId,
            FeaturedHeroIds = new[] { 1 }
        };
        var updateResponse = plugin.Exchange(context, Request(8270, Serialize(update), sourceJobId: 8270));
        var updateReply = updateResponse.Messages.FirstOrDefault(message => message.MessageType == 8271);
        var updateBody = updateReply == null
            ? null
            : Deserialize<CMsgProfileUpdateResponse>(updateReply.PayloadBase64);

        var profileResponse = plugin.Exchange(
            context,
            Request(8268, Serialize(new CMsgProfileRequest { AccountId = context.AccountId }), sourceJobId: 8268));
        var profileReply = profileResponse.Messages.FirstOrDefault(message => message.MessageType == 8269);
        var profile = profileReply == null
            ? null
            : Deserialize<CMsgProfileResponse>(profileReply.PayloadBase64);

        var cardResponse = plugin.Exchange(
            context,
            Request(7534, Serialize(new CMsgClientToGCGetProfileCard { AccountId = context.AccountId }), sourceJobId: 7534));
        var cardReply = cardResponse.Messages.FirstOrDefault(message => message.MessageType == 7535);
        var card = cardReply == null
            ? null
            : Deserialize<CMsgDOTAProfileCard>(cardReply.PayloadBase64);

        var featuredHero = profile?.FeaturedHeroes.FirstOrDefault(hero => hero.HeroId == 1);
        var featuredItem = featuredHero?.EquippedEconItems.FirstOrDefault(item => item.DefIndex == 1001);
        var ok = updateResponse.Handled
            && updateReply?.TargetJobId == 8270
            && updateBody?.result == CMsgProfileUpdateResponse.Result.Success
            && profileResponse.Handled
            && profileReply?.TargetJobId == 8268
            && profile?.Result == CMsgProfileResponse.EResponse.keSuccess
            && profile.BackgroundItem?.DefIndex == 1003
            && featuredHero?.ManuallySet == true
            && featuredItem != null
            && featuredItem.EquippedStates.Count == 1
            && featuredItem.EquippedStates[0].NewClass == 1
            && cardResponse.Handled
            && cardReply?.TargetJobId == 7534
            && card?.AccountId == context.AccountId
            && card.BadgePoints == 110;

        write(
            $"profile legacy flow -> update={updateResponse.Handled}, backgroundDef={profile?.BackgroundItem?.DefIndex}, " +
            $"featuredHero={featuredHero?.HeroId}, featuredItem={featuredItem?.DefIndex}, " +
            $"badgePoints={card?.BadgePoints}, ok={ok}");
        return ok;
    }

    private static bool ExpectConnectedPlayersFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext clientContext,
        GameCoordinatorContext serverContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        queuedMessages.Clear();

        var players = new CMsgConnectedPlayers
        {
            GameState = DOTAGameState.DotaGamerulesStateHeroSelection,
            send_reason = CMsgConnectedPlayers.SendReason.GameState
        };
        players.ConnectedPlayers.Add(new CMsgConnectedPlayers.Player
        {
            SteamId = clientContext.SteamId,
            HeroId = 0
        });

        var response = plugin.Exchange(serverContext, RequestFor(serverContext, 7034, Serialize(players), gameServer: true));
        var lobby = LastDirectLobby(response.Messages) ?? LastQueuedClientLobby(queuedMessages);
        var member = lobby?.AllMembers.FirstOrDefault(player => player.Id == clientContext.SteamId);
        var ok = response.Handled
            && lobby != null
            && lobby.state == CSODOTALobby.State.Run
            && lobby.GameState == DOTAGameState.DotaGamerulesStateHeroSelection
            && member != null
            && member.LeaverStatus == DOTALeaverStatust.DotaLeaverNone;
        write(
            $"connected players flow -> handled={response.Handled}, queued={queuedMessages.Count}, " +
            $"state={lobby?.state}, gameState={lobby?.GameState}, leaver={member?.LeaverStatus}, ok={ok}");
        return ok;
    }

    // A proto int64 field decodes to the BigInt carrier because the generated TypeScript contract types it bigint
    // (a bigint-typed field compares === with a bigint literal; an Int64 number carrier would not).
    private static bool ExpectProtoInt64IsBigInt(string contentRoot, Action<string> write)
    {
        var codec = new GameCoordinatorProtoCodec();
        codec.ConfigureApp(
            GameCoordinatorAppCatalog.LoadApp(DotaAppId, Path.Combine(contentRoot, "GC", "570")),
            typeof(GameCoordinatorScriptPlugin).Assembly);

        var ok = true;
        var expected = new (long Value, System.Numerics.BigInteger Big)[]
        {
            (5L, 5),
            (-5L, -5),
            (9007199254740993L, System.Numerics.BigInteger.Parse("9007199254740993"))
        };
        foreach (var (value, big) in expected)
        {
            var payload = Serialize(new CMsgDOTALeagueNodeGroup.TeamStanding { Score = value });
            var decoded = codec.Decode(DotaAppId, "CMsgDOTALeagueNodeGroup+TeamStanding", payload) as TsObjectValue;
            var score = decoded?.Value.GetField("score") as TsBigIntValue;
            var itemOk = score != null && score.Value == big;
            write($"proto int64 score {value} -> bigint carrier={score != null}, value={score?.Value}, ok={itemOk}");
            ok &= itemOk;
        }

        return ok;
    }

    // A uint32 the script host hands over as a wrapped Int32 fills a proto uint64 field zero-extended;
    // every other negative number for an unsigned field is still rejected.
    private static bool ExpectUInt64FieldFromUInt32(string contentRoot, Action<string> write)
    {
        var codec = new GameCoordinatorProtoCodec();
        codec.ConfigureApp(
            GameCoordinatorAppCatalog.LoadApp(DotaAppId, Path.Combine(contentRoot, "GC", "570")),
            typeof(GameCoordinatorScriptPlugin).Assembly);

        byte[] Encode(TsValue value)
        {
            var obj = new TsObject("CMsgClientPingData");
            obj.SetField("regionPingFailedBitmask", value);
            return codec.Encode(DotaAppId, "CMsgClientPingData", new TsObjectValue(obj));
        }

        var ok = true;
        var accepted = new (string Name, TsValue Value, ulong Expected)[]
        {
            ("Int32 -1", TsValue.FromInt32(-1), 0xFFFFFFFFUL),
            ("Int32 0", TsValue.FromInt32(0), 0UL),
            ("Int32 1", TsValue.FromInt32(1), 1UL),
            ("Int32 int.MinValue", TsValue.FromInt32(int.MinValue), 0x80000000UL),
            ("Int32 int.MaxValue", TsValue.FromInt32(int.MaxValue), 0x7FFFFFFFUL),
            ("Int64 2^32-1", TsValue.FromInt64(0xFFFFFFFFL), 0xFFFFFFFFUL),
            ("BigInt 2^64-1", TsValue.FromBigInt(ulong.MaxValue), ulong.MaxValue)
        };
        foreach (var (name, value, expected) in accepted)
        {
            ulong? actual = null;
            try
            {
                actual = Deserialize<CMsgClientPingData>(Convert.ToBase64String(Encode(value))).RegionPingFailedBitmask;
            }
            catch (Exception ex)
            {
                write($"uint64 field {name}: {ex.GetType().Name}");
            }

            var itemOk = actual == expected;
            write($"uint64 field {name} -> {actual:X}, expected={expected:X}, ok={itemOk}");
            ok &= itemOk;
        }

        var rejected = new (string Name, TsValue Value)[]
        {
            ("Int64 -1", TsValue.FromInt64(-1)),
            ("BigInt -1", TsValue.FromBigInt(-1)),
            ("BigInt -2^31", TsValue.FromBigInt(int.MinValue))
        };
        foreach (var (name, value) in rejected)
        {
            var threw = false;
            try
            {
                Encode(value);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            write($"uint64 field {name} -> rejected={threw}, ok={threw}");
            ok &= threw;
        }

        return ok;
    }

    // Party member ping bitmask: client request -> party store -> script bridge -> TypeScript -> CSODOTAParty encode.
    private static bool ExpectPartyPingBitmaskFlow(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        GameCoordinatorContext friendContext,
        List<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        Action<string> write)
    {
        var previousStore = DotaGcRuntimeServices.PartyStore;
        var ok = true;
        try
        {
            foreach (var bitmask in new ulong[] { 0xFFFFFFFFUL, 0UL, 1UL, 0x80000000UL, 0x7FFFFFFFUL })
            {
                var dbPath = Path.Combine(Path.GetTempPath(), "skynet-gc-selfcheck", Guid.NewGuid().ToString("N"), "party.db");
                DotaGcRuntimeServices.PartyStore = new DotaPartyStore(dbPath, accountId =>
                    accountId == context.AccountId
                        ? new DotaStatsAccountIdentity(context.AccountId, context.SteamId, context.PersonaName)
                        : accountId == friendContext.AccountId
                            ? new DotaStatsAccountIdentity(friendContext.AccountId, friendContext.SteamId, friendContext.PersonaName)
                            : null);
                queuedMessages.Clear();

                var invite = new CMsgInviteToParty
                {
                    SteamId = friendContext.SteamId,
                    PingData = new CMsgClientPingData { RegionPingFailedBitmask = bitmask }
                };
                invite.PingData.RegionCodes = new uint[] { 1, 2 };
                invite.PingData.RegionPings = new uint[] { 30, 40 };
                var response = plugin.Exchange(context, RequestFor(context, 4501, Serialize(invite)));
                var cache = response.Messages
                    .Where(message => message.MessageType == 24)
                    .Select(message => Deserialize<CMsgSOCacheSubscribed>(message.PayloadBase64))
                    .FirstOrDefault(item => item.Objects.Any(entry => entry.TypeId == 2003));
                var partyPayload = cache?.Objects.FirstOrDefault(item => item.TypeId == 2003)?.ObjectDatas.FirstOrDefault();
                var party = partyPayload is { Length: > 0 } ? DeserializeBytes<CSODOTAParty>(partyPayload) : null;
                var actual = party?.Members.FirstOrDefault()?.RegionPingFailedBitmask;
                var itemOk = response.Handled && actual == bitmask;
                write($"party ping bitmask {bitmask:X} -> handled={response.Handled}, encoded={actual:X}, ok={itemOk}");
                ok &= itemOk;
            }
        }
        finally
        {
            DotaGcRuntimeServices.PartyStore = previousStore;
        }

        return ok;
    }

    private static bool ExpectUnhandled(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        uint requestType,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(requestType));
        var ok = !response.Handled && response.Messages.Count == 0;
        write($"{requestType} -> handled={response.Handled}, messages={response.Messages.Count}, ok={ok}");
        return ok;
    }

    private static bool ExpectSocialMatchDetails(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        ulong matchId,
        Action<string> write)
    {
        var response = plugin.Exchange(context, Request(7095, Serialize(new CMsgGCMatchDetailsRequest { MatchId = matchId })));
        var details = response.Messages.Count == 1 && response.Messages[0].MessageType == 7096
            ? Deserialize<CMsgGCMatchDetailsResponse>(response.Messages[0].PayloadBase64)
            : null;
        var ok = response.Handled
            && details != null
            && details.Result == 1
            && details.Match != null
            && details.Match.MatchId == matchId
            && details.Match.Players.Count == 1
            && details.Match.Players[0].AccountId == context.AccountId;
        write(
            $"social match details -> handled={response.Handled}, result={details?.Result}, " +
            $"match={details?.Match?.MatchId}, players={details?.Match?.Players.Count}, " +
            $"account={details?.Match?.Players.FirstOrDefault()?.AccountId}, ok={ok}");
        return ok;
    }

    private static bool ExpectSocialMatchPostComment(
        GameCoordinatorScriptPlugin plugin,
        GameCoordinatorContext context,
        ulong matchId,
        Action<string> write)
    {
        var request = new CMsgClientToGCSocialFeedPostCommentRequest
        {
            EventId = matchId,
            Comment = "self-check social match comment"
        };
        var response = plugin.Exchange(context, Request(8016, Serialize(request)));
        var result = response.Messages.Count == 1 && response.Messages[0].MessageType == 8017
            ? Deserialize<CMsgGCToClientSocialFeedPostCommentResponse>(response.Messages[0].PayloadBase64)
            : null;
        var comments = DotaGcRuntimeServices.StatsStore?.GetSocialMatchComments(matchId) ?? Array.Empty<DotaStatsComment>();
        var ok = response.Handled
            && result != null
            && result.Success
            && comments.Any(comment =>
                comment.AccountId == context.AccountId &&
                comment.Comment == "self-check social match comment");
        write($"social match post comment -> handled={response.Handled}, persisted={comments.Count}, ok={ok}");
        return ok;
    }

    private static void SeedSocialMatchData(DotaStatsStore store, GameCoordinatorContext context)
    {
        var match = new DotaStatsMatch
        {
            MatchId = 90000000000042UL,
            OwnerSteamId = context.SteamId,
            ServerSteamId = 85568392920047069UL,
            StartTime = (uint)DateTimeOffset.UtcNow.AddMinutes(-40).ToUnixTimeSeconds(),
            Duration = 1800,
            GameMode = 22,
            LobbyType = 7,
            GoodGuysWin = true,
            MatchFlags = 0,
            RadiantScore = 42,
            DireScore = 31,
            Cluster = 227,
            FirstBloodTime = 82
        };
        match.Players.Add(new DotaStatsMatchPlayer
        {
            MatchId = match.MatchId,
            AccountId = context.AccountId,
            SteamId = context.SteamId,
            PersonaName = context.PersonaName,
            Team = 0,
            PlayerSlot = 0,
            HeroId = 1,
            Kills = 10,
            Deaths = 2,
            Assists = 14,
            Winner = true,
            GoodGuys = true,
            Gold = 1200,
            GoldSpent = 17500,
            Gpm = 560,
            Xpm = 720,
            LastHits = 210,
            Denies = 12,
            HeroDamage = 26000,
            TowerDamage = 4200,
            HeroHealing = 0,
            Level = 24,
            NetWorth = 21000,
            Items = new List<uint> { 50, 63, 116, 147, 160, 168 },
            StartTime = match.StartTime,
            Duration = match.Duration,
            GameMode = match.GameMode,
            LobbyType = match.LobbyType,
            GoodGuysWin = match.GoodGuysWin,
            MatchFlags = match.MatchFlags,
            RadiantScore = match.RadiantScore,
            DireScore = match.DireScore,
            Cluster = match.Cluster,
            FirstBloodTime = match.FirstBloodTime
        });
        store.RecordMatch(match);
    }

    private static byte[] PracticeLobbyCreateBody()
    {
        return Serialize(new CMsgPracticeLobbyCreate
        {
            ClientVersion = 6856,
            PassKey = string.Empty,
            LobbyDetails = new CMsgPracticeLobbySetDetails
            {
                LobbyId = 0,
                GameName = "Sala 1",
                ServerRegion = 0,
                GameMode = 1,
                CmPick = DotaCmPick.DotaCmRandom,
                BotDifficultyRadiant = DOTABotDifficulty.BotDifficultyHard,
                BotDifficultyDire = DOTABotDifficulty.BotDifficultyHard,
                AllowSpectating = true,
                PassKey = string.Empty,
                Leagueid = 0,
                PenaltyLevelRadiant = 0,
                PenaltyLevelDire = 0,
                SeriesType = 0,
                RadiantSeriesWins = 0,
                DireSeriesWins = 0,
                Allchat = false,
                DotaTvDelay = LobbyDotaTVDelay.LobbyDotaTV10,
                Lan = true,
                Visibility = DOTALobbyVisibility.DOTALobbyVisibilityPublic,
                PauseSetting = LobbyDotaPauseSetting.LobbyDotaPauseSettingUnlimited
            }
        });
    }

    private static ApiGCExchangeRequest Request(uint messageType, ulong? sourceJobId = null)
    {
        return new ApiGCExchangeRequest
        {
            AppId = DotaAppId,
            MessageType = messageType,
            BodyBase64 = string.Empty,
            SteamId = TestSteamId,
            GameServer = false,
            SourceJobId = sourceJobId
        };
    }

    private static ApiGCExchangeRequest Request(uint messageType, byte[] body, ulong? sourceJobId = null)
    {
        var request = Request(messageType, sourceJobId);
        request.BodyBase64 = Convert.ToBase64String(body);
        return request;
    }

    private static ApiGCExchangeRequest RequestFor(
        GameCoordinatorContext context,
        uint messageType,
        bool gameServer = false,
        ulong? sourceJobId = null)
    {
        return new ApiGCExchangeRequest
        {
            AppId = context.AppId,
            MessageType = messageType,
            BodyBase64 = string.Empty,
            SteamId = context.SteamId,
            GameServer = gameServer,
            SourceJobId = sourceJobId
        };
    }

    private static ApiGCExchangeRequest RequestFor(
        GameCoordinatorContext context,
        uint messageType,
        byte[] body,
        bool gameServer = false,
        ulong? sourceJobId = null)
    {
        var request = RequestFor(context, messageType, gameServer, sourceJobId);
        request.BodyBase64 = Convert.ToBase64String(body);
        return request;
    }

    private static CSODOTALobby? LastQueuedClientLobby(List<(ulong SteamId, ApiGCMessage Message)> queuedMessages)
    {
        for (var i = queuedMessages.Count - 1; i >= 0; i--)
        {
            var message = queuedMessages[i].Message;
            if (message.MessageType != 26)
            {
                continue;
            }

            var update = Deserialize<CMsgSOMultipleObjects>(message.PayloadBase64);
            var lobbyPayload = update.ObjectsModifieds.FirstOrDefault(item => item.TypeId == 2004)?.ObjectData;
            if (lobbyPayload is { Length: > 0 })
            {
                return DeserializeBytes<CSODOTALobby>(lobbyPayload);
            }
        }

        return null;
    }

    private static CSODOTALobby? LastDirectLobby(IEnumerable<ApiGCMessage> messages)
    {
        foreach (var message in messages.Reverse())
        {
            if (message.MessageType == 26)
            {
                var update = Deserialize<CMsgSOMultipleObjects>(message.PayloadBase64);
                var lobbyPayload = update.ObjectsModifieds.FirstOrDefault(item => item.TypeId == 2004)?.ObjectData;
                if (lobbyPayload is { Length: > 0 })
                {
                    return DeserializeBytes<CSODOTALobby>(lobbyPayload);
                }
            }

            if (message.MessageType == 24)
            {
                var subscribed = Deserialize<CMsgSOCacheSubscribed>(message.PayloadBase64);
                var lobbyPayload = subscribed.Objects.FirstOrDefault(item => item.TypeId == 2004)?.ObjectDatas.FirstOrDefault();
                if (lobbyPayload is { Length: > 0 })
                {
                    return DeserializeBytes<CSODOTALobby>(lobbyPayload);
                }
            }

            if (message.MessageType == 21)
            {
                var single = Deserialize<CMsgSOSingleObject>(message.PayloadBase64);
                if (single.TypeId == 2004 && single.ObjectData is { Length: > 0 })
                {
                    return DeserializeBytes<CSODOTALobby>(single.ObjectData);
                }
            }
        }

        return null;
    }

    private static CSOEconItem[] ServerEconItems(
        IEnumerable<ApiGCMessage> directMessages,
        IEnumerable<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        ulong serverSteamId)
    {
        var messages = directMessages
            .Concat(queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message))
            .Where(message => message.MessageType == 24);
        var result = new List<CSOEconItem>();
        foreach (var message in messages)
        {
            var cache = Deserialize<CMsgSOCacheSubscribed>(message.PayloadBase64);
            if (cache.ServiceId != 1)
            {
                continue;
            }

            var itemType = cache.Objects.FirstOrDefault(item => item.TypeId == 1);
            if (itemType == null)
            {
                continue;
            }

            foreach (var payload in itemType.ObjectDatas)
            {
                result.Add(DeserializeBytes<CSOEconItem>(payload));
            }
        }

        return result.ToArray();
    }

    private static CMsgSOCacheSubscribed[] ServerOwnerGameCaches(
        IEnumerable<ApiGCMessage> directMessages,
        IEnumerable<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        ulong serverSteamId)
    {
        return directMessages
            .Concat(queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message))
            .Where(message => message.MessageType == 24)
            .Select(message => Deserialize<CMsgSOCacheSubscribed>(message.PayloadBase64))
            .Where(cache => cache.ServiceId == 0 && cache.OwnerSoid?.Type == 1 && cache.OwnerSoid.Id != serverSteamId)
            .ToArray();
    }

    private static CSOEconItem[] ServerSingleEconItems(
        IEnumerable<(ulong SteamId, ApiGCMessage Message)> queuedMessages,
        ulong serverSteamId)
    {
        var result = new List<CSOEconItem>();
        foreach (var message in queuedMessages.Where(item => item.SteamId == serverSteamId).Select(item => item.Message))
        {
            if (message.MessageType != 21)
            {
                continue;
            }

            var single = Deserialize<CMsgSOSingleObject>(message.PayloadBase64);
            if (single.ServiceId != 1 || single.TypeId != 1 || single.ObjectData.Length == 0)
            {
                continue;
            }

            result.Add(DeserializeBytes<CSOEconItem>(single.ObjectData));
        }

        return result.ToArray();
    }

    private sealed class SelfCheckInventoryFixture
    {
        private const uint UnequipSlot = 65535;
        private ulong _version = 4242;
        private readonly ApiDotaItem _itemA = new()
        {
            DefIndex = 1001,
            Name = "Self-check equipped item",
            Slot = "weapon",
            QualityId = 6,
            HeroIds = new List<uint> { 1 },
            HeroNames = new List<string> { "npc_dota_hero_antimage" }
        };
        private readonly ApiDotaItem _itemB = new()
        {
            DefIndex = 1002,
            Name = "Self-check visible inventory item",
            Slot = "head",
            QualityId = 6,
            HeroIds = new List<uint> { 1 },
            HeroNames = new List<string> { "npc_dota_hero_antimage" }
        };
        private readonly ApiDotaItem _globalItem = new()
        {
            DefIndex = 1003,
            Name = "Self-check global terrain",
            Slot = "terrain",
            QualityId = 6
        };
        private readonly ApiDotaItem _styledItem = new()
        {
            DefIndex = StyledDefIndex,
            Name = "Self-check styled arcana",
            Slot = "weapon",
            QualityId = 6,
            HeroIds = new List<uint> { 2, 3 },
            HeroNames = new List<string> { "npc_dota_hero_axe", "npc_dota_hero_bane" },
            StyleCount = 3,
            UnlockableStylesMask = 6
        };
        private readonly Dictionary<ulong, List<ApiDotaEquipment>> _equipment = new();
        private readonly Dictionary<ulong, List<ApiDotaItemStyle>> _itemStyles = new();

        private List<ApiDotaItemStyle> GetItemStyles(ulong steamId)
        {
            if (!_itemStyles.TryGetValue(steamId, out var styles))
            {
                styles = new List<ApiDotaItemStyle>();
                _itemStyles[steamId] = styles;
            }

            return styles;
        }

        public ApiDotaItemStyle? SetItemStyle(ulong steamId, ulong itemId, uint style) =>
            ChangeItemStyle(steamId, itemId, style, DotaItemStyleRules.Select);

        public ApiDotaItemStyle? UnlockItemStyle(ulong steamId, ulong itemId, uint style) =>
            ChangeItemStyle(steamId, itemId, style, DotaItemStyleRules.Unlock);

        private ApiDotaItemStyle? ChangeItemStyle(
            ulong steamId,
            ulong itemId,
            uint style,
            Func<ApiDotaItem, List<ApiDotaItemStyle>, ulong, uint, ApiDotaItemStyle?> change)
        {
            var item = ItemForDefIndex(ResolveDefIndex(steamId, itemId));
            var result = item == null ? null : change(item, GetItemStyles(steamId), steamId, style);
            if (result != null)
            {
                _version++;
            }

            return result;
        }

        public ApiDotaRuntimeInventory GetInventory(ulong steamId)
        {
            return new ApiDotaRuntimeInventory
            {
                SteamId = steamId,
                Version = _version,
                Items = new List<ApiDotaItem> { CloneItem(_itemA), CloneItem(_itemB), CloneItem(_globalItem), CloneItem(_styledItem) },
                OwnedItems = new List<ApiDotaItem> { CloneItem(_itemA), CloneItem(_globalItem) },
                Equipment = GetEquipment(steamId).Select(CloneEquipment).ToList(),
                ItemStyles = GetItemStyles(steamId).Select(DotaItemStyleRules.Clone).ToList()
            };
        }

        public List<ApiDotaEquipment> EquipItem(ulong steamId, ulong itemId, uint heroId, uint slotId, uint style)
        {
            var defIndex = ResolveDefIndex(steamId, itemId);
            if (defIndex == 0 && itemId != 0)
            {
                return new List<ApiDotaEquipment>();
            }

            var equipment = GetEquipment(steamId);
            var isUnequip = slotId == UnequipSlot;
            var removed = equipment
                .Where(existing =>
                    (isUnequip && defIndex != 0 && existing.HeroId == heroId && existing.DefIndex == defIndex) ||
                    (!isUnequip && existing.HeroId == heroId && existing.SlotId == slotId) ||
                    (!isUnequip && defIndex != 0 && existing.HeroId == heroId && existing.DefIndex == defIndex))
                .Select(CloneEquipment)
                .ToList();
            equipment.RemoveAll(existing =>
                (isUnequip && defIndex != 0 && existing.HeroId == heroId && existing.DefIndex == defIndex) ||
                (!isUnequip && existing.HeroId == heroId && existing.SlotId == slotId) ||
                (!isUnequip && defIndex != 0 && existing.HeroId == heroId && existing.DefIndex == defIndex));

            if (defIndex == 0 || isUnequip)
            {
                if (removed.Count > 0)
                {
                    _version++;
                }

                return removed;
            }

            var catalogItem = ItemForDefIndex(defIndex);
            var storedStyle = 0u;
            if (catalogItem != null)
            {
                var styles = GetItemStyles(steamId);
                storedStyle = (DotaItemStyleRules.Select(catalogItem, styles, steamId, style)
                    ?? DotaItemStyleRules.Select(catalogItem, styles, steamId, DotaItemStyleRules.KeepStyle))!.Style;
            }

            var equipped = new ApiDotaEquipment
            {
                SteamId = steamId,
                HeroId = heroId,
                HeroName = catalogItem?.HeroNames.FirstOrDefault() ?? $"hero_{heroId}",
                Slot = catalogItem?.Slot ?? $"slot_{slotId}",
                SlotId = slotId,
                DefIndex = defIndex,
                ItemId = BuildDotaItemInstanceId(steamId, defIndex),
                Style = storedStyle,
                UpdatedAt = DateTime.UtcNow
            };
            equipment.Add(equipped);
            removed.Add(CloneEquipment(equipped));
            _version++;
            return removed;
        }

        private List<ApiDotaEquipment> GetEquipment(ulong steamId)
        {
            if (_equipment.TryGetValue(steamId, out var equipment))
            {
                return equipment;
            }

            equipment = new List<ApiDotaEquipment>
            {
                new()
                {
                    SteamId = steamId,
                    HeroId = 1,
                    HeroName = "npc_dota_hero_antimage",
                    Slot = "weapon",
                    SlotId = 3,
                    DefIndex = _itemA.DefIndex,
                    ItemId = BuildDotaItemInstanceId(steamId, _itemA.DefIndex),
                    Style = 0,
                    UpdatedAt = DateTime.UtcNow
                },
                new()
                {
                    SteamId = steamId,
                    HeroId = 1000,
                    HeroName = "hero_1000",
                    Slot = "terrain",
                    SlotId = 14,
                    DefIndex = _globalItem.DefIndex,
                    ItemId = BuildDotaItemInstanceId(steamId, _globalItem.DefIndex),
                    Style = 0,
                    UpdatedAt = DateTime.UtcNow
                }
            };
            _equipment[steamId] = equipment;
            return equipment;
        }

        private uint ResolveDefIndex(ulong steamId, ulong itemId)
        {
            if (itemId == 0)
            {
                return 0;
            }

            foreach (var item in new[] { _itemA, _itemB, _globalItem, _styledItem })
            {
                if (BuildDotaItemInstanceId(steamId, item.DefIndex) == itemId)
                {
                    return item.DefIndex;
                }
            }

            return 0;
        }

        private ApiDotaItem? ItemForDefIndex(uint defIndex)
        {
            if (_itemA.DefIndex == defIndex)
            {
                return _itemA;
            }

            if (_itemB.DefIndex == defIndex)
            {
                return _itemB;
            }

            if (_globalItem.DefIndex == defIndex)
            {
                return _globalItem;
            }

            if (_styledItem.DefIndex == defIndex)
            {
                return _styledItem;
            }

            return null;
        }
    }

    private static ApiDotaItem CloneItem(ApiDotaItem item)
    {
        return new ApiDotaItem
        {
            DefIndex = item.DefIndex,
            Name = item.Name,
            Prefab = item.Prefab,
            Slot = item.Slot,
            Quality = item.Quality,
            QualityId = item.QualityId,
            Rarity = item.Rarity,
            RarityId = item.RarityId,
            ImageInventory = item.ImageInventory,
            IsDefault = item.IsDefault,
            IsTool = item.IsTool,
            IsBundle = item.IsBundle,
            HeroIds = item.HeroIds.ToList(),
            HeroNames = item.HeroNames.ToList(),
            StyleCount = item.StyleCount,
            UnlockableStylesMask = item.UnlockableStylesMask
        };
    }

    private static ApiDotaEquipment CloneEquipment(ApiDotaEquipment equipment)
    {
        return new ApiDotaEquipment
        {
            SteamId = equipment.SteamId,
            HeroId = equipment.HeroId,
            HeroName = equipment.HeroName,
            Slot = equipment.Slot,
            SlotId = equipment.SlotId,
            DefIndex = equipment.DefIndex,
            ItemId = equipment.ItemId,
            Style = equipment.Style,
            UpdatedAt = equipment.UpdatedAt
        };
    }

    private static uint IpToUInt32(byte a, byte b, byte c, byte d)
    {
        // Host-order uint32 as Steam/Dota send it: the first octet is the most significant byte.
        return (uint)((a << 24) | (b << 16) | (c << 8) | d);
    }

    private static ulong BuildDotaItemInstanceId(ulong steamId, uint defIndex)
    {
        var accountBits = steamId & 0xFFFFFFFFUL;
        return 0x7000000000000000UL | (accountBits << 20) | defIndex;
    }

    private static uint AccountIdFromSteamId(ulong steamId)
    {
        return steamId >= 76561197960265728UL
            ? unchecked((uint)(steamId - 76561197960265728UL))
            : unchecked((uint)steamId);
    }

    private static byte[] Serialize<TMessage>(TMessage message)
    {
        using var stream = new MemoryStream();
        ProtoBuf.Serializer.Serialize(stream, message);
        return stream.ToArray();
    }

    private static TMessage Deserialize<TMessage>(string? payloadBase64)
    {
        return DeserializeBytes<TMessage>(Convert.FromBase64String(payloadBase64 ?? string.Empty));
    }

    private static TMessage DeserializeBytes<TMessage>(byte[] payload)
    {
        using var stream = new MemoryStream(payload);
        return ProtoBuf.Serializer.Deserialize<TMessage>(stream);
    }

    private static string ResolveContentRoot(string start)
    {
        var current = new DirectoryInfo(start);
        while (current != null)
        {
            if (GameCoordinatorAppCatalog.IsValidRoot(Path.Combine(current.FullName, "GC")))
            {
                return current.FullName;
            }

            var nested = Path.Combine(current.FullName, "SKYNET server");
            if (GameCoordinatorAppCatalog.IsValidRoot(Path.Combine(nested, "GC")))
            {
                return nested;
            }

            current = current.Parent;
        }

        return start;
    }

    private sealed class SelfCheckEnvironment : IHostEnvironment
    {
        public SelfCheckEnvironment(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
            ContentRootFileProvider = new PhysicalFileProvider(contentRootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "SKYNET server";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
