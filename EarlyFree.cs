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
            harmony.Patch(postLoad, prefix: new HarmonyMethod(typeof(EarlyFree), nameof(BeforePostLoad)) { priority = Priority.First });
        }

        // Postfix of InstantiateEntities: not run when it throws.
        private static void AfterPlacing()
        {
            try { TextureCopies.EarlyPass(); }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] early freeing stopped: " + e.Message); }
        }

        // Prefix of EventBus.PostLoad. A later step than the placing: Unity may hand the freed copies back only once
        // its render thread has processed the upload.
        private static void BeforePostLoad()
        {
            try
            {
                if (FinalMeshes.EarlyFreed > 0 || TextureCopies.EarlyFreed > 0) UnityGiveBack.RunDuringLoad();
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] early give-back stopped: " + e.Message); }
        }
    }
}
