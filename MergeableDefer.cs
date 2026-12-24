using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Bobingabout's mergeable objects (fences, walls, pipes) re-pick their model whenever a neighbour is placed:
    // each placement calls UpdateModel on every mergeable object in the 6 cells around it, so during a load each one
    // is rebuilt up to 7 times (7.4 s on a very large test save). UpdateModel only reads the neighbours present now and
    // sets the matching model, so calling it once after every entity is placed gives the same result. While the
    // game's EntitiesLoader.LoadAndInitialize runs, the calls are collected (each object once, in first-call order)
    // and run once the whole world load (SingletonLifecycleService.LoadAll) ends.
    internal static class MergeableDefer
    {
        internal static bool Enabled = true, Buildings = true;
        internal static long Deferred, Ran, Failed;
        private static bool active, flushing;
        private static readonly HashSet<object> Seen = new HashSet<object>();
        private static readonly List<KeyValuePair<object, MethodInfo>> Pending = new List<KeyValuePair<object, MethodInfo>>();
        

        internal static void Install(Harmony harmony)
        {
            if (!Enabled && !Buildings) return;
            var any = false;
            // The game's BuildingModel.UpdateModelVisibility is refreshed the same way (BuildingModelUpdater calls it for
            // every neighbour placed, and again in both PostLoad steps: 4.9 s in the 0.12.2 profile). It also only reads
            // the current state (finished, blocked, uncovered, underground) and toggles the models to match.
            var targets = new List<(string type, string method)>();
            if (Enabled) { targets.Add(("Bobingabout.MergeableObject.BobingaboutMergeableObjectModel", "UpdateModel")); targets.Add(("Bobingabout.MergeableObject.BobingaboutMergeableObjectModel8Way", "UpdateModel")); }
            if (Buildings) targets.Add(("Timberborn.Buildings.BuildingModel", "UpdateModelVisibility"));
            foreach (var (name, methodName) in targets)
            {
                var type = Types.ByName(name);
                var method = type == null ? null : AccessTools.Method(type, methodName, Type.EmptyTypes);
                if (method == null) continue;

                harmony.Patch(method, prefix: new HarmonyMethod(typeof(MergeableDefer), nameof(UpdatePrefix)));
                any = true;
            }
            if (!any) { Debug.Log("[LoadSpeed] no model refresh to defer; models stay stock"); return; }
            // 0.11/0.12 flushed when LoadAndInitialize ended, but the game's EventBus.PostLoad replay and
            // NavigationSynchronizer.PostLoad then refresh the models again (7.6 s left in the 0.12.1 profile). The flush now
            // waits for the end of SingletonLifecycleService.LoadAll, still before the first frame; LoadAndInitialize's end
            // stays the fallback when LoadAll cannot be patched.
            var loader = AccessTools.Method(Types.ByName("Timberborn.WorldPersistence.EntitiesLoader"), "LoadAndInitialize");
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll");
            if (loadAll != null)
            {
                harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(MergeableDefer), nameof(End)));
                harmony.Patch(loader, prefix: new HarmonyMethod(typeof(MergeableDefer), nameof(Begin)));
            }
            else harmony.Patch(loader, prefix: new HarmonyMethod(typeof(MergeableDefer), nameof(Begin)), finalizer: new HarmonyMethod(typeof(MergeableDefer), nameof(End)));
        }

        internal static void ClearScene() { active = false; Seen.Clear(); Pending.Clear(); Deferred = 0; Ran = 0; Failed = 0; }

        internal static string Summary() => $"mergeableDeferred={Deferred} mergeableRan={Ran} mergeableFailed={Failed}";

        private static void Begin() => active = true;

        private static Exception End(Exception __exception)
        {
            if (!active) return __exception; // a LoadAll without a world load (main menu)
            active = false;
            flushing = true;
            try
            {
                foreach (var item in Pending)
                {
                    try { item.Value.Invoke(item.Key, null); ++Ran; }
                    catch (Exception e) { ++Failed; Debug.LogError("[LoadSpeed] deferred mergeable UpdateModel failed: " + (e.InnerException ?? e)); }
                }
            }
            finally { flushing = false; Pending.Clear(); Seen.Clear(); }
            return __exception;
        }

        private static bool UpdatePrefix(object __instance, MethodBase __originalMethod)
        {
            if (!active || flushing) return true;
            if (Seen.Add(__instance)) Pending.Add(new KeyValuePair<object, MethodInfo>(__instance, (MethodInfo)__originalMethod));
            ++Deferred;
            return false;
        }
    }
}
