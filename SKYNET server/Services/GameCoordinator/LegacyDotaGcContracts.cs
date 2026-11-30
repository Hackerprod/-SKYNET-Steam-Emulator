// Message contracts that the game's own schema no longer defines but older clients and servers still send.
// They are maintained by hand and are not part of the generated contracts.

using ProtoBuf;

[ProtoContract(Name = @"CMsgRetrieveMatchVote")]
public sealed class CMsgRetrieveMatchVote : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"match_id")]
    public ulong MatchId { get; set; }

    [ProtoMember(2, Name = @"incremental")]
    public uint Incremental { get; set; }
}

[ProtoContract(Name = @"CMsgMatchVoteResponse")]
public sealed class CMsgMatchVoteResponse : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"eresult")]
    public uint Eresult { get; set; } = 2;

    [ProtoMember(2, Name = @"vote")]
    public DOTAMatchVote Vote { get; set; } = DOTAMatchVote.DOTAMatchVoteINVALID;

    [ProtoMember(3, Name = @"positive_votes")]
    public uint PositiveVotes { get; set; }

    [ProtoMember(4, Name = @"negative_votes")]
    public uint NegativeVotes { get; set; }
}

[ProtoContract(Name = @"CMsgClientToGCSocialMatchDetailsRequest")]
public sealed class CMsgClientToGCSocialMatchDetailsRequest : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"match_id")]
    public ulong MatchId { get; set; }
}

[ProtoContract(Name = @"CMsgGCToClientSocialMatchDetailsResponse")]
public sealed class CMsgGCToClientSocialMatchDetailsResponse : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"success")]
    public bool Success { get; set; }

    [ProtoMember(2, Name = @"comments")]
    public List<Comment> Comments { get; } = new();

    [ProtoContract(Name = @"Comment")]
    public sealed class Comment : IExtensible
    {
        private IExtension? _extensionData;
        IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
            Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

        [ProtoMember(1, Name = @"account_id")]
        public uint AccountId { get; set; }

        [ProtoMember(2, Name = @"comment")]
        public string Text { get; set; } = string.Empty;

        [ProtoMember(3, Name = @"persona_name")]
        public string PersonaName { get; set; } = string.Empty;

        [ProtoMember(4, Name = @"timestamp")]
        public uint Timestamp { get; set; }
    }
}

[ProtoContract(Name = @"CMsgClientToGCSocialMatchPostCommentRequest")]
public sealed class CMsgClientToGCSocialMatchPostCommentRequest : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"match_id")]
    public ulong MatchId { get; set; }

    [ProtoMember(2, Name = @"comment")]
    public string Comment { get; set; } = string.Empty;
}

[ProtoContract(Name = @"CMsgGCToClientSocialMatchPostCommentResponse")]
public sealed class CMsgGCToClientSocialMatchPostCommentResponse : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(1, Name = @"success")]
    public bool Success { get; set; }
}

[ProtoContract(Name = @"CMsgGCGetHeroTimedStats")]
public sealed class CMsgGCGetHeroTimedStats : IExtensible
{
    private IExtension? _extensionData;
    IExtension IExtensible.GetExtensionObject(bool createIfMissing) =>
        Extensible.GetExtensionObject(ref _extensionData, createIfMissing);

    [ProtoMember(2, Name = @"hero_id")]
    public uint HeroId { get; set; }
}

#pragma warning disable CS0612, CS0618, CS1591, CS3021, CS8981, IDE0079, IDE1006, RCS1036, RCS1057, RCS1085, RCS1192
[global::ProtoBuf.ProtoContract()]
public partial class CMsgServerToGCMatchStateHistory : global::ProtoBuf.IExtensible
{
    private global::ProtoBuf.IExtension __pbn__extensionData;
    global::ProtoBuf.IExtension global::ProtoBuf.IExtensible.GetExtensionObject(bool createIfMissing)
        => global::ProtoBuf.Extensible.GetExtensionObject(ref __pbn__extensionData, createIfMissing);

    [global::ProtoBuf.ProtoMember(1, Name = @"match_id")]
    public ulong MatchId
    {
        get => __pbn__MatchId.GetValueOrDefault();
        set => __pbn__MatchId = value;
    }
    public bool ShouldSerializeMatchId() => __pbn__MatchId != null;
    public void ResetMatchId() => __pbn__MatchId = null;
    private ulong? __pbn__MatchId;

    [global::ProtoBuf.ProtoMember(2, Name = @"radiant_won")]
    public bool RadiantWon
    {
        get => __pbn__RadiantWon.GetValueOrDefault();
        set => __pbn__RadiantWon = value;
    }
    public bool ShouldSerializeRadiantWon() => __pbn__RadiantWon != null;
    public void ResetRadiantWon() => __pbn__RadiantWon = null;
    private bool? __pbn__RadiantWon;

    [global::ProtoBuf.ProtoMember(3, Name = @"mmr")]
    public uint Mmr
    {
        get => __pbn__Mmr.GetValueOrDefault();
        set => __pbn__Mmr = value;
    }
    public bool ShouldSerializeMmr() => __pbn__Mmr != null;
    public void ResetMmr() => __pbn__Mmr = null;
    private uint? __pbn__Mmr;

    [global::ProtoBuf.ProtoMember(4, Name = @"match_states")]
    public global::System.Collections.Generic.List<MatchState> MatchStates { get; } = new global::System.Collections.Generic.List<MatchState>();

    [global::ProtoBuf.ProtoContract()]
    public partial class PlayerState : global::ProtoBuf.IExtensible
    {
        private global::ProtoBuf.IExtension __pbn__extensionData;
        global::ProtoBuf.IExtension global::ProtoBuf.IExtensible.GetExtensionObject(bool createIfMissing)
            => global::ProtoBuf.Extensible.GetExtensionObject(ref __pbn__extensionData, createIfMissing);

        [global::ProtoBuf.ProtoMember(1, Name = @"hero_id")]
        public int HeroId
        {
            get => __pbn__HeroId.GetValueOrDefault();
            set => __pbn__HeroId = value;
        }
        public bool ShouldSerializeHeroId() => __pbn__HeroId != null;
        public void ResetHeroId() => __pbn__HeroId = null;
        private int? __pbn__HeroId;

        [global::ProtoBuf.ProtoMember(2, Name = @"net_worth")]
        public uint NetWorth
        {
            get => __pbn__NetWorth.GetValueOrDefault();
            set => __pbn__NetWorth = value;
        }
        public bool ShouldSerializeNetWorth() => __pbn__NetWorth != null;
        public void ResetNetWorth() => __pbn__NetWorth = null;
        private uint? __pbn__NetWorth;

        [global::ProtoBuf.ProtoMember(3, Name = @"level")]
        public uint Level
        {
            get => __pbn__Level.GetValueOrDefault();
            set => __pbn__Level = value;
        }
        public bool ShouldSerializeLevel() => __pbn__Level != null;
        public void ResetLevel() => __pbn__Level = null;
        private uint? __pbn__Level;

        [global::ProtoBuf.ProtoMember(4, Name = @"deaths")]
        public uint Deaths
        {
            get => __pbn__Deaths.GetValueOrDefault();
            set => __pbn__Deaths = value;
        }
        public bool ShouldSerializeDeaths() => __pbn__Deaths != null;
        public void ResetDeaths() => __pbn__Deaths = null;
        private uint? __pbn__Deaths;

        [global::ProtoBuf.ProtoMember(5, Name = @"respawn_time")]
        public uint RespawnTime
        {
            get => __pbn__RespawnTime.GetValueOrDefault();
            set => __pbn__RespawnTime = value;
        }
        public bool ShouldSerializeRespawnTime() => __pbn__RespawnTime != null;
        public void ResetRespawnTime() => __pbn__RespawnTime = null;
        private uint? __pbn__RespawnTime;

        [global::ProtoBuf.ProtoMember(6, Name = @"has_buyback")]
        public bool HasBuyback
        {
            get => __pbn__HasBuyback.GetValueOrDefault();
            set => __pbn__HasBuyback = value;
        }
        public bool ShouldSerializeHasBuyback() => __pbn__HasBuyback != null;
        public void ResetHasBuyback() => __pbn__HasBuyback = null;
        private bool? __pbn__HasBuyback;

        [global::ProtoBuf.ProtoMember(7, Name = @"has_aegis")]
        public bool HasAegis
        {
            get => __pbn__HasAegis.GetValueOrDefault();
            set => __pbn__HasAegis = value;
        }
        public bool ShouldSerializeHasAegis() => __pbn__HasAegis != null;
        public void ResetHasAegis() => __pbn__HasAegis = null;
        private bool? __pbn__HasAegis;

        [global::ProtoBuf.ProtoMember(8, Name = @"has_rapier")]
        public bool HasRapier
        {
            get => __pbn__HasRapier.GetValueOrDefault();
            set => __pbn__HasRapier = value;
        }
        public bool ShouldSerializeHasRapier() => __pbn__HasRapier != null;
        public void ResetHasRapier() => __pbn__HasRapier = null;
        private bool? __pbn__HasRapier;

        [global::ProtoBuf.ProtoMember(9, Name = @"distance")]
        public uint Distance
        {
            get => __pbn__Distance.GetValueOrDefault();
            set => __pbn__Distance = value;
        }
        public bool ShouldSerializeDistance() => __pbn__Distance != null;
        public void ResetDistance() => __pbn__Distance = null;
        private uint? __pbn__Distance;

    }

    [global::ProtoBuf.ProtoContract()]
    public partial class TeamState : global::ProtoBuf.IExtensible
    {
        private global::ProtoBuf.IExtension __pbn__extensionData;
        global::ProtoBuf.IExtension global::ProtoBuf.IExtensible.GetExtensionObject(bool createIfMissing)
            => global::ProtoBuf.Extensible.GetExtensionObject(ref __pbn__extensionData, createIfMissing);

        [global::ProtoBuf.ProtoMember(1, Name = @"team")]
        public uint Team
        {
            get => __pbn__Team.GetValueOrDefault();
            set => __pbn__Team = value;
        }
        public bool ShouldSerializeTeam() => __pbn__Team != null;
        public void ResetTeam() => __pbn__Team = null;
        private uint? __pbn__Team;

        [global::ProtoBuf.ProtoMember(2, Name = @"player_states")]
        public global::System.Collections.Generic.List<CMsgServerToGCMatchStateHistory.PlayerState> PlayerStates { get; } = new global::System.Collections.Generic.List<CMsgServerToGCMatchStateHistory.PlayerState>();

        [global::ProtoBuf.ProtoMember(3, Name = @"tower_health_pct")]
        public uint[] TowerHealthPcts { get; set; }

        [global::ProtoBuf.ProtoMember(4, Name = @"barracks_health_pct")]
        public uint[] BarracksHealthPcts { get; set; }

        [global::ProtoBuf.ProtoMember(5, Name = @"ancient_health_pct")]
        public uint AncientHealthPct
        {
            get => __pbn__AncientHealthPct.GetValueOrDefault();
            set => __pbn__AncientHealthPct = value;
        }
        public bool ShouldSerializeAncientHealthPct() => __pbn__AncientHealthPct != null;
        public void ResetAncientHealthPct() => __pbn__AncientHealthPct = null;
        private uint? __pbn__AncientHealthPct;

        [global::ProtoBuf.ProtoMember(6, Name = @"glyph_cooldown")]
        public uint GlyphCooldown
        {
            get => __pbn__GlyphCooldown.GetValueOrDefault();
            set => __pbn__GlyphCooldown = value;
        }
        public bool ShouldSerializeGlyphCooldown() => __pbn__GlyphCooldown != null;
        public void ResetGlyphCooldown() => __pbn__GlyphCooldown = null;
        private uint? __pbn__GlyphCooldown;

        [global::ProtoBuf.ProtoMember(7, Name = @"kills")]
        public uint Kills
        {
            get => __pbn__Kills.GetValueOrDefault();
            set => __pbn__Kills = value;
        }
        public bool ShouldSerializeKills() => __pbn__Kills != null;
        public void ResetKills() => __pbn__Kills = null;
        private uint? __pbn__Kills;

        [global::ProtoBuf.ProtoMember(8, Name = @"creep_distance_safe")]
        public uint CreepDistanceSafe
        {
            get => __pbn__CreepDistanceSafe.GetValueOrDefault();
            set => __pbn__CreepDistanceSafe = value;
        }
        public bool ShouldSerializeCreepDistanceSafe() => __pbn__CreepDistanceSafe != null;
        public void ResetCreepDistanceSafe() => __pbn__CreepDistanceSafe = null;
        private uint? __pbn__CreepDistanceSafe;

        [global::ProtoBuf.ProtoMember(9, Name = @"creep_distance_mid")]
        public uint CreepDistanceMid
        {
            get => __pbn__CreepDistanceMid.GetValueOrDefault();
            set => __pbn__CreepDistanceMid = value;
        }
        public bool ShouldSerializeCreepDistanceMid() => __pbn__CreepDistanceMid != null;
        public void ResetCreepDistanceMid() => __pbn__CreepDistanceMid = null;
        private uint? __pbn__CreepDistanceMid;

        [global::ProtoBuf.ProtoMember(10, Name = @"creep_distance_off")]
        public uint CreepDistanceOff
        {
            get => __pbn__CreepDistanceOff.GetValueOrDefault();
            set => __pbn__CreepDistanceOff = value;
        }
        public bool ShouldSerializeCreepDistanceOff() => __pbn__CreepDistanceOff != null;
        public void ResetCreepDistanceOff() => __pbn__CreepDistanceOff = null;
        private uint? __pbn__CreepDistanceOff;

    }

    [global::ProtoBuf.ProtoContract()]
    public partial class MatchState : global::ProtoBuf.IExtensible
    {
        private global::ProtoBuf.IExtension __pbn__extensionData;
        global::ProtoBuf.IExtension global::ProtoBuf.IExtensible.GetExtensionObject(bool createIfMissing)
            => global::ProtoBuf.Extensible.GetExtensionObject(ref __pbn__extensionData, createIfMissing);

        [global::ProtoBuf.ProtoMember(1, Name = @"game_time")]
        public uint GameTime
        {
            get => __pbn__GameTime.GetValueOrDefault();
            set => __pbn__GameTime = value;
        }
        public bool ShouldSerializeGameTime() => __pbn__GameTime != null;
        public void ResetGameTime() => __pbn__GameTime = null;
        private uint? __pbn__GameTime;

        [global::ProtoBuf.ProtoMember(2, Name = @"radiant_state")]
        public CMsgServerToGCMatchStateHistory.TeamState RadiantState { get; set; }

        [global::ProtoBuf.ProtoMember(3, Name = @"dire_state")]
        public CMsgServerToGCMatchStateHistory.TeamState DireState { get; set; }

    }

}
#pragma warning restore CS0612, CS0618, CS1591, CS3021, CS8981, IDE0079, IDE1006, RCS1036, RCS1057, RCS1085, RCS1192
