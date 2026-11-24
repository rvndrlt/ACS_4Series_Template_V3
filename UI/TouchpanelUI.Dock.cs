// Dock / battery state for TSR-310 remotes and TST-1080 panels, written to the usage log.
//
// WHY (2026-10-25): the Family Room TV (display 4) came on at 03:05 from a TSR-310 source press.
// The usage log showed the remote online and the press a normal 234 ms tap, but not whether the
// remote was sitting in its dock or in someone's hand. Lifting a docked remote produces no
// online/offline line (it is already awake on the dock), so "picked up, then pressed" and
// "pressed while docked" looked identical. These lines separate them:
//
//   UNDOCKED a few seconds before a TSR PRESS   -> someone picked it up and pressed it
//   TSR PRESS (docked), UNDOCKED later          -> pressed while in the dock
//   TSR PRESS (docked), no UNDOCKED             -> nobody picked it up: the suspicious case
//
// Both panel classes expose the same Tsr310BatteryReservedSigs (DockPowerStatusFeedback,
// BatteryLevelFeedback). UNVERIFIED on hardware as of writing: that DockPowerStatusFeedback
// follows the remote being lifted off the dock (the SDK names it "status of the Dock Power").
// First test after loading: lift a remote and look for the UNDOCKED line.

using System;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using Crestron.SimplSharpPro.UI;

namespace ACS_4Series_Template_V3.UI
{
    public partial class TouchpanelUI
    {
        private Tsr310BatteryReservedSigs _batterySigs;
        private bool? _lastDocked;

        /// <summary>
        /// Calls Use() on the battery extender and subscribes to it. MUST run before
        /// UserInterface.Register(), like every other extender. No-op on other panel types.
        /// </summary>
        private void SetupDockExtender()
        {
            try
            {
                if (this.UserInterface is Tsr310 tsr) { _batterySigs = tsr.ExtenderBatteryReservedSigs; }
                else if (this.UserInterface is Tst1080 tst) { _batterySigs = tst.ExtenderBatteryReservedSigs; }
                if (_batterySigs == null) return;

                _batterySigs.Use();
                _batterySigs.DeviceExtenderSigChange += this.BatterySigChange;
            }
            catch (Exception ex)
            {
                CrestronConsole.PrintLine(LogHeader + "TP-{0} battery/dock extender unavailable: {1}", this.Number, ex.Message);
                _batterySigs = null;
            }
        }

        private void TeardownDockExtender()
        {
            if (_batterySigs != null) { _batterySigs.DeviceExtenderSigChange -= this.BatterySigChange; }
            _batterySigs = null;
        }

        private void BatterySigChange(DeviceExtender currentDevice, SigEventArgs args)
        {
            try
            {
                if (_batterySigs == null || args.Event != eSigEvent.BoolChange
                    || args.Sig != _batterySigs.DockPowerStatusFeedback) return;

                bool docked = args.Sig.BoolValue;
                // The panel re-reports its dock state on every reconnect, and a TSR-310 reconnects
                // dozens of times a day - log transitions only. The first report after boot is
                // logged too, so the file always has a starting state.
                if (_lastDocked == docked) return;
                bool first = !_lastDocked.HasValue;
                _lastDocked = docked;
                if (!first) NoteTsrActivity(0, docked ? "put in the dock" : "lifted from the dock");

                _parent.UsageNote(string.Format("{0} {1} | battery {2}%{3}",
                    docked ? "DOCKED    " : "UNDOCKED  ",
                    _parent.PanelLabel(this.Number),
                    _batterySigs.BatteryLevelFeedback.UShortValue,
                    first ? " (first report since program start)" : ""));
            }
            catch (Exception ex)
            {
                ErrorLog.Error("[USAGE] dock state not logged for TP-{0}: {1}", this.Number, ex.Message);
            }
        }

        /// <summary>", docked, battery 84%" for the TSR PRESS / RELEASE lines; "" on panels without a dock.</summary>
        private string DockStateText()
        {
            try
            {
                if (_batterySigs == null) return "";
                return string.Format(", {0}, battery {1}%",
                    _batterySigs.DockPowerStatusFeedback.BoolValue ? "docked" : "undocked",
                    _batterySigs.BatteryLevelFeedback.UShortValue);
            }
            catch
            {
                return "";
            }
        }
    }
}
