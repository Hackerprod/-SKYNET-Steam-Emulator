using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>Counters of the shim, written as one `shim stats:` line per minute (see ShimImports.MaybeLogStats). Plain static longs, Interlocked.Increment from the thunks.</summary>
internal static class ShimStats
{
    public static long Iat;                                   // IAT slots patched
    public static long LoadFake, LoadPass, ModFake, ModPass, GpaFake, GpaPass, GpaNull, GpaUnknown, GpaRuntimeResolved, BpNull;
    public static long RegOpenFake, RegOpenPass, RegQueryFake, RegQueryPass, RegQueryMiss, RegCloseFake, RegClosePass;
    public static long FileFake, FilePass, FreeFake, FreePass, ShellBlocked;
    public static long BGetPoll, BGetDeliver, GetRes, Warn;
    public static long Faults, Collisions;                    // exceptions caught in a thunk/export; a real handle equal to a fake constant
    public static long ExpCreate, ExpFreeCb, ExpRelTls, ExpKnown, ExpMissing, ExpHsUser, IfaceNoSpec;   // calls of the fake steamclient exports other than BGetCallback/GetAPICallResult
    public static long RealMod, RealReg;                      // last real module handle / registry handle the thunks passed through (collision sampling)

    public static void Reset()
    {
        LoadFake = LoadPass = ModFake = ModPass = GpaFake = GpaPass = GpaNull = GpaUnknown = GpaRuntimeResolved = BpNull = 0;
        RegOpenFake = RegOpenPass = RegQueryFake = RegQueryPass = RegQueryMiss = RegCloseFake = RegClosePass = 0;
        FileFake = FilePass = FreeFake = FreePass = ShellBlocked = 0;
        BGetPoll = BGetDeliver = GetRes = Warn = 0;
        Faults = Collisions = ExpCreate = ExpFreeCb = ExpRelTls = ExpKnown = ExpMissing = ExpHsUser = IfaceNoSpec = 0;
    }

    public static long RegPass => RegOpenPass + RegQueryPass + RegClosePass;

    public static string Line() =>
        "iat=" + Iat + " reg_pass=" + RegPass + " (open=" + RegOpenPass + " query=" + RegQueryPass + " close=" + RegClosePass + ")"
        + " reg_fake=" + RegOpenFake + "/" + RegQueryFake + "/" + RegCloseFake + " reg_query_miss=" + RegQueryMiss
        + " loadlib=" + LoadFake + "f/" + LoadPass + "p getmod=" + ModFake + "f/" + ModPass + "p free=" + FreeFake + "f/" + FreePass + "p file=" + FileFake + "f/" + FilePass + "p"
        + " gpa=" + GpaFake + "f/" + GpaPass + "p null=" + GpaNull + " unknown=" + GpaUnknown + " runtime_resolved=" + GpaRuntimeResolved + " bp_null=" + BpNull
        + " shellexec_blocked=" + ShellBlocked
        + " bgetcb_poll=" + BGetPoll + " deliver=" + BGetDeliver + " getres=" + GetRes
        + " exp_create=" + ExpCreate + " exp_freecb=" + ExpFreeCb + " exp_reltls=" + ExpRelTls + " exp_known=" + ExpKnown + " exp_missing=" + ExpMissing + " exp_hsuser=" + ExpHsUser
        + " iface_nospec=" + IfaceNoSpec + " q_max=" + Hub.QMax + " q_depth=" + Hub.Depth + " q_drop=" + Hub.QDrop + " q_noreader=" + Hub.QNoReader
        + " faults=" + Faults + " collisions=" + Collisions + " real_mod=0x" + RealMod.ToString("X") + " real_reg=0x" + RealReg.ToString("X") + " SHIM-WARN=" + Warn;
}
