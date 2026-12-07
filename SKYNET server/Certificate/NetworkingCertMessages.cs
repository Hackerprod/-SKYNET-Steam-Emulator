// The two protobuf messages NetworkingCertManager serializes. They live in their own file so the hot-loadable GC contracts DLL
// (GC/tools/DotaContracts) can compile them: the generated TypeScript contracts list every type of that DLL.
using System.ComponentModel;
using ProtoBuf;

namespace SKYNET_server.Certificate;

[ProtoContract(Name = @"CMsgSteamNetworkingIdentityLegacyBinary")]
internal sealed class SteamNetworkingIdentityLegacyBinaryMessage
{
    [ProtoMember(16, IsRequired = false, Name = @"steam_id", DataFormat = DataFormat.FixedSize)]
    [DefaultValue(default(ulong))]
    public ulong SteamId { get; set; }
}

[ProtoContract(Name = @"CMsgSteamDatagramCertificate")]
internal sealed class SteamDatagramCertificateMessage
{
    [ProtoMember(1, IsRequired = false, Name = @"key_type", DataFormat = DataFormat.TwosComplement)]
    [DefaultValue(EKeyType.INVALID)]
    public EKeyType KeyType { get; set; } = EKeyType.INVALID;

    [ProtoMember(2, IsRequired = false, Name = @"key_data", DataFormat = DataFormat.Default)]
    [DefaultValue(null)]
    public byte[]? KeyData { get; set; }

    [ProtoMember(4, IsRequired = false, Name = @"legacy_steam_id", DataFormat = DataFormat.FixedSize)]
    [DefaultValue(default(ulong))]
    public ulong LegacySteamId { get; set; }

    [ProtoMember(5, Name = @"gameserver_datacenter_ids", DataFormat = DataFormat.FixedSize)]
    public List<uint> GameServerDatacenterIds { get; set; } = new();

    [ProtoMember(8, IsRequired = false, Name = @"time_created", DataFormat = DataFormat.FixedSize)]
    [DefaultValue(default(uint))]
    public uint TimeCreated { get; set; }

    [ProtoMember(9, IsRequired = false, Name = @"time_expiry", DataFormat = DataFormat.FixedSize)]
    [DefaultValue(default(uint))]
    public uint TimeExpiry { get; set; }

    [ProtoMember(10, Name = @"app_ids", DataFormat = DataFormat.TwosComplement)]
    public List<uint> AppIds { get; set; } = new();

    [ProtoMember(11, IsRequired = false, Name = @"legacy_identity_binary", DataFormat = DataFormat.Default)]
    [DefaultValue(null)]
    public SteamNetworkingIdentityLegacyBinaryMessage? LegacyIdentityBinary { get; set; }

    [ProtoMember(12, IsRequired = false, Name = @"identity_string", DataFormat = DataFormat.Default)]
    [DefaultValue("")]
    public string IdentityString { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(stream, this);
        return stream.ToArray();
    }

    public enum EKeyType
    {
        INVALID = 0,

        ED25519 = 1
    }
}
