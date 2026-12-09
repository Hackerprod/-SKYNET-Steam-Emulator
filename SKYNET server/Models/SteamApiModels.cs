using System.Collections.Concurrent;
using SKYNET.Protocol;

namespace SKYNET_server.Models;

public sealed class ApiSessionRequest
{
    public uint AccountId { get; set; }
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public string ClientInstanceId { get; set; } = string.Empty;
    public string ProcessRole { get; set; } = "client";
    public bool UseActiveWebUser { get; set; }
}

public sealed class ApiSessionResult
{
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public ApiUser User { get; set; } = new();
    public bool IsAdmin { get; set; }
    public List<ApiWorkshopSubscription> WorkshopSubscriptions { get; set; } = new();
    public List<ApiAchievementDefinition> AchievementDefinitions { get; set; } = new();
    public List<ApiStatDefinition> StatDefinitions { get; set; } = new();
}

public sealed class ApiAchievementDefinition
{
    public string ApiName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Hidden { get; set; }
    public string IconBase64 { get; set; } = string.Empty;
    public string LockedIconBase64 { get; set; } = string.Empty;
}

public sealed class ApiStatDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "int";
    public int DefaultInt { get; set; }
    public float DefaultFloat { get; set; }
}

public sealed class ApiInventoryItemDef
{
    public int DefId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool Tradable { get; set; }
    public bool Marketable { get; set; }
    public Dictionary<string, string> Properties { get; set; } = new();
}

public sealed class ApiInventoryItem
{
    public ulong ItemId { get; set; }
    public int DefId { get; set; }
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public uint Quantity { get; set; }
    public ushort Flags { get; set; }
    public Dictionary<string, string> Properties { get; set; } = new();
}

public sealed class ApiInventoryGenerateRequest
{
    public List<int> DefIds { get; set; } = new();
    public List<uint> Quantities { get; set; } = new();
}

public sealed class ApiInventoryPromoRequest
{
    public int? DefId { get; set; }
    // Null means the caller used the single-item eligibility-check shape;
    // an empty list is an explicit AddPromoItems request that grants nothing.
    public List<int>? DefIds { get; set; }
}

public sealed class ApiInventoryConsumeRequest
{
    public ulong ItemId { get; set; }
    public uint Quantity { get; set; }
}

public sealed class ApiInventoryTransferRequest
{
    public ulong SourceItemId { get; set; }
    public uint Quantity { get; set; }
    public ulong DestinationItemId { get; set; }
}

public sealed class ApiInventoryExchangeRequest
{
    public List<ulong> ItemsToConsume { get; set; } = new();
    public List<uint> QuantitiesToConsume { get; set; } = new();
    public List<int> DefIdsToGenerate { get; set; } = new();
    public List<uint> QuantitiesToGenerate { get; set; } = new();
}

public sealed class ApiInventoryItemsRequest
{
    public List<ulong> ItemIds { get; set; } = new();
}

public sealed class ApiInventoryOperationResult
{
    public bool Success { get; set; }
    public List<ApiInventoryItem> Items { get; set; } = new();
    public uint TimestampUnix { get; set; }
    public ulong OwnerSteamId { get; set; }
    public string SerializedBlobBase64 { get; set; } = string.Empty;
}

public sealed class ApiInventorySerializedResult
{
    public string BlobBase64 { get; set; } = string.Empty;
}

public sealed class ApiInventoryDeserializeRequest
{
    public string BlobBase64 { get; set; } = string.Empty;
}

public sealed class ApiInventoryDeserializedResult
{
    public bool Success { get; set; }
    public int Status { get; set; } = 1;
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public uint TimestampUnix { get; set; }
    public List<ApiInventoryItem> Items { get; set; } = new();
    public string BlobBase64 { get; set; } = string.Empty;
}

public sealed class ApiWorkshopItem
{
    public ulong PublishedFileId { get; set; }
    public uint CreatorAppId { get; set; }
    public uint ConsumerAppId { get; set; }
    public ulong OwnerSteamId { get; set; }
    public int FileType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Metadata { get; set; } = string.Empty;
    public string PreviewUrl { get; set; } = string.Empty;
    public int Visibility { get; set; }
    public bool Banned { get; set; }
    public bool AcceptedForUse { get; set; } = true;
    public uint TimeCreated { get; set; }
    public uint TimeUpdated { get; set; }
    public long FileSize { get; set; }
    public long TotalFilesSize { get; set; }
    public uint VotesUp { get; set; }
    public uint VotesDown { get; set; }
    public float Score { get; set; }
}

public sealed class ApiWorkshopSubscription
{
    public ulong PublishedFileId { get; set; }
    public DateTime SubscribedAtUtc { get; set; }
    public bool DisabledLocally { get; set; }
    public ApiWorkshopItem Item { get; set; } = new();
    /// <summary>Set for hosted items: the full item with its package (Item stays for compatibility).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ApiHostedWorkshopItem? Hosted { get; set; }
}

public sealed class ApiWorkshopMutationResult
{
    public bool Success { get; set; }
    public ApiWorkshopSubscription? Subscription { get; set; }
}

public sealed class ApiAvatarContent
{
    public ulong SteamId { get; set; }
    public byte[] Content { get; set; } = Array.Empty<byte>();
    public bool IsDefault { get; set; }
    public string ETag { get; set; } = string.Empty;
}

public sealed class ApiUser
{
    public uint AccountId { get; set; }
    public ulong SteamId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public uint AppId { get; set; }
    public ulong LobbyId { get; set; }
    public bool HasFriend { get; set; }
    public int FriendRelationship { get; set; }
    public int PersonaState { get; set; }
    public int PlayerLevel { get; set; }
    // Derived, viewer-facing presence detail: "offline" | "menu" | "in_match".
    // HeroId is the hero the user is playing when in_match (0 otherwise).
    public string GameState { get; set; } = "offline";
    public uint HeroId { get; set; }
    public ulong GameServerSteamId { get; set; }
    public uint GameServerIp { get; set; }
    public ushort GameServerPort { get; set; }
    public Dictionary<string, string> RichPresence { get; set; } = new();
    // Launcher-level presence: "offline" | "online" | "in_game". Filled only by
    // GET /api/users; empty elsewhere (clients then fall back to GameState).
    public string Presence { get; set; } = string.Empty;
}

public sealed class ApiPersonaUpdate
{
    public string PersonaName { get; set; } = string.Empty;
}

public sealed class ApiPresenceUpdate
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class ApiGameServerPresenceUpdate
{
    public ulong SteamId { get; set; }
    public uint Ip { get; set; }
    public ushort Port { get; set; }
}

public sealed class ApiAvatarUpdate
{
    public string ContentBase64 { get; set; } = string.Empty;
}

public sealed class ApiStat
{
    public string Name { get; set; } = string.Empty;
    public uint Data { get; set; }
}

public sealed class ApiAchievement
{
    public string Name { get; set; } = string.Empty;
    public bool Earned { get; set; }
    public DateTime Date { get; set; }
    public uint Progress { get; set; }
    public uint MaxProgress { get; set; }
}

public sealed class ApiStatsEnvelope
{
    public ulong SteamId { get; set; }
    public List<ApiStat> Stats { get; set; } = new();
    public List<ApiAchievement> Achievements { get; set; } = new();
    public int CurrentPlayers { get; set; }
}

public sealed class ApiEncryptedAppTicketRequest
{
    public uint AppId { get; set; }
    public string UserDataBase64 { get; set; } = string.Empty;
}

public sealed class ApiEncryptedAppTicketResponse
{
    public int Result { get; set; }
    public string TicketBase64 { get; set; } = string.Empty;
}

public sealed class ApiLeaderboardFindRequest
{
    public string Name { get; set; } = string.Empty;
    public int SortMethod { get; set; }
    public int DisplayType { get; set; }
}

public sealed class ApiLeaderboard
{
    public ulong Id { get; set; }
    public uint AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortMethod { get; set; }
    public int DisplayType { get; set; }
    public int EntryCount { get; set; }
}

public sealed class ApiLeaderboardEntriesRequest
{
    public int DataRequest { get; set; }
    public int RangeStart { get; set; }
    public int RangeEnd { get; set; }
    public List<ulong> Users { get; set; } = new();
}

public sealed class ApiLeaderboardEntries
{
    public ApiLeaderboard Leaderboard { get; set; } = new();
    public List<ApiLeaderboardEntry> Entries { get; set; } = new();
}

public sealed class ApiLeaderboardEntry
{
    public ulong SteamId { get; set; }
    public int GlobalRank { get; set; }
    public int Score { get; set; }
    public List<int> Details { get; set; } = new();
    public ulong UgcHandle { get; set; }
}

public sealed class ApiLeaderboardScoreUploadRequest
{
    public int UploadMethod { get; set; }
    public int Score { get; set; }
    public List<int> Details { get; set; } = new();
}

public sealed class ApiLeaderboardScoreUploadResult
{
    public bool Success { get; set; }
    public bool ScoreChanged { get; set; }
    public int Score { get; set; }
    public int GlobalRankNew { get; set; }
    public int GlobalRankPrevious { get; set; }
}

public sealed class ApiWebAccount
{
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public ulong SteamId { get; set; }
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastLoginAt { get; set; }
}

public sealed class ApiWebAccountView
{
    public string Username { get; set; } = string.Empty;
    public ulong SteamId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastLoginAt { get; set; }
}

public sealed class ApiWebLoginResult
{
    public string AccessToken { get; set; } = string.Empty;
    public ApiUser User { get; set; } = new();
    public bool IsAdmin { get; set; }
}

// plan-A20: request bodies of the new thin JSON endpoints wrapping LoginWeb/RegisterWeb (SteamApiStateService.Web.cs), which stay untouched.
public sealed class ApiWebLoginRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool RememberMe { get; set; }
}

public sealed class ApiWebRegisterRequest
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ConfirmPassword { get; set; } = string.Empty;
}

public sealed class ApiAdminOverview
{
    public List<ApiUser> Users { get; set; } = new();
    public List<ApiWebAccountView> Accounts { get; set; } = new();
    public List<ApiLobby> Lobbies { get; set; } = new();
    public List<ApiGameServer> GameServers { get; set; } = new();
    public int FriendLinks { get; set; }
    public int PendingFriendRequests { get; set; }
    public int StatsProfiles { get; set; }
    public ApiDotaCosmeticSummary DotaCosmetics { get; set; } = new();
    public List<ApiDotaMatch> DotaMatches { get; set; } = new();
    public DateTime ServerStartTime { get; set; }
    public ApiGameServerSettings GameServerSettings { get; set; } = new();
    public List<string> HostAddresses { get; set; } = new();
}

public sealed class ApiGameServerSettings
{
    public string AdvertisedServerIp { get; set; } = string.Empty;
    public bool DedicatedEnabled { get; set; } = true;
    public string DedicatedBindIp { get; set; } = "0.0.0.0";
    public int DedicatedPortStart { get; set; } = 27025;
}

public sealed class ApiGameServerSettingsResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public ApiGameServerSettings Settings { get; set; } = new();
}

public sealed class ApiFriendRequest
{
    public string Id { get; set; } = string.Empty;
    public ulong FromSteamId { get; set; }
    public ulong ToSteamId { get; set; }
    public string Status { get; set; } = "pending";
    public DateTime CreatedAt { get; set; }
    public DateTime? RespondedAt { get; set; }
}

public sealed class ApiFriendRequestView
{
    public string Id { get; set; } = string.Empty;
    public ApiUser FromUser { get; set; } = new();
    public ApiUser ToUser { get; set; } = new();
    public string Status { get; set; } = "pending";
    public DateTime CreatedAt { get; set; }
}

public sealed class ApiUserProfile
{
    public ApiUser User { get; set; } = new();
    public ApiStatsEnvelope Stats { get; set; } = new();
    public int FriendRelationship { get; set; }
    public bool IsSelf { get; set; }
    public ApiFriendRequestView? IncomingRequest { get; set; }
    public ApiFriendRequestView? OutgoingRequest { get; set; }
}

public sealed class ApiFriendActionRequest
{
    public ulong SteamId { get; set; }
    public string Identifier { get; set; } = string.Empty;
}

public sealed class ApiStoreStatsRequest
{
    public ulong SteamId { get; set; }
    public List<ApiStat> Stats { get; set; } = new();
    public List<ApiAchievement> Achievements { get; set; } = new();
}

public sealed class ApiEventEnvelope
{
    public string Cursor { get; set; } = string.Empty;
    public List<ApiEvent> Events { get; set; } = new();
}

public sealed class ApiEvent
{
    public string Type { get; set; } = string.Empty;
    public ulong SteamId { get; set; }
    public uint AccountId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public uint AppId { get; set; }
    public string GameName { get; set; } = string.Empty;
    public ulong LobbyId { get; set; }
    public ulong GameServerSteamId { get; set; }
    public uint GameServerIp { get; set; }
    public ushort GameServerPort { get; set; }
    public int PersonaState { get; set; }
    public int ChangeFlags { get; set; }
    public Dictionary<string, string> RichPresence { get; set; } = new();
    public string StatName { get; set; } = string.Empty;
    public uint StatValue { get; set; }
    public string AchievementName { get; set; } = string.Empty;
    public bool AchievementEarned { get; set; }
    public uint AchievementProgress { get; set; }
    public uint AchievementMaxProgress { get; set; }
    public ApiLobby? Lobby { get; set; }
    public string PayloadBase64 { get; set; } = string.Empty;
    public uint MessageType { get; set; }
    public ulong? TargetJobId { get; set; }
    public bool Protobuf { get; set; }
    public int Channel { get; set; }
    public int TransportVersion { get; set; }
    public string Transport { get; set; } = P2PTransportProtocol.ToWireValue(P2PTransportKind.Legacy);
    public int VirtualPort { get; set; }
    public uint SourceConnectionId { get; set; }
    public uint TargetConnectionId { get; set; }
    public ulong RemoteSteamId { get; set; }
    /// <summary>The game server identity a p2p_packet was addressed to, when it belongs to the receiving session (0 = the user).</summary>
    public ulong TargetSteamId { get; set; }
    public int FriendRelationship { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed class ApiLobbyQueryRequest
{
    public uint AppId { get; set; }
    public int Distance { get; set; }
    public int SlotsAvailable { get; set; }
    public int ResultCount { get; set; }
    public string? KeyToMatch { get; set; }
    public int ValueToMatch { get; set; }
    public int ComparisonType { get; set; }
    public string? StringValueToMatch { get; set; }
    public List<ApiLobbyNumericalFilter> NumericalFilters { get; set; } = new();
    public List<ApiLobbyStringFilter> StringFilters { get; set; } = new();
    public List<ApiLobbyNearValueFilter> NearValueFilters { get; set; } = new();
}

public sealed class ApiGameInfo
{
    public uint AppId { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class ApiLobbyNumericalFilter
{
    public string? KeyToMatch { get; set; }
    public int ValueToMatch { get; set; }
    public int ComparisonType { get; set; }
}

public sealed class ApiLobbyStringFilter
{
    public string? KeyToMatch { get; set; }
    public string? ValueToMatch { get; set; }
    public int ComparisonType { get; set; }
}

public sealed class ApiLobbyNearValueFilter
{
    public string? KeyToMatch { get; set; }
    public int ValueToBeCloseTo { get; set; }
}

public sealed class ApiCreateLobbyRequest
{
    public uint AppId { get; set; }
    public int LobbyType { get; set; }
    public int MaxMembers { get; set; }
    public Dictionary<string, string> LobbyData { get; set; } = new();
}

public sealed class ApiLobbyDataUpdateRequest
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class ApiLobbyDeleteDataRequest
{
    public string Key { get; set; } = string.Empty;
}

public sealed class ApiLobbySettingsUpdateRequest
{
    public bool? Joinable { get; set; }
    public int? LobbyType { get; set; }
    public ulong? OwnerSteamId { get; set; }
    public int? MaxMembers { get; set; }
}

public sealed class ApiLobbyChatRequest
{
    public string MessageBase64 { get; set; } = string.Empty;
}

public sealed class ApiLobbyGameServerUpdateRequest
{
    public ulong SteamIdGameServer { get; set; }
    public uint IP { get; set; }
    public uint Port { get; set; }
}

public sealed class ApiLobbyInviteRequest
{
    public ulong InviteeSteamId { get; set; }
}

public sealed class ApiGameInviteRequest
{
    public ulong InviteeSteamId { get; set; }
    public string ConnectString { get; set; } = string.Empty;
}

public sealed class ApiLobby
{
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public ulong OwnerSteamId { get; set; }
    public int LobbyType { get; set; }
    public int MaxMembers { get; set; }
    public bool Joinable { get; set; } = true;
    public Dictionary<string, string> LobbyData { get; set; } = new();
    public List<ApiLobbyMember> Members { get; set; } = new();
    public ApiLobbyGameServer? GameServer { get; set; }
}

public sealed class ApiLobbyMember
{
    public ulong SteamId { get; set; }
    public List<ApiLobbyMetaData> Data { get; set; } = new();
}

public sealed class ApiLobbyMetaData
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class ApiLobbyGameServer
{
    public ulong SteamId { get; set; }
    public uint IP { get; set; }
    public uint Port { get; set; }
}

public sealed class ApiRemoteStorageFile
{
    public ulong OwnerSteamId { get; set; }
    public uint AppId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
    public int Size { get; set; }
    public uint Timestamp { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public uint SyncPlatforms { get; set; }
    public int Version { get; set; }
    public bool Persisted { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public sealed class ApiRemoteStorageUploadRequest
{
    public string FileName { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
    public uint? SyncPlatforms { get; set; }
}

public sealed class ApiRemoteStorageFileListItem
{
    public string FileName { get; set; } = string.Empty;
    public int Size { get; set; }
    public uint Timestamp { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int Version { get; set; }
}

public sealed class ApiRemoteStorageDeleteRequest
{
    public string FileName { get; set; } = string.Empty;
}

/// <summary>ISteamRemoteStorage::FileShare: the file content travels with the request and becomes an immutable snapshot.</summary>
public sealed class ApiRemoteStorageShareRequest
{
    public string FileName { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
}

/// <summary>A shared snapshot as ISteamRemoteStorage::UGCDownload/GetUGCDetails see it.</summary>
public sealed class ApiRemoteStorageUgc
{
    public ulong Handle { get; set; }
    public int Result { get; set; }
    public ulong OwnerSteamId { get; set; }
    public uint AppId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string ContentBase64 { get; set; } = string.Empty;
}

public sealed class ApiRemoteStorageShare
{
    public ulong Handle { get; set; }
    public int Result { get; set; }
}

public sealed class ApiRemoteStorageQuota
{
    public ulong TotalBytes { get; set; }
    public ulong AvailableBytes { get; set; }
}

public sealed class ApiAuthTicketRequest
{
    public uint AppId { get; set; }
    public ulong SteamId { get; set; }
    public bool GameServer { get; set; }
    public int TicketBufferSize { get; set; }
}

public sealed class ApiAuthTicket
{
    public uint Handle { get; set; }
    public string TicketBase64 { get; set; } = string.Empty;
    public uint TicketSize { get; set; }
}

public sealed class ApiAuthValidateRequest
{
    public ulong SteamId { get; set; }
    public string TicketBase64 { get; set; } = string.Empty;
    public bool GameServer { get; set; }
    public uint AppId { get; set; }
}

public sealed class ApiAuthValidateResult
{
    public int BeginAuthSessionResult { get; set; }
    public int AuthSessionResponse { get; set; }
    public ulong OwnerSteamId { get; set; }
    public bool Success { get; set; }
}

public sealed class ApiConnectAuthRequest
{
    public uint IpClient { get; set; }
    public ulong SteamId { get; set; }
    public string AuthBlobBase64 { get; set; } = string.Empty;
    public uint AppId { get; set; }
}

public sealed class ApiConnectAuthResult
{
    public bool Success { get; set; }
    public ulong SteamId { get; set; }
    public ulong OwnerSteamId { get; set; }
    public int DenyReason { get; set; }
    public string DenyMessage { get; set; } = string.Empty;
}

public sealed class ApiAuthEndSessionRequest
{
    public ulong SteamId { get; set; }
    public bool GameServer { get; set; }
}

public sealed class ApiCancelAuthTicketRequest
{
    public uint Handle { get; set; }
    public bool GameServer { get; set; }
}

public sealed class ApiGameServerState
{
    public ApiGameServer? Server { get; set; }
    public string Token { get; set; } = string.Empty;
    public bool Anonymous { get; set; }
}

public sealed class ApiGameServerResult
{
    public bool Success { get; set; }
    public uint PublicIP { get; set; }
    public byte Secure { get; set; }
    public ulong SteamId { get; set; }
}

public sealed class ApiGameServerPublicIp
{
    public uint PublicIP { get; set; }
}

public sealed class ApiGameServerUserData
{
    public ulong SteamId { get; set; }
    public string PlayerName { get; set; } = string.Empty;
    public uint Score { get; set; }
}

public sealed class ApiDisconnectGameServerUser
{
    public ulong SteamId { get; set; }
}

public sealed class ApiGameServer
{
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public uint IP { get; set; }
    public int Port { get; set; }
    public int QueryPort { get; set; }
    public uint Flags { get; set; }
    public byte Secure { get; set; }
    public string VersionString { get; set; } = string.Empty;
    public string Product { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ModDir { get; set; } = string.Empty;
    public bool Dedicated { get; set; }
    public int MaxPlayers { get; set; }
    public int BotPlayers { get; set; }
    public string ServerName { get; set; } = string.Empty;
    public string MapName { get; set; } = string.Empty;
    public bool PasswordProtected { get; set; }
    public uint SpectatorPort { get; set; }
    public string SpectatorServerName { get; set; } = string.Empty;
    public string GameTags { get; set; } = string.Empty;
    public string GameData { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public bool LoggedOn { get; set; }
    public bool AdvertiseActive { get; set; } = true;
    public Dictionary<string, string> KeyValues { get; set; } = new();
    public List<ApiGameServerPlayer> Players { get; set; } = new();
}

public sealed class ApiGameServerPlayer
{
    public ulong SteamId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Score { get; set; }
    public float TimePlayedSeconds { get; set; }
}

public sealed class ApiP2PPacketSend
{
    public ulong RemoteSteamId { get; set; }
    public string BufferBase64 { get; set; } = string.Empty;
    public int SendType { get; set; }
    public int Channel { get; set; }
    public int TransportVersion { get; set; }
    public string Transport { get; set; } = P2PTransportProtocol.ToWireValue(P2PTransportKind.Legacy);
    public int VirtualPort { get; set; }
    public uint SourceConnectionId { get; set; }
    public uint TargetConnectionId { get; set; }
    /// <summary>The identity the sender speaks as: a game server id registered by the sending session (0 = the user).</summary>
    public ulong LocalSteamId { get; set; }
}

public sealed class ApiP2PPacketBatch
{
    public List<ApiP2PPacketSend> Packets { get; set; } = new();
}

public enum ApiP2PSendResult
{
    Success,
    Unauthorized,
    InvalidRequest
}

public sealed class ApiGCMessage
{
    public uint AppId { get; set; }
    public uint MessageType { get; set; }
    public string PayloadBase64 { get; set; } = string.Empty;
    public ulong? TargetJobId { get; set; }
    public bool Protobuf { get; set; }
}

public sealed class ApiSdrCa
{
    public string CaPublicKeyBase64 { get; set; } = string.Empty;
    public ulong CaKeyId { get; set; }
}

/// <summary>The generated sdr-relays.ini text, served to game processes so they do not need a local copy.</summary>
public sealed class ApiSdrRelayConfig
{
    public string Ini { get; set; } = string.Empty;
}

public sealed class ApiSdrCertRequest
{
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
}

public sealed class ApiSdrCert
{
    public string CertBase64 { get; set; } = string.Empty;
    public string SignatureBase64 { get; set; } = string.Empty;
    public string PrivateKeyBase64 { get; set; } = string.Empty;
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public ulong CaKeyId { get; set; }
}

public sealed class ApiGCExchangeRequest
{
    public uint AppId { get; set; }
    public uint MessageType { get; set; }
    public string BodyBase64 { get; set; } = string.Empty;
    public ulong? SourceJobId { get; set; }
    public ulong SteamId { get; set; }
    public bool GameServer { get; set; }
}

public sealed class ApiGCPollRequest
{
    public uint AppId { get; set; }
    public ulong SteamId { get; set; }
    public bool GameServer { get; set; }
}

public sealed class ApiGCExchangeResponse
{
    public bool Handled { get; set; }
    public List<ApiGCMessage> Messages { get; set; } = new();
}

public sealed class ApiDotaItem
{
    public uint DefIndex { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Prefab { get; set; } = string.Empty;
    public string Slot { get; set; } = string.Empty;
    public string Quality { get; set; } = string.Empty;
    public uint QualityId { get; set; }
    public string Rarity { get; set; } = string.Empty;
    public uint RarityId { get; set; }
    public string ImageInventory { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public bool IsTool { get; set; }
    public bool IsBundle { get; set; }
    public List<string> HeroNames { get; set; } = new();
    public List<uint> HeroIds { get; set; } = new();
    // Declared visuals/styles: the number of style indices (highest index + 1)
    // and the bitmask of the styles that carry an unlock block (gem-gated).
    public uint StyleCount { get; set; }
    public uint UnlockableStylesMask { get; set; }
}

// Per user and item: the selected style and the styles unlocked through
// UnlockItemStyle. Independent of the equipment rows.
public sealed class ApiDotaItemStyle
{
    public ulong SteamId { get; set; }
    public uint DefIndex { get; set; }
    public uint Style { get; set; }
    public uint UnlockMask { get; set; }
}

public sealed class ApiDotaEquipment
{
    public ulong SteamId { get; set; }
    public uint HeroId { get; set; }
    public string HeroName { get; set; } = string.Empty;
    public string Slot { get; set; } = string.Empty;
    public uint SlotId { get; set; }
    public uint DefIndex { get; set; }
    public ulong ItemId { get; set; }
    public uint Style { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ApiDotaCosmeticSettings
{
    public string DotaPath { get; set; } = string.Empty;
    public uint ClientVersion { get; set; }
    public DateTime LastImportAt { get; set; }
    public string LastImportStatus { get; set; } = string.Empty;
    // Facts of the last import kept as separate fields (the status sentence stays for other readers). HasImportDetails is false for
    // state saved before these fields existed.
    public bool HasImportDetails { get; set; }
    public string LastImportSource { get; set; } = string.Empty;
    public int LastImportSkipped { get; set; }
    public string LastImportError { get; set; } = string.Empty;
    public ulong EquipmentVersion { get; set; }
}

public sealed class ApiDotaCosmeticSummary
{
    public int ItemCount { get; set; }
    public int HeroCount { get; set; }
    public int EquippedCount { get; set; }
    public string DotaPath { get; set; } = string.Empty;
    public uint ClientVersion { get; set; }
    public DateTime LastImportAt { get; set; }
    public string LastImportStatus { get; set; } = string.Empty;
    // Facts of the last import kept as separate fields (the status sentence stays for other readers). HasImportDetails is false for
    // state saved before these fields existed.
    public bool HasImportDetails { get; set; }
    public string LastImportSource { get; set; } = string.Empty;
    public int LastImportSkipped { get; set; }
    public string LastImportError { get; set; } = string.Empty;
}

public sealed class ApiDotaCosmeticOverview
{
    public ApiDotaCosmeticSummary Summary { get; set; } = new();
    public List<ApiDotaItem> Items { get; set; } = new();
    public List<ApiDotaEquipment> Equipment { get; set; } = new();
    public List<ApiUser> Users { get; set; } = new();
}

public sealed class ApiDotaImportRequest
{
    public string DotaPath { get; set; } = string.Empty;
}

public sealed class ApiDotaPathResult
{
    public bool Success { get; set; }
    public string DotaExePath { get; set; } = string.Empty;
    public string SteamInfPath { get; set; } = string.Empty;
    public uint ClientVersion { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ApiDotaClientVersionResult
{
    public bool Success { get; set; }
    public uint ClientVersion { get; set; }
    public string SteamInfPath { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class ApiDotaItemImportResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int ItemCount { get; set; }
    public int HeroCount { get; set; }
    public string SourcePath { get; set; } = string.Empty;
}

public sealed class ApiDotaEquipItemRequest
{
    public ulong SteamId { get; set; }
    public uint HeroId { get; set; }
    public string HeroName { get; set; } = string.Empty;
    public string Slot { get; set; } = string.Empty;
    public uint SlotId { get; set; }
    public uint DefIndex { get; set; }
    public uint Style { get; set; }
}

public sealed class ApiDotaRuntimeInventory
{
    public ulong SteamId { get; set; }
    public List<ApiDotaItem> Items { get; set; } = new();
    public List<ApiDotaItem> OwnedItems { get; set; } = new();
    public List<ApiDotaEquipment> Equipment { get; set; } = new();
    public List<ApiDotaItemStyle> ItemStyles { get; set; } = new();
    public ulong Version { get; set; }
}

public sealed class ApiDotaMatch
{
    public ulong LobbyId { get; set; }
    public ulong MatchId { get; set; }
    public ulong ServerSteamId { get; set; }
    public string Connect { get; set; } = string.Empty;
    public uint State { get; set; }
    public uint GameState { get; set; }
    public uint GameStartTime { get; set; }
    public bool Dedicated { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<ApiDotaMatchPlayer> Players { get; set; } = new();
}

public sealed class ApiDotaMatchPlayer
{
    public ulong SteamId { get; set; }
    public uint AccountId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public uint Team { get; set; }
    public uint Slot { get; set; }
    public uint CoachTeam { get; set; }
    public uint HeroId { get; set; }
    public List<ApiDotaEquipment> Equipment { get; set; } = new();
}

public sealed class ApiState
{
    public Dictionary<ulong, ApiUser> Users { get; set; } = new();
    public Dictionary<ulong, HashSet<ulong>> FriendLinks { get; set; } = new();
    public List<ApiFriendRequest> FriendRequests { get; set; } = new();
    public Dictionary<ulong, string> Avatars { get; set; } = new();
    public Dictionary<ulong, ApiStatsEnvelope> Stats { get; set; } = new();
    public Dictionary<ulong, ApiInventoryItem> Inventory { get; set; } = new();
    public Dictionary<string, DateTime> InventoryDropCooldowns { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<ulong, ApiLobby> Lobbies { get; set; } = new();
    public Dictionary<string, ApiRemoteStorageFile> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<ulong, ApiRemoteStorageShareRecord> FileShares { get; set; } = new();
    public Dictionary<ulong, ApiGameServer> GameServers { get; set; } = new();
    public Dictionary<string, ApiWebAccount> WebAccounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ApiSession> WebSessions { get; set; } = new(StringComparer.Ordinal);
    public ulong ActiveWebSteamId { get; set; }
    public Dictionary<uint, ApiDotaItem> DotaItems { get; set; } = new();
    public Dictionary<ulong, List<ApiDotaEquipment>> DotaEquipment { get; set; } = new();
    public Dictionary<ulong, List<ApiDotaItemStyle>> DotaItemStyles { get; set; } = new();
    public Dictionary<ulong, ApiDotaMatch> DotaMatches { get; set; } = new();
    public Dictionary<string, uint> DotaHeroIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, uint>> DotaHeroSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public ApiDotaCosmeticSettings DotaCosmetics { get; set; } = new();
}

public sealed class ApiRemoteStorageShareRecord
{
    public ulong Handle { get; set; }
    public ulong OwnerSteamId { get; set; }
    public uint AppId { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
}

public sealed class ApiSession
{
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public string ClientInstanceId { get; set; } = string.Empty;
    public string ProcessRole { get; set; } = "client";
    public string? RemoteIp { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public bool WebSession { get; set; }
    public bool Persistent { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
}

public sealed class ApiTicket
{
    public uint Handle { get; set; }
    public ulong SteamId { get; set; }
    public uint AppId { get; set; }
    public bool GameServer { get; set; }
    public string TicketBase64 { get; set; } = string.Empty;
}

public sealed class ApiQueuedEvent
{
    public long Sequence { get; set; }
    public ulong RecipientSteamId { get; set; }
    public string RecipientProcessRole { get; set; } = string.Empty;
    public string RecipientClientInstanceId { get; set; } = string.Empty;
    public ApiEvent Event { get; set; } = new();
}
