using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using HarmonyLib;
using Timberborn.PrefabOptimization;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace LoadSpeed
{
    // Memory work (finished models). The game builds each merged building model as a mesh and the prefab chain
    // keeps that mesh in normal memory for the whole session. After a load, each such mesh is uploaded with
    // UploadMeshData(true), which drops the normal-memory copy and keeps the graphics-card copy. A later reader
    // (get_vertices, GetVertices, get_triangles, GetIndices, ...) gets the data from a readable replica made from the
    // graphics card; clones and CombineMeshes/AcquireReadOnlyMeshData calls get the replica too, so mods see the same data.
    // Meshes that must stay readable are never freed: sharedMesh of colliders and skinned renderers, particle renderer
    // and shape meshes, meshes with blend shapes or bone weights, empty meshes.
    // A self-check runs before freeing, for the first 20 freed meshes of the session and for the first mesh of each vertex
    // layout: the mesh is read, a replica is made from the graphics card and read the same way, and the mesh is freed only
    // if both hold the same data. A difference or exception stops freeing for the rest of the session and that mesh stays as it is.
    // Not patched: setters and writers (SetVertices, set_vertices, Clear, ...), static batching, and Mesh methods with
    // Span or ref parameters. A mod that writes to a freed mesh is not intercepted.
    // TimberShine landscape meshes (TS_Blocks, TS_Land, TS_Mountains, TS_Grass in the island builder, and the water tile meshes)
    // are made again during play, so each one is noted when it is made. They are resolved from the scene-load callback, since
    // TimberShine loads after this mod's start; a part with a missing member is left out and logged, the rest still installs.
    // Early pass (0.17.14): the meshes built while WorldEntitiesLoader.InstantiateEntities runs are freed right after it returns
    // (postfix, not when it throws), not after the load; the normal pass after the load still handles the meshes made later.
    // shortcut: replicas made during a load are destroyed only at the next Tick, upgrade if earlyReads is high
    // shortcut: replicas are read back by reflection and cached 1 s, upgrade if reads show up as a cost in the A/B
    internal static class FinalMeshes
    {
        internal static bool Enabled = true;
        // 0.17.14: meshes built during InstantiateEntities are freed when it returns, not after the load
        internal static bool Early = true;
        internal static long Noted, Freed, Kept, Replicated, Reads, CheckFailures, SessionFreed, Landscape;
        internal static double FreedMB;
        private static long earlyFreed, earlyReads;
        private static double earlyMs;
        private static bool earlyRan;
        internal static long EarlyFreed => earlyFreed;
        private const double MB = 1024.0 * 1024.0, BudgetMs = 3.0;
        private const int FullChecks = 20;
        private const MeshUpdateFlags CopyFlags = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontNotifyMeshUsers;

        private static readonly HashSet<string> ReaderNames = new HashSet<string>
        {
            "get_vertices", "get_normals", "get_tangents", "get_uv", "get_uv2", "get_uv3", "get_uv4", "get_uv5", "get_uv6",
            "get_uv7", "get_uv8", "get_colors", "get_colors32", "get_triangles",
            "GetVertices", "GetNormals", "GetTangents", "GetColors", "GetUVs", "GetTriangles", "GetIndices",
        };

        private sealed class MeshEntry { public bool Unreadable; }
        private sealed class ReplicaRecord { public Mesh Mesh; public float Made; }
        private sealed class MeshData
        {
            public Vector3[] Vertices, Normals;
            public Vector4[] Tangents;
            public Color32[] Colors32;
            public Vector2[] Uv, Uv2, Uv3;
            public int[][] Indices;
        }

        private static readonly Dictionary<Mesh, MeshEntry> Entries = new Dictionary<Mesh, MeshEntry>(SlimVariants.ByReference.Instance);
        private static readonly Dictionary<Mesh, ReplicaRecord> Replicas = new Dictionary<Mesh, ReplicaRecord>(SlimVariants.ByReference.Instance);
        // Meshes to free, in the order they were built.
        private static readonly Queue<Mesh> Waiting = new Queue<Mesh>();
        private static readonly HashSet<string> Layouts = new HashSet<string>();
        // Meshes that must stay readable, collected once per load before the first free.
        private static HashSet<Mesh> keep = new HashSet<Mesh>(SlimVariants.ByReference.Instance);
        // stock (not installed), on, unsupported (self-check failed)
        private static string state = "on";
        private static bool installed, afterLoad, passStarted;
        private static int depth, unreadableNow;
        private static long loggedFreed; // Freed at the last "saved" line
        // A new landscape batch was noted: the next Tick purges destroyed meshes. The keep set stays: no collider uses these meshes.
        private static bool purgePending;
        private static bool passOpen, passDone;
        private static MemoryReading.Snapshot passBefore, passAfter;
        private static FieldInfo islandOwned, islandSea, islandWater, waterField;
        private static Func<object, IEnumerable> waterMeshes;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every member is resolved before the first patch, so a changed game leaves this switch stock.
            var builder = Need(Types.ByName("Timberborn.PrefabOptimization.MeshBuilder"), "MeshBuilder");
            var build = Need(AccessTools.Method(builder, "Build", new[] { typeof(IndexFormat) }), "MeshBuilder.Build(IndexFormat)");
            if (build.ReturnType != typeof(BuiltMesh)) throw new MissingMemberException("MeshBuilder.Build(IndexFormat) does not return BuiltMesh");
            var chain = Need(Types.ByName("Timberborn.PrefabOptimization.PrefabOptimizationChain"), "PrefabOptimizationChain");
            var process = Need(AccessTools.Method(chain, "ProcessPrefab", new[] { typeof(GameObject) }), "PrefabOptimizationChain.ProcessPrefab(GameObject)");
            var lifecycle = Need(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "SingletonLifecycleService");
            var loadAll = Need(AccessTools.Method(lifecycle, "LoadAll"), "SingletonLifecycleService.LoadAll");
            var isReadable = Need(AccessTools.PropertyGetter(typeof(Mesh), "isReadable"), "Mesh.isReadable");
            // The early pass is optional: a missing or ambiguous member leaves it off and the rest of the feature still installs.
            var placing = Early ? Types.ByName("Timberborn.WorldPersistence.WorldEntitiesLoader") : null;
            var placeMethods = placing == null ? null : AccessTools.GetDeclaredMethods(placing).Where(m => m.Name == "InstantiateEntities").ToArray();
            if (Early && (placeMethods == null || placeMethods.Length != 1))
            {
                Early = false;
                Debug.Log("[LoadSpeed] final meshes: early pass not installed, a game member is missing");
            }

            var actions = new List<Action>();

            // Readers: one prefix per return type. A typed __result is used because a ref object one is not safe for typed returns.
            var byType = new Dictionary<Type, HarmonyMethod>
            {
                { typeof(void), Reader(nameof(ReadVoid)) },
                { typeof(Vector3[]), Reader(nameof(ReadVector3s)) },
                { typeof(Vector4[]), Reader(nameof(ReadVector4s)) },
                { typeof(Vector2[]), Reader(nameof(ReadVector2s)) },
                { typeof(Color[]), Reader(nameof(ReadColors)) },
                { typeof(Color32[]), Reader(nameof(ReadColor32s)) },
                { typeof(int[]), Reader(nameof(ReadInts)) },
            };
            var skipped = new List<string>();
            foreach (var m in typeof(Mesh).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!ReaderNames.Contains(m.Name) || m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                var byRef = ps.Any(p => p.ParameterType.IsByRef || p.ParameterType.IsByRefLike);
                HarmonyMethod readerPrefix;
                if (byRef || !byType.TryGetValue(m.ReturnType, out readerPrefix))
                {
                    skipped.Add(m.Name + "(" + string.Join(", ", ps.Select(p => p.ParameterType.Name)) + ")");
                    continue;
                }
                actions.Add(() => harmony.Patch(m, prefix: readerPrefix));
            }

            // Clones: the first argument of each internal clone call is an Object passed by value.
            var cloneArgument = new HarmonyMethod(typeof(FinalMeshes), nameof(CloneArgument));
            foreach (var name in new[] { "Internal_CloneSingle", "Internal_CloneSingleWithScene", "Internal_CloneSingleWithParams", "Internal_CloneSingleWithParent" })
            {
                var found = typeof(UnityEngine.Object).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(x => x.Name == name).ToArray();
                if (found.Length != 1) throw new MissingMethodException(name);
                var first = found[0].GetParameters();
                if (first.Length == 0 || first[0].ParameterType != typeof(UnityEngine.Object)) throw new MissingMethodException(name + " first parameter is not a by-value Object");
                var clone = found[0];
                actions.Add(() => harmony.Patch(clone, prefix: cloneArgument));
            }

            // Combine and acquire: replace unreadable meshes in a copy of the argument, never in the caller's array or list.
            var combine = new HarmonyMethod(typeof(FinalMeshes), nameof(CombineArray));
            var acquireOne = new HarmonyMethod(typeof(FinalMeshes), nameof(AcquireOne));
            var acquireArray = new HarmonyMethod(typeof(FinalMeshes), nameof(AcquireArray));
            var acquireList = new HarmonyMethod(typeof(FinalMeshes), nameof(AcquireList));
            foreach (var m in typeof(Mesh).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            {
                var ps = m.GetParameters();
                if (ps.Length == 0) continue;
                var first = ps[0].ParameterType;
                HarmonyMethod chosen = null;
                if (m.Name == "CombineMeshes" && first == typeof(CombineInstance[])) chosen = combine;
                else if (m.Name == "AcquireReadOnlyMeshData" && first == typeof(Mesh)) chosen = acquireOne;
                else if (m.Name == "AcquireReadOnlyMeshData" && first == typeof(Mesh[])) chosen = acquireArray;
                else if (m.Name == "AcquireReadOnlyMeshData" && first == typeof(List<Mesh>)) chosen = acquireList;
                if (chosen != null) actions.Add(() => harmony.Patch(m, prefix: chosen));
            }

            actions.Add(() => harmony.Patch(build, postfix: new HarmonyMethod(typeof(FinalMeshes), nameof(NoteBuilt))));
            actions.Add(() => harmony.Patch(process,
                prefix: new HarmonyMethod(typeof(FinalMeshes), nameof(BeginPrefab)),
                finalizer: new HarmonyMethod(typeof(FinalMeshes), nameof(EndPrefab))));
            actions.Add(() => harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(FinalMeshes), nameof(EndLoad))));
            actions.Add(() => harmony.Patch(isReadable, postfix: new HarmonyMethod(typeof(FinalMeshes), nameof(ReportReadable))));
            if (Early) actions.Add(() => harmony.Patch(placeMethods[0], postfix: new HarmonyMethod(typeof(FinalMeshes), nameof(EarlyPass)) { priority = Priority.Last }));

            foreach (var apply in actions) apply();
            installed = true;
            Debug.Log("[LoadSpeed] final meshes: readers left stock (not patched): " + (skipped.Count == 0 ? "none" : string.Join("; ", skipped)));
        }

        private static HarmonyMethod Reader(string name) => new HarmonyMethod(typeof(FinalMeshes), name) { priority = int.MaxValue };

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        // Prefix of a built model: a depth counter, so only meshes made inside the prefab chain are noted.
        private static void BeginPrefab() => ++depth;

        private static Exception EndPrefab(Exception __exception)
        {
            if (depth > 0) --depth;
            return __exception;
        }

        // Runs after the chain built a mesh; the mesh is freed later, in Tick, once the load has ended.
        private static void NoteBuilt(BuiltMesh __result)
        {
            if (depth <= 0) return;
            try { Note(__result.Mesh); }
            catch (Exception e) { Debug.LogError("[LoadSpeed] final meshes: built mesh not noted: " + e); }
        }

        // The steps shared by built and landscape meshes. A mesh is noted once.
        private static bool Note(Mesh mesh)
        {
            if (mesh == null || Entries.ContainsKey(mesh)) return false;
            Entries[mesh] = new MeshEntry();
            Waiting.Enqueue(mesh);
            ++Noted;
            return true;
        }

        // Landscape meshes are noted like built ones; a new batch asks Tick for a purge.
        private static void NoteLandscape(Mesh mesh)
        {
            if (!Note(mesh)) return;
            ++Landscape;
            purgePending = true;
        }

        private static bool LandscapeName(string name) =>
            name != null && (name.StartsWith("TS_Blocks", StringComparison.Ordinal) || name.StartsWith("TS_Land", StringComparison.Ordinal)
                || name.StartsWith("TS_Mountains", StringComparison.Ordinal) || name.StartsWith("TS_Grass", StringComparison.Ordinal));

        // Called from the scene-load callback. Each part resolves its members before its own first patch.
        internal static void InstallLandscape(Harmony harmony)
        {
            if (!installed) return;
            TryLandscapePart("island", () => ResolveIsland(harmony));
            TryLandscapePart("water", () => ResolveWater(harmony));
        }

        private static void TryLandscapePart(string part, Func<Action> resolve)
        {
            try { resolve()(); }
            catch (Exception e) { Debug.Log("[LoadSpeed] final meshes: TimberShine " + part + " left out: " + e.Message); }
        }

        private static Action ResolveIsland(Harmony harmony)
        {
            var island = Need(Types.ByName("TimberShine.IslandBuilder"), "TimberShine.IslandBuilder");
            var create = Need(AccessTools.Method(island, "CreateObjects"), "IslandBuilder.CreateObjects");
            islandOwned = Need(AccessTools.Field(island, "_owned"), "IslandBuilder._owned");
            islandSea = Need(AccessTools.Field(island, "_seaMesh"), "IslandBuilder._seaMesh");
            islandWater = Need(AccessTools.Field(island, "_waterMesh"), "IslandBuilder._waterMesh");
            var postfix = new HarmonyMethod(typeof(FinalMeshes), nameof(NoteIsland));
            return () => harmony.Patch(create, postfix: postfix);
        }

        private static Action ResolveWater(Harmony harmony)
        {
            var tile = Need(Types.ByName("TimberShine.GameWaterExtension+WaterTile"), "TimberShine.GameWaterExtension+WaterTile");
            var meshes = Need(AccessTools.Field(tile, "_meshes"), "WaterTile._meshes");
            var values = MeshValues(meshes.FieldType) ?? throw new MissingMemberException("WaterTile._meshes is neither IEnumerable<Mesh> nor Dictionary<_, Mesh>");
            var create = Need(AccessTools.Method(tile, "CreateMeshes"), "WaterTile.CreateMeshes");
            var far = Need(AccessTools.Method(tile, "CreateFarMeshes"), "WaterTile.CreateFarMeshes");
            waterField = meshes;
            waterMeshes = values;
            var postfix = new HarmonyMethod(typeof(FinalMeshes), nameof(NoteWater));
            return () => { harmony.Patch(create, postfix: postfix); harmony.Patch(far, postfix: postfix); };
        }

        // Mesh values of a field: an array or List<Mesh> (IEnumerable<Mesh>), or the values of a Dictionary<_, Mesh>.
        private static Func<object, IEnumerable> MeshValues(Type type)
        {
            if (typeof(IEnumerable<Mesh>).IsAssignableFrom(type)) return value => (IEnumerable)value;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[1] == typeof(Mesh))
                return value => ((IDictionary)value).Values;
            return null;
        }

        // Postfix of IslandBuilder.CreateObjects: every landscape mesh it owns, except its sea and water meshes.
        private static void NoteIsland(object __instance)
        {
            try
            {
                var owned = islandOwned.GetValue(__instance) as IList;
                if (owned == null) return;
                var sea = islandSea.GetValue(__instance);
                var water = islandWater.GetValue(__instance);
                foreach (var item in owned)
                {
                    var mesh = item as Mesh;
                    if (mesh == null || ReferenceEquals(mesh, sea) || ReferenceEquals(mesh, water) || !LandscapeName(mesh.name)) continue;
                    NoteLandscape(mesh);
                }
            }
            catch (Exception e) { Debug.LogError("[LoadSpeed] final meshes: TimberShine island meshes not noted: " + e); }
        }

        // Postfix of WaterTile.CreateMeshes and CreateFarMeshes: every mesh in its _meshes field.
        private static void NoteWater(object __instance)
        {
            try
            {
                var field = waterField.GetValue(__instance);
                if (field == null) return;
                var values = waterMeshes(field);
                if (values == null) return;
                foreach (var item in values) if (item is Mesh mesh && mesh != null) NoteLandscape(mesh);
            }
            catch (Exception e) { Debug.LogError("[LoadSpeed] final meshes: TimberShine water meshes not noted: " + e); }
        }

        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) { afterLoad = true; passStarted = false; }
            return __exception;
        }

        // Reports a freed mesh as readable, since reads go through the replica.
        private static void ReportReadable(Mesh __instance, ref bool __result)
        {
            if (Replaces(__instance)) __result = true;
        }

        private static bool Replaces(Mesh mesh) => unreadableNow > 0 && IsUnreadable(mesh);

        private static bool IsUnreadable(Mesh mesh) => mesh != null && Entries.TryGetValue(mesh, out var entry) && entry.Unreadable;

        // Reader prefixes: a freed mesh is read through its replica with the same method and arguments.
        private static bool ReadVoid(Mesh __instance, MethodBase __originalMethod, object[] __args)
        {
            if (!Replaces(__instance)) return true;
            Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadVector3s(Mesh __instance, MethodBase __originalMethod, object[] __args, ref Vector3[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (Vector3[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadVector4s(Mesh __instance, MethodBase __originalMethod, object[] __args, ref Vector4[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (Vector4[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadVector2s(Mesh __instance, MethodBase __originalMethod, object[] __args, ref Vector2[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (Vector2[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadColors(Mesh __instance, MethodBase __originalMethod, object[] __args, ref Color[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (Color[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadColor32s(Mesh __instance, MethodBase __originalMethod, object[] __args, ref Color32[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (Color32[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadInts(Mesh __instance, MethodBase __originalMethod, object[] __args, ref int[] __result)
        {
            if (!Replaces(__instance)) return true;
            __result = (int[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        // Calls the same Mesh method on the replica. The replica is not a freed entry, so this call is not intercepted again.
        private static object Forward(Mesh mesh, MethodBase original, object[] args)
        {
            ++Reads;
            if (!afterLoad) ++earlyReads;
            try { return original.Invoke(ReplicaOf(mesh), args); }
            catch (TargetInvocationException e) { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
        }

        // Clone of a freed mesh: the clone is made from a readable replica instead.
        private static void CloneArgument(ref UnityEngine.Object __0)
        {
            if (unreadableNow == 0) return;
            var mesh = __0 as Mesh;
            if (mesh == null || !IsUnreadable(mesh)) return;
            __0 = ReplicaOf(mesh);
        }

        // CombineMeshes: a copy of the array with each freed mesh replaced by its replica.
        private static void CombineArray(ref CombineInstance[] __0)
        {
            if (unreadableNow == 0 || __0 == null) return;
            CombineInstance[] copy = null;
            for (var i = 0; i < __0.Length; i++)
            {
                if (!IsUnreadable(__0[i].mesh)) continue;
                if (copy == null) copy = (CombineInstance[])__0.Clone();
                copy[i].mesh = ReplicaOf(__0[i].mesh);
            }
            if (copy != null) __0 = copy;
        }

        private static void AcquireOne(ref Mesh __0)
        {
            if (!Replaces(__0)) return;
            __0 = ReplicaOf(__0);
        }

        private static void AcquireArray(ref Mesh[] __0)
        {
            if (unreadableNow == 0 || __0 == null) return;
            Mesh[] copy = null;
            for (var i = 0; i < __0.Length; i++)
            {
                if (!IsUnreadable(__0[i])) continue;
                if (copy == null) copy = (Mesh[])__0.Clone();
                copy[i] = ReplicaOf(__0[i]);
            }
            if (copy != null) __0 = copy;
        }

        private static void AcquireList(ref List<Mesh> __0)
        {
            if (unreadableNow == 0 || __0 == null) return;
            List<Mesh> copy = null;
            for (var i = 0; i < __0.Count; i++)
            {
                if (!IsUnreadable(__0[i])) continue;
                if (copy == null) copy = new List<Mesh>(__0);
                copy[i] = ReplicaOf(__0[i]);
            }
            if (copy != null) __0 = copy;
        }

        // Called every frame from GraphCheck. Destroys old replicas, then frees the meshes waiting, for up to 3 ms per frame.
        internal static void Tick()
        {
            SweepReplicas();
            if (!afterLoad || Waiting.Count == 0) return;
            if (purgePending) { purgePending = false; Purge(); }
            if (!passStarted) { passStarted = true; Purge(); keep = CollectKeep(); }
            if (state != "on") { Waiting.Clear(); return; }
            if (!passOpen && !passDone) { passOpen = true; passBefore = MemoryReading.Take(); }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (Waiting.Count > 0)
            {
                Handle(Waiting.Dequeue());
                if (state != "on") { Waiting.Clear(); return; }
                if (Spent(start) > BudgetMs) break;
            }
            if (Waiting.Count == 0 && passOpen) { passOpen = false; passDone = true; passAfter = MemoryReading.Take(); }
            if (Waiting.Count == 0 && Freed > loggedFreed) { loggedFreed = Freed; Debug.Log("[LoadSpeed] saved: " + Summary()); }
        }

        // One queued mesh: a mesh that must stay readable leaves the table, any other is freed.
        private static void Handle(Mesh mesh)
        {
            if (Entries.TryGetValue(mesh, out var entry) && !entry.Unreadable)
            {
                if (mesh == null) Entries.Remove(mesh);
                else if (keep.Contains(mesh) || !mesh.isReadable || mesh.vertexCount == 0 || mesh.blendShapeCount > 0 || mesh.HasVertexAttribute(VertexAttribute.BlendWeight))
                {
                    Entries.Remove(mesh);
                    ++Kept;
                }
                else FreeOne(mesh, entry);
            }
        }

        // Postfix of WorldEntitiesLoader.InstantiateEntities: the meshes queued by then are freed, since most are made inside it.
        // Once per load. Not run when it throws. Does not set afterLoad, passStarted, passOpen or passDone: the normal pass after the load still runs.
        private static void EarlyPass()
        {
            try
            {
                if (!installed || state != "on" || earlyRan || Waiting.Count == 0) return;
                earlyRan = true;
                var before = MemoryReading.Take();
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var freedBefore = Freed;
                Purge();
                keep = CollectKeep();
                var count = Waiting.Count;
                for (var i = 0; i < count && Waiting.Count > 0; i++)
                {
                    Handle(Waiting.Dequeue());
                    if (state != "on") { Waiting.Clear(); break; }
                }
                earlyFreed = Freed - freedBefore;
                earlyMs = Spent(start);
                Debug.Log("[LoadSpeed] final meshes early: freed=" + earlyFreed + " ms=" + earlyMs.ToString("F0", CultureInfo.InvariantCulture) + " " + MemoryReading.Format(before, MemoryReading.Take()));
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] final meshes: early pass stopped: " + e.Message); }
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // Entries of meshes destroyed since the last load go; a freed one lowers the count.
        private static void Purge()
        {
            var dead = new List<Mesh>();
            foreach (var pair in Entries) if (pair.Key == null) dead.Add(pair.Key);
            foreach (var mesh in dead)
            {
                if (Entries[mesh].Unreadable) --unreadableNow;
                Entries.Remove(mesh);
            }
        }

        // Meshes that colliders, skinned renderers and particle systems use: they must stay readable.
        private static HashSet<Mesh> CollectKeep()
        {
            var set = new HashSet<Mesh>(SlimVariants.ByReference.Instance);
            foreach (var c in Resources.FindObjectsOfTypeAll<MeshCollider>()) if (c.sharedMesh != null) set.Add(c.sharedMesh);
            foreach (var s in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>()) if (s.sharedMesh != null) set.Add(s.sharedMesh);
            foreach (var r in Resources.FindObjectsOfTypeAll<ParticleSystemRenderer>()) if (r.mesh != null) set.Add(r.mesh);
            foreach (var p in Resources.FindObjectsOfTypeAll<ParticleSystem>()) if (p.shape.mesh != null) set.Add(p.shape.mesh);
            return set;
        }

        private static void FreeOne(Mesh mesh, MeshEntry entry)
        {
            var newLayout = Layouts.Add(LayoutKey(mesh));
            if ((SessionFreed < FullChecks || newLayout) && !SelfCheck(mesh)) return;
            var bytes = Profiler.GetRuntimeMemorySizeLong(mesh);
            mesh.UploadMeshData(true);
            entry.Unreadable = true;
            ++unreadableNow;
            ++Freed;
            ++SessionFreed;
            FreedMB += (bytes - Profiler.GetRuntimeMemorySizeLong(mesh)) / MB;
        }

        // Before freeing: the mesh and a replica made from the graphics card must hold the same data. The replica is destroyed here.
        private static bool SelfCheck(Mesh mesh)
        {
            Mesh replica = null;
            try
            {
                var before = Read(mesh);
                replica = MakeReplica(mesh);
                if (Same(before, Read(replica))) return true;
                Fail("contents differ from the replica", mesh, null);
            }
            catch (Exception e) { Fail("read or replica", mesh, e); }
            finally { if (replica != null) UnityEngine.Object.Destroy(replica); }
            return false;
        }

        // Stops freeing for the session. Entries already freed stay in the table, so their readers keep using replicas.
        private static void Fail(string step, Mesh mesh, Exception error)
        {
            ++CheckFailures;
            state = "unsupported";
            Debug.LogError("[LoadSpeed] final meshes self-check failed (" + step + ", " + mesh.name + "): no more meshes freed this session. " + (error == null ? "" : error.ToString()));
        }

        private static string LayoutKey(Mesh mesh)
        {
            var sb = new StringBuilder();
            foreach (var a in mesh.GetVertexAttributes()) sb.Append(a.attribute).Append(':').Append(a.format).Append(':').Append(a.dimension).Append(':').Append(a.stream).Append(';');
            return sb.Append('|').Append(mesh.indexFormat).ToString();
        }

        private static MeshData Read(Mesh mesh)
        {
            var data = new MeshData
            {
                Vertices = mesh.vertices, Normals = mesh.normals, Tangents = mesh.tangents, Colors32 = mesh.colors32,
                Uv = mesh.uv, Uv2 = mesh.uv2, Uv3 = mesh.uv3, Indices = new int[mesh.subMeshCount][],
            };
            for (var i = 0; i < data.Indices.Length; i++) data.Indices[i] = mesh.GetIndices(i);
            return data;
        }

        private static bool Same(MeshData a, MeshData b)
        {
            if (a.Indices.Length != b.Indices.Length) return false;
            for (var i = 0; i < a.Indices.Length; i++) if (!Same(a.Indices[i], b.Indices[i])) return false;
            return Same(a.Vertices, b.Vertices) && Same(a.Normals, b.Normals) && Same(a.Tangents, b.Tangents) && Same(a.Colors32, b.Colors32)
                && Same(a.Uv, b.Uv) && Same(a.Uv2, b.Uv2) && Same(a.Uv3, b.Uv3);
        }

        private static bool Same<T>(T[] a, T[] b)
        {
            if (a.Length != b.Length) return false;
            var eq = EqualityComparer<T>.Default;
            for (var i = 0; i < a.Length; i++) if (!eq.Equals(a[i], b[i])) return false;
            return true;
        }

        // Readable copy of a freed mesh, made from the graphics card. Kept for 1 s, then destroyed by SweepReplicas.
        private static Mesh ReplicaOf(Mesh mesh)
        {
            if (Replicas.TryGetValue(mesh, out var record)) return record.Mesh;
            var replica = MakeReplica(mesh);
            Replicas[mesh] = new ReplicaRecord { Mesh = replica, Made = Time.realtimeSinceStartup };
            ++Replicated;
            return replica;
        }

        private static Mesh MakeReplica(Mesh mesh)
        {
            var replica = new Mesh { name = mesh.name };
            try
            {
                var attributes = mesh.GetVertexAttributes();
                replica.SetVertexBufferParams(mesh.vertexCount, attributes);
                foreach (var stream in attributes.Select(a => a.stream).Distinct())
                {
                    using (var source = mesh.GetVertexBuffer(stream))
                    {
                        var size = source.count * source.stride;
                        var bytes = new byte[size];
                        source.GetData(bytes);
                        replica.SetVertexBufferData(bytes, 0, 0, size, stream, CopyFlags);
                    }
                }
                using (var index = mesh.GetIndexBuffer())
                {
                    if (index != null)
                    {
                        replica.SetIndexBufferParams(index.count, mesh.indexFormat);
                        var bytes = new byte[index.count * index.stride];
                        index.GetData(bytes);
                        replica.SetIndexBufferData(bytes, 0, 0, bytes.Length, CopyFlags);
                    }
                }
                replica.subMeshCount = mesh.subMeshCount;
                for (var i = 0; i < mesh.subMeshCount; i++) replica.SetSubMesh(i, mesh.GetSubMesh(i), CopyFlags);
                replica.bounds = mesh.bounds;
                return replica;
            }
            catch (Exception)
            {
                UnityEngine.Object.Destroy(replica);
                throw;
            }
        }

        // Replicas older than 1 s, and replicas of destroyed meshes, are destroyed here.
        private static void SweepReplicas()
        {
            if (Replicas.Count == 0) return;
            var now = Time.realtimeSinceStartup;
            var old = new List<Mesh>();
            foreach (var pair in Replicas) if (pair.Key == null || now - pair.Value.Made >= 1f) old.Add(pair.Key);
            foreach (var mesh in old)
            {
                UnityEngine.Object.Destroy(Replicas[mesh].Mesh);
                Replicas.Remove(mesh);
            }
        }

        // True while a pass is queued or running; UnityGiveBack waits for it.
        internal static bool Busy => state == "on" && (passOpen || Waiting.Count > 0);

        internal static void ClearScene()
        {
            // Entries and the queue stay: a freed mesh must still be readable after the scene unloads.
            afterLoad = false;
            passStarted = false;
            passOpen = passDone = false;
            keep.Clear();
            Noted = Freed = Kept = Replicated = Reads = CheckFailures = Landscape = 0;
            earlyRan = false;
            earlyFreed = earlyReads = 0;
            earlyMs = 0;
            loggedFreed = 0;
            FreedMB = 0;
            foreach (var record in Replicas.Values) UnityEngine.Object.Destroy(record.Mesh);
            Replicas.Clear();
        }

        // The pass readings: working set, private bytes and Unity's allocated memory before the first free and after the last one.
        private static string PassText() => passDone ? MemoryReading.Format(passBefore, passAfter) : "pass=" + (passOpen ? "open" : "none");

        internal static string Summary() => installed
            ? $"finalMeshes={state} noted={Noted} freed={Freed} freedMB={FreedMB.ToString("F1", CultureInfo.InvariantCulture)} kept={Kept} replicas={Replicated} reads={Reads} checkFailures={CheckFailures} early={(Early ? "on" : "off")} earlyFreed={earlyFreed} earlyReads={earlyReads} earlyMs={earlyMs.ToString("F0", CultureInfo.InvariantCulture)} landscape={Landscape} {PassText()}"
            : "finalMeshes=stock";
    }
}
