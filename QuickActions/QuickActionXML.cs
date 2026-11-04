using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Crestron.SimplSharp;
using Crestron.SimplSharp.CrestronXml;
using Crestron.SimplSharp.CrestronXmlLinq;
using Crestron.SimplSharp.CrestronIO;
using Newtonsoft.Json.Linq;


namespace ACS_4Series_Template_V3.QuickActions
{
    public class QuickActionXML
    {
        private ControlSystem _parent;

        public QuickActionXML(ControlSystem parent)
        {
            _parent = parent;
        }

        public ushort NumberOfPresets;//number of quick actions
        private string[] presetName = new string[100];
        public ushort[] AvailableSubsystems = new ushort[10];//availableSubsystems
        public ushort NumberOfAvailableSubsystems;
        public ushort[] NumberOfIncludedSubsystems = new ushort[100];//each quick action will have its own subsystems it affects. this is the number of them.
        public ushort[,] IncludedSubsystems = new ushort[100, 100];
        public ushort[] PresetNum = new ushort[100];

        //music
        public ushort[] NumberOfMusicZones = new ushort[100];
        public ushort[,] MusicZoneChecked = new ushort[100, 100];
        public ushort[,] Sources = new ushort[100, 100];
        public ushort[,] Volumes = new ushort[100, 100];
        //lights
        public ushort[] NumberOfLightZones = new ushort[100];
        public ushort[,] LightScenes = new ushort[100, 100];
        //shades
        public ushort[] NumberOfShadeZones = new ushort[100];
        public ushort[,] ShadeLevels = new ushort[100, 100];
        //hvac
        public ushort[] NumberOfHVACZones = new ushort[100];

        public ushort[,] HVACZoneChecked = new ushort[100, 100];
        public ushort[,] HVACModes = new ushort[100, 100];
        public ushort[,] HVACSecondaryModes = new ushort[100, 100];
        public ushort[,] HVACHeatSetpoints = new ushort[100, 100];
        public ushort[,] HVACCoolSetpoints = new ushort[100, 100];

        //variables for local use
        public ushort quickActionToRecallOrSave;
        private string path;
        public string[] PresetName
        {
            get
            {
                return presetName;
            }
            set
            {
                presetName = value;
            }
        }

        public void readXML(string xmlFilePath)
        {
            using (XmlTextReader reader = new XmlTextReader(xmlFilePath))
            {
                ushort i = 0;
                path = xmlFilePath;
                while (reader.Read())
                {
                    if (reader.IsStartElement())
                    {
                        reader.ReadToFollowing("availableSubsystems");
                        string[] availableSubsystems = new string[10];
                        string[] includedSubsystems = new string[10];
                        string subs = reader.GetAttribute("subsystems");
                        string includedSubs = "";
                        char comma = ',';
                        NumberOfAvailableSubsystems = (ushort)(subs.Where(x => (x == comma)).Count() + 1);
                        availableSubsystems = reader.GetAttribute("subsystems").Split(',');
                        for (ushort j = 0; j < NumberOfAvailableSubsystems; j++)
                        {

                            if (!String.IsNullOrEmpty(availableSubsystems[j]))
                            {
                                AvailableSubsystems[j] = Convert.ToUInt16(availableSubsystems[j]);
                            }
                        }

                        reader.ReadToFollowing("quickAction");
                        do
                        {
                            PresetNum[i] = Convert.ToUInt16(reader.GetAttribute("number"));
                            PresetName[i] = reader.GetAttribute("name");
                            //get included subsystems for this preset
                            includedSubs = reader.GetAttribute("includedSubsystems");
                            NumberOfIncludedSubsystems[i] = (ushort)(includedSubs.Where(x => (x == comma)).Count() + 1);
                            includedSubsystems = reader.GetAttribute("includedSubsystems").Split(',');
                            for (ushort j = 0; j < NumberOfIncludedSubsystems[i]; j++)
                            {
                                if (!String.IsNullOrEmpty(includedSubsystems[j]))
                                {
                                    IncludedSubsystems[i, j] = Convert.ToUInt16(includedSubsystems[j]);
                                }
                            }
                            i++;
                        }

                        while (reader.ReadToNextSibling("quickAction"));
                        NumberOfPresets = i;//number of quick actions
                        i = 0;
                        //music presets
                        reader.ReadToFollowing("musicPreset");
                        do
                        {
                            List<string> checkedTemp = reader.GetAttribute("checked").Split(',').ToList();
                            List<string> srcTemp = reader.GetAttribute("sources").Split(',').ToList();
                            NumberOfMusicZones[i] = (ushort)srcTemp.Count;
                            CrestronConsole.PrintLine("NumberOfMusicZones{0}", NumberOfMusicZones[i]);

                            List<string> volTemp = reader.GetAttribute("volumes").Split(',').ToList();
                            for (ushort j = 0; j < srcTemp.Count; j++)
                            {
                                MusicZoneChecked[i, j] = Convert.ToUInt16(checkedTemp[j]);
                                Sources[i, j] = Convert.ToUInt16(srcTemp[j]);
                            }
                            for (ushort j = 0; j < volTemp.Count; j++)
                            {
                                Volumes[i, j] = Convert.ToUInt16(volTemp[j]);
                            }
                            i++;
                        }
                        while (reader.ReadToNextSibling("musicPreset"));

                        //lights presets
                        i = 0;
                        reader.ReadToFollowing("lightsPreset");
                        do
                        {
                            List<string> scenesTemp = reader.GetAttribute("scenes").Split(',').ToList();
                            NumberOfLightZones[i] = (ushort)scenesTemp.Count;
                            CrestronConsole.PrintLine("number of light zones {0}", NumberOfLightZones[i]);
                            for (ushort j = 0; j < scenesTemp.Count; j++)
                            {
                                LightScenes[i, j] = Convert.ToUInt16(scenesTemp[j]);
                            }
                            i++;
                        }
                        while (reader.ReadToNextSibling("lightsPreset"));

                        //shades presets
                        i = 0;
                        reader.ReadToFollowing("shadesPreset");
                        do
                        {
                            List<string> levelsTemp = reader.GetAttribute("levels").Split(',').ToList();
                            NumberOfShadeZones[i] = (ushort)levelsTemp.Count;
                            for (ushort j = 0; j < levelsTemp.Count; j++)
                            {
                                ShadeLevels[i, j] = Convert.ToUInt16(levelsTemp[j]);
                            }
                            i++;
                        }
                        while (reader.ReadToNextSibling("shadesPreset"));

                        //hvacPresets
                        i = 0;
                        reader.ReadToFollowing("hvacPreset");
                        do
                        {
                            List<string> checkedTemp = reader.GetAttribute("checked").Split(',').ToList();
                            List<string> modeTemp = reader.GetAttribute("modes").Split(',').ToList();
                            CrestronConsole.PrintLine("modestemp {0} {1} {2} {3}", modeTemp.Count, modeTemp[0], modeTemp[1], modeTemp[2]);
                            List<string> secondModeTemp = reader.GetAttribute("secondarymodes").Split(',').ToList();
                            List<string> heatTemp = reader.GetAttribute("heatsetpoints").Split(',').ToList();
                            List<string> coolTemp = reader.GetAttribute("coolsetpoints").Split(',').ToList();

                            NumberOfHVACZones[i] = (ushort)(modeTemp.Count);
                            for (ushort j = 0; j < NumberOfHVACZones[i]; j++)
                            {
                                HVACZoneChecked[i, j] = Convert.ToUInt16(checkedTemp[j]);
                                HVACModes[i, j] = Convert.ToUInt16(modeTemp[j]);
                                HVACSecondaryModes[i, j] = Convert.ToUInt16(secondModeTemp[j]);
                                HVACHeatSetpoints[i, j] = Convert.ToUInt16(heatTemp[j]);
                                HVACCoolSetpoints[i, j] = Convert.ToUInt16(coolTemp[j]);
                            }
                            i++;
                        }
                        while (reader.ReadToNextSibling("hvacPreset"));
                    }
                    break;
                }
                reader.Dispose(true);
            }
        }
    }
}
