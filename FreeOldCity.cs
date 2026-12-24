using System;
using System.Collections;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (old city). After a reload the previous world stays alive: UI Toolkit's VisualTreeBindingsUpdater keeps
    // the elements removed from a panel in m_ElementsToRemove until the panel's next bindings update, and a reload blocks the main
    // thread, so the previous UI and through it the whole previous world stay referenced. Ported from the pathfinding mod's
    // UiBindingsDrain: run that one pending step at the start of a load, at the end of a load and before the heap
    // give-back collects. It stands aside when the pathfinding mod's own drain is on (its "Free the previous map on reload" box,
    // stored as a PlayerPrefs key) so the two never both run.
    internal static class FreeOldCity
    {
        internal static bool Enabled = true;
        internal const int Start = 0, End = 1, Collect = 2;
        private static readonly string[] MomentNames = { "start", "end", "collect" };
        private static readonly long[] RunsAt = new long[3], PanelsAt = new long[3], UpdatersAt = new long[3], PendingAt = new long[3];
        internal static long Failures;
        // stock (not installed), unsupported (a game member is missing or a drain threw), on
        private static string state = "stock";
        private static string gate = "none";
        private static bool installed, loggedThisLoad;
        private static MethodInfo getPanels, performTracking;
        private static FieldInfo removeField;
        private const string OtherBoxKey = "ModSetting.LocalAI.TimberbornPathfinding.PathfindingSettings.FreeOldMapBox";

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every game member is resolved once, before the first patch, so a missing member leaves the game untouched.
            var util = Types.ByName("UnityEngine.UIElements.UIElementsRuntimeUtility");
            getPanels = util == null ? null : AccessTools.Method(util, "GetSortedPlayerPanels", Type.EmptyTypes);
            var updater = Types.ByName("UnityEngine.UIElements.VisualTreeBindingsUpdater");
            performTracking = updater == null ? null : AccessTools.Method(updater, "PerformTrackingOperations");
            removeField = updater == null ? null : AccessTools.Field(updater, "m_ElementsToRemove");
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll");
            if (getPanels == null || performTracking == null || removeField == null || loadAll == null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] free old city: a game member is missing, not installed");
                return;
            }
            // Start: a prefix with the highest priority, so the old UI is drained before the new world starts loading.
            harmony.Patch(loadAll, prefix: new HarmonyMethod(typeof(FreeOldCity), nameof(StartPrefix)) { priority = Priority.First });
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(FreeOldCity), nameof(EndFinalizer)));
            installed = true;
            state = "on";
        }

        private static void StartPrefix() => Drain(Start);

        // Returns the exception unchanged; the drain never throws.
        private static Exception EndFinalizer(Exception __exception)
        {
            Drain(End);
            return __exception;
        }

        // Which drain runs now: "on" (ours), "other mod" (the pathfinding mod's drain is on, so ours stands aside).
        private static string Gate()
        {
            if (Types.ByName("TimberbornPathfinding.UiBindingsDrain") == null) return "on";
            if (File.Exists(Path.Combine(Application.persistentDataPath, "TimberbornPathfinding", "keep-old-map.txt"))) return "on";
            // No stored value: that box is on by default.
            return PlayerPrefs.GetInt(OtherBoxKey, 1) == 1 ? "other mod" : "on";
        }

        // Called at the start and end of a load, and before HeapGiveBack's collection. Main thread only; never throws.
        internal static void Drain(int moment)
        {
            if (!installed || state != "on") return;
            try
            {
                gate = Gate();
                if (!loggedThisLoad && moment == Start) { loggedThisLoad = true; Debug.Log("[LoadSpeed] freeOldCity=" + gate); }
                if (gate != "on") return;
                ++RunsAt[moment];
                var panels = 0;
                var updaters = 0;
                var pending = 0;
                foreach (var panel in (IEnumerable)getPanels.Invoke(null, null))
                {
                    panels++;
                    var array = Traverse.Create(panel).Field("m_VisualTreeUpdater").Field("m_UpdaterArray").Field("m_VisualTreeUpdaters").GetValue() as Array;
                    if (array == null) continue;
                    foreach (var item in array)
                    {
                        if (item == null || item.GetType().Name != "VisualTreeBindingsUpdater") continue;
                        var set = removeField.GetValue(item);
                        if (set != null) pending += (int)AccessTools.Property(set.GetType(), "Count").GetValue(set, null);
                        performTracking.Invoke(item, null);
                        updaters++;
                    }
                }
                PanelsAt[moment] += panels;
                UpdatersAt[moment] += updaters;
                PendingAt[moment] += pending;
                if (moment == End) Debug.Log("[LoadSpeed] saved: " + Summary());
            }
            catch (Exception e)
            {
                ++Failures;
                state = "unsupported";
                Debug.LogError("[LoadSpeed] free old city stopped, game left as it is: " + (e.InnerException ?? e));
            }
        }

        internal static void ClearScene()
        {
            loggedThisLoad = false;
            Array.Clear(RunsAt, 0, RunsAt.Length);
            Array.Clear(PanelsAt, 0, PanelsAt.Length);
            Array.Clear(UpdatersAt, 0, UpdatersAt.Length);
            Array.Clear(PendingAt, 0, PendingAt.Length);
        }

        // "runs=start:n,end:n,collect:n panels=... updaters=... pending=..." per moment.
        internal static string Summary()
        {
            if (!installed) return "freeOldCity=" + state;
            return $"freeOldCity={state} gate={gate} runs={Per(RunsAt)} panels={Per(PanelsAt)} updaters={Per(UpdatersAt)} pendingRemovals={Per(PendingAt)} failures={Failures}";
        }

        private static string Per(long[] values)
        {
            var parts = new string[values.Length];
            for (var i = 0; i < values.Length; i++) parts[i] = MomentNames[i] + ":" + values[i];
            return string.Join(",", parts);
        }
    }
}
