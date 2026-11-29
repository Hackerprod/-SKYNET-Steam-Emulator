using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamVideo (STEAMVIDEO_INTERFACE_V001, V002, V007). Follows the legacy steam_api SteamVideo (tag legacy-steam-api): nobody is ever broadcasting,
/// GetVideoURL / GetOPFSettings do nothing. The out parameters are written so the caller does not read garbage: IsBroadcasting stores 0 viewers,
/// GetOPFStringForApp stores size 0 and an empty string. r[0] = this.
/// </summary>
internal static class SteamVideo
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "IsBroadcasting": return (o, r) => { if (r[1] != 0) Marshal.WriteInt32((IntPtr)r[1], 0); return 0; };
            case "GetOPFStringForApp": return (o, r) =>
            {
                if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], 0);
                if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], 0);
                return 0;
            };
        }
        return null;
    }
}
