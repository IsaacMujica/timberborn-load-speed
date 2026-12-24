using System;
using System.Collections.Generic;
using HarmonyLib;
using Timberborn.EntitySystem;
using Timberborn.SingletonSystem;
using Timberborn.BaseComponentSystem;
using System.Reflection;
using UnityEngine;

namespace LoadSpeed
{
    // Every beaver and bot has a TubeTracker that registers itself on the EventBus for EntityInitializedEvent and
    // EntityDeletedEvent, so each of the save's ~75,000 entities is announced to every one of them (2,300 beavers on the
    // large test save: ~170 million handler calls, about 30 s of dispatch). The handlers only act when the entity is a
    // tube. These prefixes keep the trackers in one list behind a single registered handler that does the tube test
    // once per event and then runs, for each tracker, exactly what TubeTracker.OnEntityInitialized/OnEntityDeleted do:
    // re-check its own cell when it is (not) in a tube. Trackers join and leave the list where they would have
    // registered and unregistered.
    internal static class TubeTrackerEvents
    {
        internal static bool Enabled = true, DeferInLoad = true, Verify;
        internal static long Events, Checks, Deferred, LoadRechecks, LoadMismatches;
        // Big O audit 2026-12-22: during a world load every new tube made every tracker re-check (1.5 million calls on the
        // large test save). Only ticks read the in-tube state (contamination, soaking, walker speed), and no tick runs inside
        // the load, so while EntitiesLoader.LoadAndInitialize..SingletonLifecycleService.LoadAll runs the re-checks are
        // collected and every tracker re-checks once when LoadAll ends. -loadSpeedVerify keeps the game's re-checks and,
        // at the end, counts trackers whose stored state differs from a fresh check (0 means the single re-check is exact).
        private static bool loading, tubeSeen;
        // TubeTracker is internal to the game: reached by reflection; the check runs only on tube events.
        private static Type trackerType;
        private static AccessTools.FieldRef<object, bool> isInTube;
        private static MethodInfo check;
        private static Func<BaseComponent, BaseComponent> getTube; // GetComponent<Tube>; Tube is internal too
        private static readonly List<object> Trackers = new List<object>();
        private static readonly Dictionary<object, int> Slots = new Dictionary<object, int>();
        private static EventBus registeredOn;
        private static readonly Listener Instance = new Listener();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            trackerType = Types.ByName("Timberborn.TubeSystem.TubeTracker");
            isInTube = AccessTools.FieldRefAccess<object, bool>(AccessTools.Field(trackerType, "_isInTube"));
            check = AccessTools.Method(trackerType, "CheckTubeInPosition");
            getTube = (Func<BaseComponent, BaseComponent>)Delegate.CreateDelegate(typeof(Func<BaseComponent, BaseComponent>),
                AccessTools.Method(typeof(BaseComponent), nameof(BaseComponent.GetComponent)).MakeGenericMethod(Types.ByName("Timberborn.TubeSystem.Tube")));
            // Both methods are found before either is patched: 0.11.0 patched Register and then failed on the
            // overloaded Unregister, leaving the pair half installed.
            var register = AccessTools.Method(typeof(EventBus), nameof(EventBus.Register), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Register(object)");
            var unregister = AccessTools.Method(typeof(EventBus), nameof(EventBus.Unregister), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Unregister(object)");
            harmony.Patch(unregister, prefix: new HarmonyMethod(typeof(TubeTrackerEvents), nameof(UnregisterPrefix)));
            if (DeferInLoad)
            {
                var loader = AccessTools.Method(Types.ByName("Timberborn.WorldPersistence.EntitiesLoader"), "LoadAndInitialize");
                var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll");
                if (loader != null && loadAll != null)
                {
                    harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(TubeTrackerEvents), nameof(LoadEnd)));
                    harmony.Patch(loader, prefix: new HarmonyMethod(typeof(TubeTrackerEvents), nameof(LoadBegin)));
                }
                else Debug.LogWarning("[LoadSpeed] tube trackers: load hooks not found; re-checks stay per tube");
            }
            harmony.Patch(register, prefix: new HarmonyMethod(typeof(TubeTrackerEvents), nameof(RegisterPrefix)));
        }

        internal static void ClearScene() { Trackers.Clear(); Slots.Clear(); registeredOn = null; Events = Checks = Deferred = LoadRechecks = LoadMismatches = 0; loading = tubeSeen = false; }

        internal static string Summary() => $"tubeTrackers={Trackers.Count} tubeEvents={Events} tubeChecks={Checks} tubeDeferred={Deferred} tubeLoadRechecks={LoadRechecks} tubeLoadMismatches={(Verify ? LoadMismatches.ToString() : "unchecked")}";

        private static void LoadBegin() { loading = true; tubeSeen = false; }

        private static Exception LoadEnd(Exception __exception)
        {
            if (!loading) return __exception; // a LoadAll without a world load (main menu)
            loading = false;
            if (!tubeSeen) return __exception;
            foreach (var tracker in Trackers.ToArray())
            {
                var before = isInTube(tracker);
                try { check.Invoke(tracker, null); ++LoadRechecks; }
                catch (Exception e) { Debug.LogError("[LoadSpeed] tube tracker re-check after load failed: " + (e.InnerException ?? e)); continue; }
                if (Verify && before != isInTube(tracker)) ++LoadMismatches;
            }
            return __exception;
        }

        private static bool RegisterPrefix(EventBus __instance, object __0)
        {
            if (__0 == null || __0.GetType() != trackerType) return true;
            var tracker = __0;
            if (!ReferenceEquals(registeredOn, __instance))
            {
                registeredOn = __instance;
                __instance.Register(Instance);
            }
            if (!Slots.ContainsKey(tracker)) { Slots[tracker] = Trackers.Count; Trackers.Add(tracker); }
            return false;
        }

        private static bool UnregisterPrefix(object __0)
        {
            if (__0 == null || __0.GetType() != trackerType) return true;
            var tracker = __0;
            if (Slots.TryGetValue(tracker, out var slot))
            {
                var last = Trackers[Trackers.Count - 1];
                Trackers[slot] = last;
                Slots[last] = slot;
                Trackers.RemoveAt(Trackers.Count - 1);
                Slots.Remove(tracker);
            }
            return false;
        }

        private static void Recheck(bool whenInTube)
        {
            if (loading) { tubeSeen = true; if (!Verify) { ++Deferred; return; } }
            foreach (var tracker in Trackers.ToArray())
                if (isInTube(tracker) == whenInTube) { check.Invoke(tracker, null); ++Checks; }
        }

        public sealed class Listener
        {
            [OnEvent]
            public void OnEntityInitialized(EntityInitializedEvent e)
            {
                ++Events;
                if (getTube(e.Entity)) Recheck(false); // BaseComponent's bool: not null and GameObject alive, as the game tests
            }

            [OnEvent]
            public void OnEntityDeleted(EntityDeletedEvent e)
            {
                ++Events;
                if (getTube(e.Entity)) Recheck(true);
            }
        }
    }
}
