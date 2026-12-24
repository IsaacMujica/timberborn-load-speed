using System.Collections.Generic;
using HarmonyLib;
using Timberborn.Timbermesh;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work, generic (any building, plant or mod model). Every Timbermesh model node carries a
    // TimbermeshDescription MonoBehaviour that only stores the node's model name. The game reads it in one place: its
    // prefab optimizers (TimbermeshPrefabOptimizer and MergeMeshesByMaterialPrefabOptimizer), which run inside
    // PrefabOptimizationChain.ProcessPrefab on a private copy of the prefab. Entities are then cloned from that cached
    // copy, so every placed object keeps one dead component per node: 1.8 million on a very large test save. This postfix
    // removes them from the optimized copy once the chain has finished with it, so clones never get them: less native
    // and managed memory and fewer components to clone during a load. The source prefabs keep theirs.
    internal static class ModelTagStrip
    {
        internal static bool Enabled = true;
        internal static long Prefabs, Removed;
        private static readonly HashSet<GameObject> Done = new HashSet<GameObject>();
        private static readonly List<TimbermeshDescription> Buffer = new List<TimbermeshDescription>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var chain = Types.ByName("Timberborn.PrefabOptimization.PrefabOptimizationChain");
            var postfix = new HarmonyMethod(typeof(ModelTagStrip), nameof(Postfix));
            foreach (var m in AccessTools.GetDeclaredMethods(chain))
                if (m.Name == "Process" && m.ReturnType == typeof(GameObject)) harmony.Patch(m, postfix: postfix);
        }

        // Process(GameObject) and Process(Blueprint) return the cached optimized copy; the first call made it.
        private static void Postfix(object __0, GameObject __result)
        {
            if (__result == null || ReferenceEquals(__0, __result) || !Done.Add(__result)) return;
            if (__result.scene.IsValid() == false) return; // no processors: the chain handed back the source asset
            __result.GetComponentsInChildren(true, Buffer);
            if (Buffer.Count == 0) return;
            ++Prefabs;
            foreach (var d in Buffer) Object.DestroyImmediate(d);
            Removed += Buffer.Count;
            Buffer.Clear();
        }

        internal static void ClearScene() => Done.Clear();

        internal static string Summary() => $"modelTagPrefabs={Prefabs} modelTagsRemoved={Removed}";
    }
}
