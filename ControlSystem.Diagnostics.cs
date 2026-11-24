using System;
using System.Linq;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronIO;

namespace ACS_4Series_Template_V3
{
    /// <summary>
    /// Console commands for the 2026-11-19 lock-up diagnostics: `diag` (the handler flight
    /// recorder in this program) and `wdog` (the ACSWatchdog program in another slot).
    ///
    /// `wdog` lives here, not in the watchdog, because on these CP4s only slot 1 answers program
    /// console commands. The two programs share files under \user\watchdog\, which is how the
    /// kill switch and the latch reset reach the watchdog.
    /// </summary>
    public partial class ControlSystem
    {
        private void DiagCommand(string parms)
        {
            string p = (parms ?? "").Trim().ToLowerInvariant();
            if (p == "dump")
            {
                Diagnostics.DispatchMonitor.DumpNow();
                CrestronConsole.ConsoleCommandResponse("diag: in-flight list and last {0} handler calls written to the diag file\r\n",
                    Diagnostics.DispatchMonitor.RingSize);
                return;
            }
            CrestronConsole.ConsoleCommandResponse("{0}\r\n", Diagnostics.DispatchMonitor.Status());
            if (watchdogLink != null) CrestronConsole.ConsoleCommandResponse("{0}\r\n", watchdogLink.Status());
        }

        private void WatchdogCommand(string parms)
        {
            string p = (parms ?? "").Trim().ToLowerInvariant();
            string dir = Diagnostics.WatchdogFiles.Dir;
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                if (p == "off")
                {
                    Diagnostics.WatchdogFiles.WriteText(Diagnostics.WatchdogFiles.Disabled,
                        "Disabled from App01 console at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n");
                    CrestronConsole.ConsoleCommandResponse("wdog: OFF. The watchdog keeps logging but will not restart anything until 'wdog on'.\r\n");
                    return;
                }
                if (p == "on")
                {
                    if (File.Exists(Diagnostics.WatchdogFiles.Disabled)) File.Delete(Diagnostics.WatchdogFiles.Disabled);
                    CrestronConsole.ConsoleCommandResponse("wdog: ON. Restarts allowed again, within the caps.\r\n");
                    return;
                }
                if (p == "clear")
                {
                    if (File.Exists(Diagnostics.WatchdogFiles.Latched)) File.Delete(Diagnostics.WatchdogFiles.Latched);
                    if (File.Exists(Diagnostics.WatchdogFiles.Restarts)) File.Delete(Diagnostics.WatchdogFiles.Restarts);
                    CrestronConsole.ConsoleCommandResponse("wdog: latch and restart history cleared. The caps start fresh.\r\n");
                    return;
                }
                if (p.StartsWith("schedule"))
                {
                    // Scheduled reboot (ACSWatchdog): Mondays 04:45 when the processor has been
                    // up at least N days. 5 = weekly, 8 = every other Monday (never > 14 days up).
                    string arg = p.Substring(8).Trim();
                    string file = Diagnostics.WatchdogFiles.Scheduled;
                    int days;
                    if (arg == "off")
                    {
                        if (File.Exists(file)) File.Delete(file);
                        CrestronConsole.ConsoleCommandResponse("wdog: scheduled reboot OFF.\r\n");
                    }
                    else if (int.TryParse(arg, out days) && days >= 2 && days <= 30)
                    {
                        Diagnostics.WatchdogFiles.WriteText(file, days + "\n");
                        CrestronConsole.ConsoleCommandResponse(
                            "wdog: scheduled reboot ON - Mondays 04:45 if the processor has been up at least {0} days ({1}).\r\n",
                            days, days <= 7 ? "every Monday" : days <= 14 ? "every other Monday" : "less often");
                    }
                    else if (arg.Length == 0)
                    {
                        CrestronConsole.ConsoleCommandResponse("scheduled reboot: {0}\r\n", File.Exists(file)
                            ? "ON, minimum uptime " + Diagnostics.WatchdogFiles.ReadText(file).Trim() + " days"
                            : "off");
                    }
                    else
                    {
                        CrestronConsole.ConsoleCommandResponse("usage: wdog schedule <days 2-30> | wdog schedule off   (5 = weekly, 8 = every other Monday)\r\n");
                    }
                    return;
                }
                if (p.Length > 0 && p != "status")
                {
                    CrestronConsole.ConsoleCommandResponse("usage: wdog | wdog off | wdog on | wdog clear | wdog schedule <days>|off\r\n");
                    return;
                }

                if (watchdogLink != null) CrestronConsole.ConsoleCommandResponse("{0}\r\n", watchdogLink.Status());
                CrestronConsole.ConsoleCommandResponse("kill switch: {0}\r\n",
                    File.Exists(Diagnostics.WatchdogFiles.Disabled) ? "OFF (wdog on to re-enable)" : "on");
                CrestronConsole.ConsoleCommandResponse("latch: {0}\r\n",
                    File.Exists(Diagnostics.WatchdogFiles.Latched) ? "LATCHED - caps reached, no more restarts until 'wdog clear'" : "not latched");
                CrestronConsole.ConsoleCommandResponse("scheduled reboot: {0}\r\n",
                    File.Exists(Diagnostics.WatchdogFiles.Scheduled)
                        ? "ON, Mondays 04:45, minimum uptime " + Diagnostics.WatchdogFiles.ReadText(Diagnostics.WatchdogFiles.Scheduled).Trim() + " days"
                        : "off ('wdog schedule 5' = weekly, 'wdog schedule 8' = every other Monday)");
                if (File.Exists(Diagnostics.WatchdogFiles.Status))
                {
                    CrestronConsole.ConsoleCommandResponse("--- watchdog status file ---\r\n{0}\r\n",
                        Diagnostics.WatchdogFiles.ReadText(Diagnostics.WatchdogFiles.Status).Replace("\n", "\r\n"));
                }
                else
                {
                    CrestronConsole.ConsoleCommandResponse("no status file at {0} - is ACSWatchdog loaded?\r\n", Diagnostics.WatchdogFiles.Status);
                }
            }
            catch (Exception ex)
            {
                CrestronConsole.ConsoleCommandResponse("wdog: {0}\r\n", ex.Message);
            }
        }
    }
}

namespace ACS_4Series_Template_V3.Diagnostics
{
    /// <summary>
    /// Files shared with ACSWatchdog (Watchdog/WatchdogFiles.cs has the same names; keep them
    /// in step). All under \user\watchdog\, which every slot can read and write.
    /// </summary>
    public static class WatchdogFiles
    {
        public static string Dir
        {
            get
            {
                try { return string.Format(@"{0}/User/watchdog", Directory.GetApplicationRootDirectory()); }
                catch { return "/user/watchdog"; }
            }
        }
        public static string Disabled { get { return Dir + "/DISABLED"; } }
        public static string Latched { get { return Dir + "/LATCHED"; } }
        public static string Restarts { get { return Dir + "/restarts.txt"; } }
        public static string Status { get { return Dir + "/status.txt"; } }
        public static string Scheduled { get { return Dir + "/SCHEDULED_REBOOT"; } }

        // Crestron's FileStream only, never System.IO.File: System.IO takes "/User" literally,
        // which on a CP4 is a different, root-owned folder than the /user that Crestron maps it to.
        public static void WriteText(string path, string text)
        {
            using (var fs = new FileStream(path, FileMode.Create))
            using (var w = new StreamWriter(fs, System.Text.Encoding.UTF8))
            {
                w.Write(text);
            }
        }

        public static string ReadText(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open))
            using (var r = new StreamReader(fs, System.Text.Encoding.UTF8))
            {
                return r.ReadToEnd();
            }
        }
    }
}
