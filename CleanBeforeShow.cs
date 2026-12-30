using System;
using System.Globalization;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace LoadSpeed
{
    // After a reload of a small town the memory steps (HeapGiveBack, UnityGiveBack) ran about 3 frames after the
    // town appeared: one frame of 1.6 to 1.8 s (measured 2026-12-29). LoadAll runs in Start, so LateUpdate of that same frame comes
    // after every LoadAll finalizer and before the town is first drawn. There the same steps run in the same order, so the wait is
    // part of the load. The first load in a game start needs 400 to 520 ms of other work here (measured 2026-12-29, 64 GB PC), more
    // on a slower PC. When other work still runs after MaxWaitMs, the rest runs frame by frame from GraphCheck.Update as before.
    internal static class CleanBeforeShow
    {
        internal static bool Enabled = true;
        private static bool armed;
        private const double MaxWaitMs = 3000;

        internal static bool Waiting => armed && HeapGiveBack.Pending;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(CleanBeforeShow), nameof(EndLoad)));
        }

        private static Exception EndLoad(Exception __exception)
        {
            armed = __exception == null;
            return __exception;
        }

        // Called from GraphCheck.LateUpdate. Does its work once per load, in the frame in which LoadAll ended.
        internal static void Run()
        {
            if (!armed) return;
            armed = false;
            if (!HeapGiveBack.Pending && !UnityGiveBack.Pending) { LoadCollections.Release("other"); return; }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            double cleanMs = 0;
            var stopped = "";
            try
            {
                while (HeapGiveBack.Pending || UnityGiveBack.Pending)
                {
                    // A collection does nothing while another mod keeps collections off, and the landscape may need a later frame.
                    if (!LoadCollections.Held && GarbageCollector.GCMode != GarbageCollector.Mode.Enabled) { stopped = "collections off"; break; }
                    if (OutlandLists.Busy) { stopped = "landscape"; break; }
                    if (HeapGiveBack.InSlices) { stopped = "slices"; break; }
                    if (Spent(start) - cleanMs > MaxWaitMs) { stopped = "other work"; break; }
                    GraphCheck.Passes();
                    var clean = System.Diagnostics.Stopwatch.GetTimestamp();
                    HeapGiveBack.Tick();
                    if (!HeapGiveBack.InSlices) UnityGiveBack.Tick();
                    cleanMs += Spent(clean);
                    if (BlueprintText.Busy) Thread.Sleep(1);
                }
            }
            catch (Exception e)
            {
                stopped = "error";
                Debug.LogError("[LoadSpeed] clean-up before the town is shown stopped, the rest runs after it: " + e);
            }
            LoadCollections.Release("other"); // stopped before the collection
            Debug.Log($"[LoadSpeed] clean-up before the town is shown: finished={stopped == ""} stoppedBy={(stopped == "" ? "-" : stopped)} reload={OldCityLists.Recorded} cleanMs={F(cleanMs)} otherMs={F(Spent(start) - cleanMs)} frame={Time.frameCount}");
        }

        internal static void ClearScene() => armed = false;

        private static string F(double value) => value.ToString("F0", CultureInfo.InvariantCulture);

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }
}
