using System;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // On a reload the old city's memory is collected before the new city loads, so the new city reuses it instead of growing the heap (10.0 to 15.3 GB measured 2026-12-24). Two collections: objects reached from old objects with finalizers are free only at the second one.
    internal static class ReloadCollect
    {
        internal static bool Enabled = true;
        // stock (not installed), on
        private static string state = "stock";
        private static int runs;
        private static double usedBeforeMB, usedAfterMB, ms;
        private const double MB = 1024.0 * 1024.0;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            // After the old-city cleaning prefixes (First, Normal), before LoadCollections (Last) pauses collections.
            harmony.Patch(loadAll,
                prefix: new HarmonyMethod(typeof(ReloadCollect), nameof(LoadAllPrefix)) { priority = Priority.Last + 1 });
            state = "on";
        }

        private static void LoadAllPrefix()
        {
            try
            {
                OldCityLinks.Cut(); // also drops the lists when no city was recorded
                if (!OldCityLists.Recorded) return;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                usedBeforeMB = GC.GetTotalMemory(false) / MB;
                Twice();
                if (!EmptyOldCity.OnFile) EmptyOldCity.Run(); // off by default; before the load, so the new city reuses what it frees
                usedAfterMB = GC.GetTotalMemory(false) / MB;
                ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                ++runs;
                Debug.Log("[LoadSpeed] reload collection: " + Summary() + " previousCity=" + OldCityLists.Status);
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] reload collection failed: " + e.Message); }
        }

        internal static void Twice()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        internal static string Summary() => Enabled
            ? $"reloadCollect={state} runs={runs} usedMB={usedBeforeMB.ToString("F0", CultureInfo.InvariantCulture)}->{usedAfterMB.ToString("F0", CultureInfo.InvariantCulture)} ms={ms.ToString("F0", CultureInfo.InvariantCulture)}"
            : "reloadCollect=off";
    }
}
