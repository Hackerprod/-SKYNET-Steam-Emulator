using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

// NetProbe32 <host> [<host> ...] [--port N] [--out FILE]   (--out: the lines are also written to FILE, for a launch without a console)
// For each host: resolve it (Dns.GetHostAddresses), connect with a blocking Socket, send a plain HTTP/1.0 GET, print the local view
// ("host ip:port -> status line"). Under the x86 hook with a relay host list, a claimed host goes to the relay (the server records its flow), any other host is untouched.
internal static class Program
{
    private static int Main(string[] args)
    {
        var port = 80; var hosts = new System.Collections.Generic.List<string>();
        string outFile = null;
        for (var i = 0; i < args.Length; i++) if (args[i] == "--port" && i + 1 < args.Length) port = int.Parse(args[++i]); else if (args[i] == "--out" && i + 1 < args.Length) outFile = args[++i]; else hosts.Add(args[i]);
        Action<string> say = t => { Console.WriteLine(t); if (outFile != null) File.AppendAllText(outFile, t + "\r\n"); };
        var failures = 0;
        Console.WriteLine("NetProbe32 pid " + System.Diagnostics.Process.GetCurrentProcess().Id + " " + (IntPtr.Size * 8) + "-bit");
        foreach (var host in hosts)
        {
            try
            {
                var ip = Array.Find(Dns.GetHostAddresses(host), a => a.AddressFamily == AddressFamily.InterNetwork);
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    s.ReceiveTimeout = s.SendTimeout = 10000;
                    s.Connect(new IPEndPoint(ip, port));
                    s.Send(Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\nHost: " + host + "\r\nUser-Agent: NetProbe32\r\nConnection: close\r\n\r\n"));
                    var buf = new byte[512]; var n = s.Receive(buf);
                    var first = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n)).Split('\n')[0].Trim();
                    say(host + " " + ip + ":" + port + " peer=" + s.RemoteEndPoint + " -> " + first);
                }
            }
            catch (Exception ex) { failures++; say(host + " FAILED " + ex.GetType().Name + ": " + ex.Message); }
        }
        return failures;
    }
}
