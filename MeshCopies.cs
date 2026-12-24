using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // The game's PrefabOptimizationChain.ProcessPrefab imports a model into new meshes, then AutoAtlasingPrefabOptimizer,
    // VertexColorPrefabOptimizer and MergeMeshesByMaterialPrefabOptimizer each put a new mesh on the MeshFilter and leave
    // the previous one in memory with no user. This destroys those leftovers when the chain is done with a prefab.
    internal static class MeshCopies
    {
        internal static bool Enabled = true;
        internal static long Destroyed, Vertices;
        internal static int Prefabs, Broken;
        private static int depth;
        private static readonly HashSet<Mesh> Source = new HashSet<Mesh>();
        private static readonly HashSet<Mesh> Seen = new HashSet<Mesh>();
        private static readonly HashSet<Mesh> Used = new HashSet<Mesh>();
        private static readonly List<MeshFilter> Filters = new List<MeshFilter>();
        private static readonly List<SkinnedMeshRenderer> Skinned = new List<SkinnedMeshRenderer>();
        private static readonly List<MeshCollider> Colliders = new List<MeshCollider>();
        private static readonly List<ParticleSystemRenderer> ParticleRenderers = new List<ParticleSystemRenderer>();
        private static readonly List<ParticleSystem> Particles = new List<ParticleSystem>();
        private static readonly List<Mesh> Doomed = new List<Mesh>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every target is resolved before the first patch, so a missing member leaves the whole fix stock.
            var chain = Types.ByName("Timberborn.PrefabOptimization.PrefabOptimizationChain")
                ?? throw new MissingMethodException("PrefabOptimizationChain");
            var process = AccessTools.Method(chain, "ProcessPrefab", new[] { typeof(GameObject) })
                ?? throw new MissingMethodException("PrefabOptimizationChain.ProcessPrefab(GameObject)");
            if (process.ReturnType != typeof(GameObject)) throw new MissingMethodException("ProcessPrefab does not return GameObject");
            var steps = new List<MethodInfo>();
            foreach (var name in new[] { "AutoAtlasingPrefabOptimizer", "VertexColorPrefabOptimizer", "MergeMeshesByMaterialPrefabOptimizer", "DestroyEmptyChildrenPrefabOptimizer" })
            {
                var type = Types.ByName("Timberborn.PrefabOptimization." + name) ?? throw new MissingMethodException(name);
                steps.Add(AccessTools.Method(type, "Optimize", new[] { typeof(GameObject) }) ?? throw new MissingMethodException(name + ".Optimize(GameObject)"));
            }
            harmony.Patch(process,
                prefix: new HarmonyMethod(typeof(MeshCopies), nameof(Begin)),
                postfix: new HarmonyMethod(typeof(MeshCopies), nameof(End)),
                finalizer: new HarmonyMethod(typeof(MeshCopies), nameof(Cleanup)));
            var step = new HarmonyMethod(typeof(MeshCopies), nameof(Step));
            foreach (var m in steps) harmony.Patch(m, prefix: step);
        }

        private static void Begin(GameObject __0)
        {
            ++depth;
            if (depth != 1) return; // nested chain run: the outermost call owns the bookkeeping
            Source.Clear(); Seen.Clear(); Used.Clear();
            Collect(__0, Source);
        }

        private static void Step(GameObject __0)
        {
            if (depth == 1) Collect(__0, Seen);
        }

        private static void End(GameObject __result)
        {
            if (depth != 1 || __result == null) return;
            Collect(__result, Used);
            foreach (var mesh in Seen)
                if (!Source.Contains(mesh) && !Used.Contains(mesh) && mesh != null) Doomed.Add(mesh);
            if (Doomed.Count == 0) return;
            // Unity's sharedMesh getter returns a real null for a destroyed mesh, so Broken counts the nulls before and after.
            var before = CountMissingMeshes(__result);
            foreach (var mesh in Doomed)
            {
                ++Destroyed;
                Vertices += mesh.vertexCount;
                UnityEngine.Object.DestroyImmediate(mesh);
            }
            Doomed.Clear();
            ++Prefabs;
            Broken += CountMissingMeshes(__result) - before;
        }

        // Inactive children included; Collect clears Filters, so this fetches them again.
        private static int CountMissingMeshes(GameObject root)
        {
            root.GetComponentsInChildren(true, Filters);
            var missing = 0;
            foreach (var f in Filters) if (f.sharedMesh == null) ++missing;
            Filters.Clear();
            return missing;
        }

        // Runs after a normal return and after an exception, so depth always comes back down.
        private static void Cleanup(Exception __exception)
        {
            if (depth > 0) --depth;
            if (depth == 0) { Source.Clear(); Seen.Clear(); Used.Clear(); Doomed.Clear(); }
        }

        private static void Collect(GameObject root, HashSet<Mesh> into)
        {
            root.GetComponentsInChildren(true, Filters);
            foreach (var c in Filters) if (c.sharedMesh != null) into.Add(c.sharedMesh);
            root.GetComponentsInChildren(true, Skinned);
            foreach (var c in Skinned) if (c.sharedMesh != null) into.Add(c.sharedMesh);
            root.GetComponentsInChildren(true, Colliders);
            foreach (var c in Colliders) if (c.sharedMesh != null) into.Add(c.sharedMesh);
            root.GetComponentsInChildren(true, ParticleRenderers);
            foreach (var r in ParticleRenderers) if (r.mesh != null) into.Add(r.mesh);
            root.GetComponentsInChildren(true, Particles);
            foreach (var p in Particles) if (p.shape.mesh != null) into.Add(p.shape.mesh);
            Filters.Clear(); Skinned.Clear(); Colliders.Clear(); ParticleRenderers.Clear(); Particles.Clear();
        }

        // True while a prefab chain runs; the frame-time pass in HeapGiveBack waits for it.
        internal static bool Busy => depth > 0;

        internal static void ClearScene()
        {
            depth = 0;
            Source.Clear(); Seen.Clear(); Used.Clear();
        }

        internal static string Summary() => $"meshCopies={(Enabled ? "on" : "off")} meshCopyPrefabs={Prefabs} meshCopiesDestroyed={Destroyed} meshCopyVertices={Vertices} meshCopiesBroken={Broken}";
    }
}
