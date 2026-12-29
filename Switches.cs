using UnityEngine;

namespace LoadSpeed
{
    // The stored value of a settings box at game start, read with the key Mod Settings writes:
    // "ModSetting." + mod id + "." + owner class (settings/LoadSpeedSettings.cs) + "." + property.
    // Without Mod Settings nobody can see or change a box, so a value left from before is ignored.
    internal static class Switches
    {
        private const string Key = "ModSetting.LocalAI.LoadSpeed.LoadSpeedSettings.";

        internal static bool Stored(string property) => !OptionalSettings.Available || PlayerPrefs.GetInt(Key + property, 1) == 1;

        // For a box that is off by default.
        internal static bool StoredOff(string property) => OptionalSettings.Available && PlayerPrefs.GetInt(Key + property, 0) == 1;
    }
}
