using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET_server.Services.Updates;

/// <summary>What the scan of the running processes found for one install folder.</summary>
public sealed record GameProcessScan(bool GameRunning, bool CannotVerify);

/// <summary>A seam so the self-check can fake the processes of the PC.</summary>
public interface IGameProcessProbe
{
    GameProcessScan Scan(string installRoot, string exeRelativePath);

    /// <summary>Is a process running whose image is exactly this exe? (unreadable processes named like it mean "cannot verify")</summary>
    GameProcessScan ScanProcess(string exePath);
}

/// <summary>
/// Real probe. Enumerates the processes and reads each image path with QueryFullProcessImageName (PROCESS_QUERY_LIMITED_INFORMATION:
/// Process.MainModule throws for protected processes). A process whose image lies inside the install folder means "running". A process
/// whose path cannot be read blocks the update only when it is named like the game (the system and idle pseudo-processes and protected
/// system services are never the game). Last, an exclusive open of the game exe: a running image refuses a write open.
/// </summary>
public sealed class WindowsGameProcessProbe : IGameProcessProbe
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder text, ref uint size);

    public GameProcessScan Scan(string installRoot, string exeRelativePath)
    {
        string root;
        string exe;
        try
        {
            root = Path.GetFullPath(installRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            exe = Path.GetFullPath(Path.Combine(installRoot, exeRelativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new GameProcessScan(false, true);
        }

        var exeStem = Path.GetFileNameWithoutExtension(exe);
        var running = false;
        var cannotVerify = false;
        if (OperatingSystem.IsWindows())
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var pid = process.Id;
                    if (pid is 0 or 4 || pid == Environment.ProcessId)
                    {
                        continue;
                    }

                    var path = TryImagePath(pid);
                    if (path == null)
                    {
                        string name;
                        try { name = process.ProcessName; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { continue; /* it exited meanwhile */ }
                        if (name.StartsWith(exeStem, StringComparison.OrdinalIgnoreCase))
                        {
                            cannotVerify = true;
                        }

                        continue;
                    }

                    if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        running = true;
                    }
                }
            }
        }

        if (!running && File.Exists(exe))
        {
            try
            {
                using var probe = new FileStream(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                running = true; // a running image refuses a write open
            }
            catch (UnauthorizedAccessException)
            {
                cannotVerify = true;
            }
        }

        return new GameProcessScan(running, cannotVerify);
    }

    public GameProcessScan ScanProcess(string exePath)
    {
        string full;
        try { full = Path.GetFullPath(exePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return new GameProcessScan(false, true); }
        var stem = Path.GetFileNameWithoutExtension(full);
        var running = false;
        var cannotVerify = false;
        if (OperatingSystem.IsWindows())
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    var pid = process.Id;
                    if (pid is 0 or 4 || pid == Environment.ProcessId)
                    {
                        continue;
                    }

                    var path = TryImagePath(pid);
                    if (path == null)
                    {
                        try { if (process.ProcessName.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) cannotVerify = true; }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* it exited meanwhile */ }
                        continue;
                    }

                    if (string.Equals(path, full, StringComparison.OrdinalIgnoreCase))
                    {
                        running = true;
                    }
                }
            }
        }

        return new GameProcessScan(running, cannotVerify);
    }

    private static string? TryImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var builder = new StringBuilder(1024);
            var size = (uint)builder.Capacity;
            return QueryFullProcessImageName(handle, 0, builder, ref size) ? builder.ToString(0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
