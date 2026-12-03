using System;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;

namespace ACSSlotRestart
{
    /// <summary>
    /// ACSSlotRestart: load into any free slot. All the logic is in SlotRestart.cs; see README.md.
    /// </summary>
    public class ControlSystem : CrestronControlSystem
    {
        private SlotRestart _restarter;

        public ControlSystem() : base()
        {
            try
            {
                CrestronEnvironment.ProgramStatusEventHandler += OnProgramStatus;
                _restarter = new SlotRestart();
            }
            catch (Exception e)
            {
                ErrorLog.Error("[SLOTRESTART] constructor failed: {0}", e.Message);
            }
        }

        public override void InitializeSystem()
        {
            try
            {
                if (_restarter != null) _restarter.Start();
            }
            catch (Exception e)
            {
                ErrorLog.Error("[SLOTRESTART] InitializeSystem failed: {0}", e.Message);
            }
        }

        private void OnProgramStatus(eProgramStatusEventType status)
        {
            if (status == eProgramStatusEventType.Stopping && _restarter != null) _restarter.Stop();
        }
    }
}
