using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace InjectSpike.NoOpEntry
{
    /// <summary>
    /// S1 throwaway stand-in for the real hook's static Entry(string) (plan-A17 S8, S1
    /// row). Called by SKYNET.Bootstrap(64|32).dll's native worker thread via
    /// ICLRRuntimeHost::ExecuteInDefaultAppDomain, exactly the call shape the real bridge
    /// (S2) will use to reach the unchanged HookEntryPoint. This stand-in only proves the
    /// handshake value and the CLR4-hosting/ready-event mechanics; it does nothing else.
    ///
    /// Logs to %SPIKE_OUT%\&lt;pid&gt;.bootstrap-managed.log (same SPIKE_OUT convention the
    /// existing InjectSpike.Driver/SpikeTarget32 harness already uses) so the driver's own
    /// log aggregation picks it up; falls back to no logging at all if SPIKE_OUT is unset
    /// (never the case for this harness, but keeps this assembly free of any assumption
    /// about a real game's own folder being writable).
    /// </summary>
    public static class EntryPoint
    {
        public static int Entry(string packedArgs)
        {
            int pid = Process.GetCurrentProcess().Id;
            string outDir = Environment.GetEnvironmentVariable("SPIKE_OUT");
            string logPath = string.IsNullOrEmpty(outDir) ? null : Path.Combine(outDir, pid + ".bootstrap-managed.log");
            void W(string m)
            {
                if (logPath == null) return;
                try { File.AppendAllText(logPath, "[" + DateTime.UtcNow.ToString("HH:mm:ss.fff") + "] " + m + Environment.NewLine); } catch { }
            }

            try
            {
                W("Entry() called. CLR=" + Environment.Version + " bitness=" + (IntPtr.Size * 8) + " packedArgs=[" + packedArgs + "]");

                string[] parts = (packedArgs ?? string.Empty).Split('|');
                if (logPath != null)
                {
                    try { File.WriteAllText(Path.Combine(outDir, pid + ".handshake.txt"), string.Join("\n", parts)); } catch { }
                }

                // Stand-in for the hook's infinite Main loop: start it on its own thread and
                // return promptly. S2's real bridge calls HookEntryPoint.Run (which already
                // calls SignalReady() then Main()) directly on this thread instead -- no
                // stand-in thread needed there (plan-A17 S2 point 3). This throwaway entry
                // keeps the spike's own shape since it is not the real bridge.
                var mainThread = new Thread(() => Thread.Sleep(Timeout.Infinite)) { IsBackground = true };
                mainThread.Start();
                W("stand-in Main loop started on its own thread, about to signal ready and return");

                // Signal the ready event the test driver (GameInjector, in a later slice)
                // already created before triggering this DLL -- same name/order the real
                // hook's SignalReady() already uses (Local\SKYNET_HOOK_READY_<pid>).
                string eventName = @"Local\SKYNET_HOOK_READY_" + pid;
                try
                {
                    if (EventWaitHandle.TryOpenExisting(eventName, out var ev))
                    {
                        ev.Set();
                        ev.Dispose();
                        W("ready event signalled: " + eventName);
                    }
                    else
                    {
                        W("ready event NOT found (harness did not pre-create it): " + eventName);
                    }
                }
                catch (Exception ex)
                {
                    W("signalling ready event failed: " + ex);
                }

                return 0;
            }
            catch (Exception ex)
            {
                W("EXCEPTION escaping Entry(): " + ex);
                throw;
            }
        }
    }
}
