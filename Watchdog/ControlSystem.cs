using System;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;

namespace ACSWatchdog
{
    /// <summary>
    /// ACSWatchdog: loads into any free slot except 1. All the logic is in Watchdog.cs; see README.md.
    /// </summary>
    public class ControlSystem : CrestronControlSystem
    {
        private Watchdog _watchdog;

        public ControlSystem() : base()
        {
            try
            {
                CrestronEnvironment.ProgramStatusEventHandler += OnProgramStatus;
                // EISCs must be created and registered in the constructor.
                _watchdog = new Watchdog(this);
            }
            catch (Exception e)
            {
                ErrorLog.Error("[WDOG] constructor failed: {0}", e.Message);
            }
        }

        public override void InitializeSystem()
        {
            try
            {
                if (InitialParametersClass.ApplicationNumber == Watchdog.TargetSlot)
                {
                    ErrorLog.Error("[WDOG] loaded into slot {0}, the slot it watches - refusing to run. Load it into another slot.", Watchdog.TargetSlot);
                    return;
                }
                if (_watchdog != null) _watchdog.Start();
            }
            catch (Exception e)
            {
                ErrorLog.Error("[WDOG] InitializeSystem failed: {0}", e.Message);
            }
        }

        private void OnProgramStatus(eProgramStatusEventType status)
        {
            if (status == eProgramStatusEventType.Stopping && _watchdog != null) _watchdog.Stop();
        }
    }
}
