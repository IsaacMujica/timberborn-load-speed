using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // 0.17.14. The mod pictures and finished models queued when WorldEntitiesLoader.InstantiateEntities returns are freed right
    // then (TextureCopies.EarlyPass, FinalMeshes.EarlyPass), and the memory they leave is given back to Windows during the load
    // (UnityGiveBack.RunDuringLoad, from EventBus.PostLoad). Nothing runs when nothing was freed early; the normal passes after
    // the load are not changed. Each step is guarded: an exception is logged and never reaches the game.
    // 0.18.1: the give-back also runs right after the placing, so the space is empty before the next steps fill new memory.
    // Tried in 0.18.0 and removed: the same for the Mono heap. The filler is only freed by the next collection, so the heap
    // grew to 13.6 instead of 10.1 GB and the peak rose from 16.3 to 17.6 GB (very large city, one launch each).
    internal static class EarlyFree
    {
        // Both members are resolved before the first patch. A missing member logs and changes nothing.
        internal static void Install(Harmony harmony)
        {
            var placing = Types.ByName("Timberborn.WorldPersistence.WorldEntitiesLoader");
            var placeMethods = placing == null ? null : AccessTools.GetDeclaredMethods(placing).Where(m => m.Name == "InstantiateEntities").ToArray();
            if (placeMethods == null || placeMethods.Length != 1)
            {
                Debug.Log("[LoadSpeed] early freeing: not installed, WorldEntitiesLoader.InstantiateEntities is missing");
                return;
            }
            var bus = Types.ByName("Timberborn.SingletonSystem.EventBus");
            var postLoad = bus == null ? null : AccessTools.DeclaredMethod(bus, "PostLoad");
            if (postLoad == null)
            {
                Debug.Log("[LoadSpeed] early freeing: not installed, EventBus.PostLoad is missing");
                return;
            }
            harmony.Patch(placeMethods[0], postfix: new HarmonyMethod(typeof(EarlyFree), nameof(AfterPlacing)) { priority = Priority.Low });
            harmony.Patch(placeMethods[0], postfix: new HarmonyMethod(typeof(EarlyFree), nameof(AfterEarlyFrees)) { priority = -2 }); // below Priority.Last (0), so it runs after FinalMeshes.EarlyPass; -1 means "not set" in Harmony
            harmony.Patch(postLoad, prefix: new HarmonyMethod(typeof(EarlyFree), nameof(BeforePostLoad)) { priority = Priority.First });
        }

        // Postfix of InstantiateEntities: not run when it throws.
        private static void AfterPlacing()
        {
            try { TextureCopies.EarlyPass(); }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] early freeing stopped: " + e.Message); }
        }

        // Postfix of InstantiateEntities, after AfterPlacing: the early frees are done, so the memory they left can be given back.
        private static void AfterEarlyFrees()
        {
            try
            {
                if (FinalMeshes.EarlyFreed > 0 || TextureCopies.EarlyFreed > 0) UnityGiveBack.RunDuringLoad("buildings placed");
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] early give-back stopped: " + e.Message); }
        }

        // Prefix of EventBus.PostLoad. A later step than the placing: Unity may hand the freed copies back only once
        // its render thread has processed the upload.
        private static void BeforePostLoad()
        {
            try
            {
                if (FinalMeshes.EarlyFreed > 0 || TextureCopies.EarlyFreed > 0) UnityGiveBack.RunDuringLoad("before the last phase");
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] early give-back stopped: " + e.Message); }
        }
    }
}
