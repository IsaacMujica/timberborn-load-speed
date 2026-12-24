using System;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Working set trim, once per load. After the load, once UnityGiveBack has finished, K32EmptyWorkingSet on the
    // game's own process takes every page out of its working set. Pages that are used come back on their own.
    // This does NOT free memory: private bytes stay the same, unused pages may be written to the page file, and touching
    // them later costs time. The working set readings at 60 s and 180 s show how far it grows back.
    internal static class TrimAfterLoad
    {
        internal static bool Enabled = true;
        internal static long Trims;
        // stock (not installed), on, failed (the call or a reading failed; nothing more this session)
        private static string state = "stock";
        private static bool installed, afterLoad;
        private static float trimTime;
        // 0 waiting for the trim, 1 waiting for the 60 s reading, 2 waiting for the 180 s reading, 3 done
        private static int stage;
        private static double wsBefore = double.NaN, wsAfter = double.NaN, ws60 = double.NaN, ws180 = double.NaN;

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool K32EmptyWorkingSet(IntPtr process);

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            // Last: UnityGiveBack's own finalizer also runs last; Tick below waits for its pass.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(TrimAfterLoad), nameof(EndLoad)) { priority = Priority.Last });
            installed = true;
            state = "on";
        }

        // Runs after a load that succeeded; an exception from the load is returned unchanged.
        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) afterLoad = true;
            return __exception;
        }

        // Called every frame from GraphCheck, after UnityGiveBack. Waits until UnityGiveBack has run, so it never overlaps a load or its pass.
        internal static void Tick()
        {
            if (state != "on") return;
            var now = UnityEngine.Time.realtimeSinceStartup;
            if (stage == 0)
            {
                if (!afterLoad || UnityGiveBack.Pending) return;
                afterLoad = false;
                wsBefore = MemoryReading.WorkingSetMB();
                bool ok;
                try { ok = K32EmptyWorkingSet(new IntPtr(-1)); }
                catch (Exception e) { state = "failed"; Debug.LogError("[LoadSpeed] trim after load failed: " + e); return; }
                if (!ok) { state = "failed"; Debug.LogError("[LoadSpeed] trim after load failed, error " + Marshal.GetLastWin32Error()); return; }
                wsAfter = MemoryReading.WorkingSetMB();
                ++Trims;
                trimTime = now;
                stage = 1;
                Debug.Log("[LoadSpeed] trim=now workingSetMB=" + F(wsBefore) + "->" + F(wsAfter));
            }
            else if (stage == 1 && now - trimTime >= 60)
            {
                ws60 = MemoryReading.WorkingSetMB();
                stage = 2;
                Debug.Log("[LoadSpeed] trim=60s workingSetMB=" + F(ws60));
            }
            else if (stage == 2 && now - trimTime >= 180)
            {
                ws180 = MemoryReading.WorkingSetMB();
                stage = 3;
                Debug.Log("[LoadSpeed] trim=180s workingSetMB=" + F(ws180));
                Debug.Log("[LoadSpeed] saved: " + Summary());
            }
        }

        internal static void ClearScene()
        {
            afterLoad = false;
            stage = 0;
            wsBefore = wsAfter = ws60 = ws180 = double.NaN;
        }

        private static string F(double value) => double.IsNaN(value) ? "-" : value.ToString("F0", CultureInfo.InvariantCulture);

        internal static string Summary() => installed
            ? $"trimAfterLoad={state} trims={Trims} workingSetMB={F(wsBefore)}->{F(wsAfter)} at60sMB={F(ws60)} at180sMB={F(ws180)}"
            : "trimAfterLoad=stock";
    }
}
