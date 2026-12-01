using System.Net;
using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// First line of a relayed connection: <c>SKYNETRELAY 1 &lt;ip|-&gt; &lt;port&gt; &lt;host|-&gt; &lt;session|-&gt; &lt;pid&gt;\n</c>,
/// single-space separated, at most 512 bytes. The game's stream follows unchanged; the server never replies.
/// </summary>
public sealed record NetRelayPreamble(IPAddress? Ip, int Port, string? Host, string? Session, int Pid)
{
    public const int MaxLength = 512;

    public static string Format(string? ip, int port, string? host, string? session, int pid)
    {
        return $"SKYNETRELAY 1 {ip ?? "-"} {port} {host ?? "-"} {session ?? "-"} {pid}\n";
    }

    public static bool TryParse(string line, out NetRelayPreamble? preamble)
    {
        preamble = null;
        if (line.EndsWith('\n'))
        {
            line = line[..^1];
        }

        var parts = line.Split(' ');
        if (parts.Length != 7 || parts[0] != "SKYNETRELAY" || parts[1] != "1")
        {
            return false;
        }

        IPAddress? ip = null;
        if (parts[2] != "-" && !IPAddress.TryParse(parts[2], out ip))
        {
            return false;
        }

        if (!int.TryParse(parts[3], out var port) || port < 1 || port > 65535)
        {
            return false;
        }

        string? host = null;
        if (parts[4] != "-")
        {
            if (!CaptureStore.IsName(parts[4], 255))
            {
                return false;
            }

            host = parts[4];
        }

        if (ip == null && host == null)
        {
            return false;
        }

        // A session that does not match the grammar is treated as "-" (recorded under the date folder).
        string? session = parts[5] != "-" && CaptureStore.IsValidSession(parts[5]) ? parts[5] : null;
        _ = int.TryParse(parts[6], out var pid);
        preamble = new NetRelayPreamble(ip, port, host, session, pid);
        return true;
    }

    /// <summary>Reads the preamble one byte at a time so no byte of the game's stream is consumed. Null when missing or malformed.</summary>
    public static async Task<NetRelayPreamble?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(96);
        var one = new byte[1];
        while (bytes.Count < MaxLength)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(one, 0, 1, ct);
            }
            catch (Exception)
            {
                return null;
            }

            if (n == 0)
            {
                return null;
            }

            bytes.Add(one[0]);
            if (one[0] == (byte)'\n')
            {
                var line = Encoding.ASCII.GetString(bytes.ToArray());
                return TryParse(line, out var p) ? p : null;
            }
        }

        return null;
    }
}
