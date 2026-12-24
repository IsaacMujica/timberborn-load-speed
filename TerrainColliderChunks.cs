using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // The mod's own code (TimberPhysics TerrainColliderService.SpawnCollider) makes the BoxCollider and does all
    // its math. Only the object the collider is added to changes during that call: the prefix points the service's
    // _rootObject at a child of the root that holds at most ChunkSize colliders, and the finalizer puts the root back.
    // Adding colliders to one object makes physics rebuild that object's shape list each time, which is what made the
    // load of a very big save take 23-28 s; the chunks keep each rebuild small.
    internal static class TerrainColliderChunks
    {
        internal static bool Enabled = true;
        internal static int Made;
        private const int ChunkSize = 128;
        private static AccessTools.FieldRef<object, GameObject> root;
        private static readonly Dictionary<GameObject, KeyValuePair<GameObject, int>> Current = new Dictionary<GameObject, KeyValuePair<GameObject, int>>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var service = Types.ByName("TimberPhysics.Terrain.TerrainColliderService");
            if (service == null) { Debug.Log("[LoadSpeed] TimberPhysics not installed; terrain colliders stay stock"); return; }
            root = AccessTools.FieldRefAccess<object, GameObject>(AccessTools.Field(service, "_rootObject"));
            harmony.Patch(AccessTools.Method(service, "SpawnCollider"),
                prefix: new HarmonyMethod(typeof(TerrainColliderChunks), nameof(SpawnPrefix)),
                finalizer: new HarmonyMethod(typeof(TerrainColliderChunks), nameof(SpawnFinalizer)));
        }

        internal static void ClearScene() { Current.Clear(); Made = 0; }

        private static void SpawnPrefix(object __instance, out GameObject __state)
        {
            var parent = root(__instance);
            if (parent == null) { __state = null; return; }
            __state = parent;
            if (!Current.TryGetValue(parent, out var chunk) || chunk.Key == null || chunk.Value >= ChunkSize)
            {
                var child = new GameObject("TerrainColliders");
                child.layer = parent.layer;
                child.isStatic = true;
                child.transform.SetParent(parent.transform, false);
                chunk = new KeyValuePair<GameObject, int>(child, 0);
            }
            Current[parent] = new KeyValuePair<GameObject, int>(chunk.Key, chunk.Value + 1);
            root(__instance) = chunk.Key;
            ++Made;
        }

        private static Exception SpawnFinalizer(object __instance, GameObject __state, Exception __exception)
        {
            if ((object)__state != null) root(__instance) = __state;
            return __exception;
        }
    }
}
