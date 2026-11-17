using System;
using Crestron.SimplSharp;

namespace ACS_4Series_Template_V3
{
    public partial class ControlSystem
    {
        #region Console Commands

        /// <summary>
        /// Live tuning for the IR volume tap length, so it can be swept against a real TV without a
        /// reloadjson between each value. Applies to every NVX receiver at once and is deliberately
        /// NOT persisted - once a good value is found, put it in the config as volumeTapMs.
        /// </summary>
        public void IrTapCommand(string parms)
        {
            parms = (parms ?? string.Empty).Trim();

            if (parms == "?" || parms.Length == 0)
            {
                CrestronConsole.ConsoleCommandResponse(
                    "irtap <ms>   set IR volume tap length live (1-2000)\n\r" +
                    "irtap off    go back to the config value\n\r" +
                    "Current override: {0}\n\r",
                    DmReceiver.DmNVXreceiver.TapMsOverride == 0
                        ? "none (using config volumeTapMs)"
                        : DmReceiver.DmNVXreceiver.TapMsOverride + "ms");
                return;
            }

            if (parms.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                DmReceiver.DmNVXreceiver.TapMsOverride = 0;
                CrestronConsole.ConsoleCommandResponse("irtap override cleared - using config volumeTapMs\n\r");
                return;
            }

            ushort ms;
            if (!ushort.TryParse(parms, out ms) || ms == 0 || ms > 2000)
            {
                CrestronConsole.ConsoleCommandResponse("irtap: give a number 1-2000, or 'off'\n\r");
                return;
            }

            DmReceiver.DmNVXreceiver.TapMsOverride = ms;
            CrestronConsole.ConsoleCommandResponse("irtap override = {0}ms for all NVX receivers\n\r", ms);
        }

        public void ReinitializeSystem(string parms)
        {
            if (parms == "?")
            {
                CrestronConsole.ConsoleCommandResponse("reloadjson\n\r\treloads the configuration from the json file.\n\r");
            }
            else
            {
                InitializeSystem();
            }
        }

        public void TestingPageNumber(string parms)
        {
            ushort pageNum = 0;
            if (parms == "?")
            {
                foreach (var tp in manager.touchpanelZ)
                {
                    CrestronConsole.PrintLine("TP-{0} page {1}", tp.Value.Number, tp.Value.CurrentPageNumber);
                }
            }
            else
            {
                if (parms == "1") { pageNum = 1; }
                else if (parms == "2") { pageNum = 2; }
                foreach (var tp in manager.touchpanelZ)
                {
                    tp.Value.CurrentPageNumber = pageNum;
                }
                CrestronConsole.PrintLine("set all panels to page {0}", pageNum);
            }
        }

        public void BackupConfigNow(string parms)
        {
            if (parms == "?")
            {
                CrestronConsole.ConsoleCommandResponse("backupconfig\n\r\tback up the current config to removable media (USB/SD) now.\n\r");
                return;
            }

            if (ConfigBackup == null)
            {
                CrestronConsole.PrintLine("config backup manager not started yet");
                return;
            }
            string result = ConfigBackup.RunBackupNow();
            CrestronConsole.PrintLine("backup result: {0}", result);
        }

        // Master gate for the chatty per-panel / per-press diagnostic traces: menu and
        // page/source/music descriptors, panel startup, HMZDIAG, LightsS2 + ShadesS2 slot
        // traces, ch5-video play gate. OFF by default - at 19 panels the menuCommand
        // broadcast alone is 361 lines of boot spam that buries genuine errors. Turn it on
        // before reproducing a routing/slot problem, off again afterwards.
        public void EnableLogging(string parms)
        {
            parms = (parms ?? string.Empty).Trim().ToLower();

            if (parms == "?")
            {
                CrestronConsole.ConsoleCommandResponse("logging on\n\r\tverbose diagnostics on\n\rlogging off\n\r\tverbose diagnostics off\n\rlogging\n\r\treport current state\n\r");
            }
            else if (parms == "on")
            {
                logging = true;
                CrestronConsole.PrintLine("logging enabled");
            }
            else if (parms == "off")
            {
                logging = false;
                CrestronConsole.PrintLine("logging disabled");
            }
            else
            {
                CrestronConsole.PrintLine("logging is {0}", logging ? "on" : "off");
            }
        }

        /// <summary>
        /// What the shades link is carrying for the Shades buttons' status text.
        /// "shadestatus log on|off" prints each room summary as it arrives.
        /// </summary>
        public void ShadeStatusCommand(string parms)
        {
            if (shadesScenario2Control == null)
            {
                CrestronConsole.PrintLine("shades scenario 2 is not configured");
                return;
            }
            foreach (string line in shadesScenario2Control.Describe(parms).Split('\n'))
                CrestronConsole.PrintLine("{0}", line.TrimEnd('\r'));
        }

        /// <summary>
        /// Run a console command in the Lutron lighting program, whose own commands only register
        /// when it is in slot 1. Relayed over the shades EISC; "lutron help" lists them.
        /// </summary>
        public void LutronRelayCommand(string parms)
        {
            if (shadesScenario2Control == null)
            {
                CrestronConsole.PrintLine("shades scenario 2 is not configured - the relay rides the shades EISC");
                return;
            }
            CrestronConsole.PrintLine("{0}", shadesScenario2Control.SendRemoteCommand(
                string.IsNullOrEmpty(parms) ? "help" : parms));
        }

        public void ReportHVAC(string parms)
        {
            foreach (var rm in manager.RoomZ)
            {
                CrestronConsole.PrintLine("{0} {1}", rm.Value.Name, rm.Value.CurrentTemperature);
            }
        }

        public void numFloors(string parms)
        {
            if (manager.touchpanelZ[1].HTML_UI)
            {
            }
            else
            {
                manager.touchpanelZ[1].UserInterface.SmartObjects[3].UShortInput[4].UShortValue = Convert.ToUInt16(parms);
            }
            CrestronConsole.PrintLine("setting floors to {0}", Convert.ToUInt16(parms));
        }

        public void numZones(string parms)
        {
            if (manager.touchpanelZ[1].HTML_UI)
            {
            }
            else
            {
                manager.touchpanelZ[1].UserInterface.SmartObjects[4].UShortInput[1].UShortValue = Convert.ToUInt16(parms);
                manager.touchpanelZ[1].UserInterface.SmartObjects[4].UShortInput[2].UShortValue = Convert.ToUInt16(parms);
                manager.touchpanelZ[1].UserInterface.SmartObjects[4].UShortInput[3].UShortValue = Convert.ToUInt16(parms);
            }
            CrestronConsole.PrintLine("setting zones to {0}", Convert.ToUInt16(parms));
        }

        public void ReportQuickAction(string parms)
        {
            CrestronConsole.PrintLine("quick");
            ushort preset = Convert.ToUInt16(parms);
            CrestronConsole.PrintLine("{0}", quickActionXML.PresetName[preset - 1]);
        }

        public void TestWriteXML(string parms)
        {
            this.quickActionXML.PresetName[2] = Convert.ToString(parms);
            //not implemented
        }

        public void ReportIP(string parms)
        {
            CrestronConsole.PrintLine("ipaddress {0} httpPort {1} httpsPort {2}", IPaddress, httpPort, httpsPort);
        }

        public void ReportHome(string parms)
        {
            CrestronConsole.PrintLine("url {0}", string.Format("https://{0}:{1}/HOME.JPG", IPaddress, httpsPort));
        }

        /// <summary>
        /// Drives the hourly memory trace (Diagnostics/RamMonitor.cs).
        ///   ramlog          take a sample right now and write it to the error log
        ///   ramlog 15       restart the sampler on a 15 minute interval
        ///   ramlog off      stop sampling
        ///   ramlog on       restart on the default 60 minute interval
        /// Read the results with `err` and grep for [RAM].
        /// </summary>
        public void RamLogCommand(string parms)
        {
            if (RamMonitor == null)
            {
                CrestronConsole.PrintLine("ram monitor not started");
                return;
            }

            string arg = (parms ?? string.Empty).Trim().ToLower();

            if (arg == "?")
            {
                CrestronConsole.ConsoleCommandResponse(
                    "ramlog\n\r\tsample RAM now and write it to the error log\n\r" +
                    "ramlog <minutes>\n\r\trestart the hourly sampler on this interval\n\r" +
                    "ramlog on|off\n\r\tstart on the default 60 min interval, or stop\n\r" +
                    "\n\rRead the samples with 'err' and look for [RAM].\n\r");
                return;
            }

            if (arg == "off")
            {
                RamMonitor.Stop();
                CrestronConsole.PrintLine("ram monitor stopped");
                return;
            }

            if (arg == "on")
            {
                RamMonitor.Start();
                CrestronConsole.PrintLine("ram monitor started, interval 60 min");
                return;
            }

            if (arg.Length > 0)
            {
                int minutes;
                if (!int.TryParse(arg, out minutes) || minutes <= 0)
                {
                    CrestronConsole.PrintLine("usage: ramlog | ramlog <minutes> | ramlog on | ramlog off");
                    return;
                }
                RamMonitor.Start((long)minutes * 60 * 1000);
                CrestronConsole.PrintLine("ram monitor started, interval {0} min", minutes);
                return;
            }

            // No argument: one-off sample, leaving the interval timer alone.
            RamMonitor.Sample("manual");
            CrestronConsole.PrintLine("sample written to the error log - read it with 'err'");
        }

        public void QueryLights(string parms)
        {
            foreach (var rm in manager.RoomZ)
            {
                if (rm.Value.LightsID > 0)
                {
                    CrestronConsole.PrintLine("querying lights {0} offBool{1} {2}", rm.Value.Name, rm.Value.LightsAreOff, rm.Value.LightStatusText);
                }
            }
        }

        /// <summary>
        /// What the barcoAlchemy relay currently believes. The DCI page has three separate ways
        /// to be dark — the EISC down, no theater room derived from the config, or no panel
        /// currently in one — and all three look identical from the panel.
        /// </summary>
        public void ReportAlchemy(string parms)
        {
            if (alchemyRelay == null)
            {
                CrestronConsole.PrintLine("alchemy relay: not constructed");
                return;
            }
            CrestronConsole.PrintLine("alchemy relay:");
            CrestronConsole.PrintLine(alchemyRelay.Describe());
        }

        /// <summary>
        /// alchemyoverlay warm|cool|off [tp] — force the theater warming/cooling overlay onto the
        /// HTML panels without waiting on the projector, and without the room gate.
        /// </summary>
        public void ForceAlchemyOverlay(string parms)
        {
            if (alchemyRelay == null)
            {
                CrestronConsole.PrintLine("alchemy relay: not constructed");
                return;
            }

            var parts = (parms ?? string.Empty).Trim().Split(' ');
            string which = parts.Length > 0 ? parts[0].Trim().ToLower() : string.Empty;
            if (which != "warm" && which != "cool" && which != "off")
            {
                CrestronConsole.PrintLine("usage: alchemyoverlay warm|cool|off [tp]");
                return;
            }

            ushort onlyTp = 0;
            if (parts.Length > 1 && !string.IsNullOrEmpty(parts[1].Trim()))
            {
                try { onlyTp = ushort.Parse(parts[1].Trim()); }
                catch { CrestronConsole.PrintLine("'{0}' is not a panel number", parts[1]); return; }
            }

            CrestronConsole.PrintLine(alchemyRelay.ForceOverlay(which, onlyTp));
        }

        /// <summary>Re-reads \NVRAM\alchemyConfig.json without a program restart.</summary>
        public void ReloadAlchemyConfig(string parms)
        {
            if (alchemyRelay == null)
            {
                CrestronConsole.PrintLine("alchemy relay: not constructed");
                return;
            }
            CrestronConsole.PrintLine(alchemyRelay.ReloadConfig());
        }

        /// <summary>
        /// barcotestmode          - theater test mode on for an hour: barcoAlchemy refuses every
        ///                          dowser open (and shuts one a macro opens), so the projector
        ///                          can be powered on and off with no image on the screen
        /// barcotestmode exit     - end it now
        /// barcotestmode status   - what barcoAlchemy reports
        /// Lives here because barcoAlchemy's own console commands do not answer in its slot.
        /// </summary>
        public void BarcoTestModeCommand(string parms)
        {
            if (alchemyRelay == null)
            {
                CrestronConsole.PrintLine("alchemy relay: not constructed");
                return;
            }

            string arg = (parms ?? string.Empty).Trim().ToLower();
            switch (arg)
            {
                case "":
                case "on":
                case "enter":
                    CrestronConsole.PrintLine(alchemyRelay.SetTestMode(true));
                    break;
                case "exit":
                case "off":
                    CrestronConsole.PrintLine(alchemyRelay.SetTestMode(false));
                    break;
                case "status":
                    CrestronConsole.PrintLine("barcoAlchemy test mode: " + alchemyRelay.DescribeTestMode());
                    break;
                default:
                    CrestronConsole.PrintLine("usage: barcotestmode [exit|status]");
                    break;
            }
        }

        #endregion
    }
}
