using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Timberborn.MechanicalSystem;
using Timberborn.ModManagerScene;
using Timberborn.SingletonSystem;
using Timberborn.BaseComponentSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Each MechanicalGraph.AddNode calls MechanicalGraphRegistry.AddGraph, which runs
    // graph.Nodes.Count() == 1. Nodes is HashSet.Select(identity), so Count() walks the whole set. Joining two
    // networks moves every node into a new graph one by one, so building an n-node network on load costs O(n^3).
    // The sampled profile of a 1,557-beaver test save put ~62 s of a 190 s load under MechanicalNode.OnEnterFinishedState.
    // This prefix answers the same "is this a one-node graph?" question with HashSet.Count (O(1)) and lets the
    // original body run only in that case, so registry contents and events are unchanged.
    public sealed class LoadSpeedStarter : IModStarter
    {
        public void StartMod(IModEnvironment environment)
        {
            var harmony = new Harmony("LocalAI.LoadSpeed");
            var args = Environment.GetCommandLineArgs();
            // Each fix installs on its own; one that cannot resolve its game members stays stock and logs why.
            // A fix runs when its Mod Settings switch is on (default) and no -loadSpeedNo... flag turns it off.
            Types.Enabled = LoadSpeedSettings.Stored("TypeCache") && !args.Contains("-loadSpeedNoTypeCache");
            Types.Verify = args.Contains("-loadSpeedVerify");
            GraphCountPatch.Enabled = LoadSpeedSettings.Stored("GraphCount") && !args.Contains("-loadSpeedNoGraphCount");
            PathChildIndex.Verify = args.Contains("-loadSpeedVerify");
            TerrainBlockers.Verify = PathChildIndex.Verify;
            LazyToolPreviews.Verify = PathChildIndex.Verify && !args.Contains("-loadSpeedVerifyNoToolPreviews"); // building every preview ran out of memory on a large test save
            FlatBannerIndex.Verify = PathChildIndex.Verify;
            TerrainColliderChunks.Enabled = LoadSpeedSettings.Stored("TerrainColliders") && !args.Contains("-loadSpeedNoTerrainColliders");
            DecalEventList.Enabled = LoadSpeedSettings.Stored("DecalEvent") && !args.Contains("-loadSpeedNoDecalEvent");
            MergeableDefer.Buildings = LoadSpeedSettings.Stored("BuildingModelDefer") && !args.Contains("-loadSpeedNoBuildingModelDefer");
            DynamicModelNames.Enabled = LoadSpeedSettings.Stored("DynamicModelNames") && !args.Contains("-loadSpeedNoDynamicModelNames");
            YielderRangeIndex.Enabled = LoadSpeedSettings.Stored("YielderRangeIndex") && !args.Contains("-loadSpeedNoYielderRangeIndex");
            YielderRangeIndex.Verify = args.Contains("-loadSpeedVerify");
            LazyPlantingPreviews.Enabled = LoadSpeedSettings.Stored("LazyPlantingPreviews") && !args.Contains("-loadSpeedNoLazyPlantingPreviews");
            LazyPlantingPreviews.Verify = args.Contains("-loadSpeedVerify");
            DirectSaveJson.Enabled = LoadSpeedSettings.Stored("DirectSaveJson") && !args.Contains("-loadSpeedNoDirectSaveJson");
            DirectSaveJson.Verify = args.Contains("-loadSpeedVerify");
            DirectSaveJson.Bench = args.Contains("-loadSpeedSaveBench");
            AsyncSave.Enabled = LoadSpeedSettings.Stored("AsyncSave") && !args.Contains("-loadSpeedNoAsyncSave");
            AsyncSave.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedSaveBench");
            MoreModLogsClock.Enabled = LoadSpeedSettings.Stored("MoreModLogsClock") && !args.Contains("-loadSpeedNoMoreModLogsClock");
            T3mpWrapperCache.Enabled = LoadSpeedSettings.Stored("T3mpWrapperCache") && !args.Contains("-loadSpeedNoT3mpWrapperCache");
            OrdinalAssetPaths.Enabled = args.Contains("-loadSpeedOrdinalAssetPaths"); // 2026-12-21 17:11: patching the closed iterator broke the shared generic code (InvalidCastException in AssetLoader, 0/7); off until redone
            OrdinalAssetPaths.Verify = args.Contains("-loadSpeedVerify");
            MergeableDefer.Enabled = LoadSpeedSettings.Stored("MergeableDefer") && !args.Contains("-loadSpeedNoMergeableDefer");
            ButtressEvents.Enabled = LoadSpeedSettings.Stored("ButtressEvents") && !args.Contains("-loadSpeedNoButtressEvents");
            TubeTrackerEvents.Enabled = LoadSpeedSettings.Stored("TubeTrackerEvents") && !args.Contains("-loadSpeedNoTubeTrackerEvents");
            TubeTrackerEvents.DeferInLoad = !args.Contains("-loadSpeedNoTubeLoadDefer");
            TubeTrackerEvents.Verify = args.Contains("-loadSpeedVerify");
            EventCensus.Enabled = args.Contains("-loadSpeedEventCensus");
            SlimVariants.Enabled = LoadSpeedSettings.Stored("SlimVariants") && !args.Contains("-loadSpeedNoSlimVariants");
            SlimVariants.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifySlimVariants");
            ModelTagStrip.Enabled = LoadSpeedSettings.Stored("ModelTagStrip") && !args.Contains("-loadSpeedNoModelTagStrip");
            FlatBannerIndex.Enabled = LoadSpeedSettings.Stored("FlatBannerIndex") && !args.Contains("-loadSpeedNoFlatBannerIndex");
            TerrainBlockers.Enabled = LoadSpeedSettings.Stored("TerrainBlockers") && !args.Contains("-loadSpeedNoTerrainBlockers");
            PathTemplates.Enabled = LoadSpeedSettings.Stored("PathTemplate") && !args.Contains("-loadSpeedNoPathTemplate");
            Install("path variants hidden in templates (enabled=" + PathTemplates.Enabled + ")", null, () => PathTemplates.Install(harmony));
            NaturalTemplates.Enabled = LoadSpeedSettings.Stored("NaturalTemplate") && !args.Contains("-loadSpeedNoNaturalTemplate");
            Install("plant lifecycle models hidden in templates (enabled=" + NaturalTemplates.Enabled + ")", null, () => NaturalTemplates.Install(harmony));
            ColliderTemplates.Enabled = LoadSpeedSettings.Stored("ColliderTemplate") && !args.Contains("-loadSpeedNoColliderTemplate");
            Install("hidden-model colliders disabled in templates (enabled=" + ColliderTemplates.Enabled + ")", null, () => ColliderTemplates.Install(harmony));
            StageTemplates.Enabled = LoadSpeedSettings.Stored("StageTemplate") && !args.Contains("-loadSpeedNoStageTemplate");
            Install("construction stages hidden in templates (enabled=" + StageTemplates.Enabled + ")", null, () => StageTemplates.Install(harmony));
            LazyToolPreviews.Enabled = LoadSpeedSettings.Stored("LazyToolPreview") && !args.Contains("-loadSpeedNoLazyToolPreview");
            Install("ordinal path test in mod asset providers (enabled=" + OrdinalAssetPaths.Enabled + ")", null, () => OrdinalAssetPaths.Install(harmony));
            Install("building-tool previews made on first use (enabled=" + LazyToolPreviews.Enabled + ")", null, () => LazyToolPreviews.Install(harmony));
            LoadBar.Enabled = LoadSpeedSettings.Stored("LoadBar") && !args.Contains("-loadSpeedNoLoadBar");
            // T3MP starts after this mod, so its loading bar is replaced once the first scene (main menu) has loaded.
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> once = null;
            once = (_, __) =>
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= once;
                // Other mods' types exist once every mod has started, which is true by the first scene.
                Install("Bobingabout dynamic model child names read once per model (enabled=" + DynamicModelNames.Enabled + ")", null, () => DynamicModelNames.Install(harmony));
                Install("farms and gatherers told only about objects in their range (enabled=" + YielderRangeIndex.Enabled + ")", null, () => YielderRangeIndex.Install(harmony));
                Install("planting previews built when first shown (enabled=" + LazyPlantingPreviews.Enabled + ")", null, () => LazyPlantingPreviews.Install(harmony));
                Install("saves written as JSON without a second copy of the world (enabled=" + DirectSaveJson.Enabled + ")", null, () => DirectSaveJson.Install(harmony));
                Install("queued saves written and compressed in the background (enabled=" + AsyncSave.Enabled + ")", null, () => { AsyncSave.Install(harmony); if (DirectSaveJson.Bench) AsyncSave.InstallCheck(harmony); });
                Install("More Mod Logs timing clock without time-zone lookups (enabled=" + MoreModLogsClock.Enabled + ")", null, () => MoreModLogsClock.Install(harmony));
                Install("T3MP event wrappers built once per event type (enabled=" + T3mpWrapperCache.Enabled + ")", null, () => T3mpWrapperCache.Install(harmony));
                Install("TimberPhysics terrain colliders in chunks of 128 (enabled=" + TerrainColliderChunks.Enabled + ")", null, () => TerrainColliderChunks.Install(harmony));
                Install("Building Decal reload handlers kept in a list (enabled=" + DecalEventList.Enabled + ")", null, () => DecalEventList.Install(harmony));
                Install("Bobingabout mergeable models (enabled=" + MergeableDefer.Enabled + ") and building model visibility (enabled=" + MergeableDefer.Buildings + ") set once after load", null, () => MergeableDefer.Install(harmony));
                Install("Japanese Buttress events only for nearby buttresses (enabled=" + ButtressEvents.Enabled + ")", null, () => ButtressEvents.Install(harmony));
                Install("event subscriber census (enabled=" + EventCensus.Enabled + ")", null, () => EventCensus.Install(harmony));
                Install("hidden shape variants left out of templates (enabled=" + SlimVariants.Enabled + ")", null, () => SlimVariants.Install(harmony));
                Install("model name tags dropped from optimized prefabs (enabled=" + ModelTagStrip.Enabled + ")", null, () => ModelTagStrip.Install(harmony));
                Install("one tube listener for all beavers' tube trackers (enabled=" + TubeTrackerEvents.Enabled + ")", null, () => TubeTrackerEvents.Install(harmony));
                Install("Flat Banner checks over a cell index during batch load (enabled=" + FlatBannerIndex.Enabled + ")", null, () => FlatBannerIndex.Install(harmony));
                Install("loading bar under the loading label, visible without focus (enabled=" + LoadBar.Enabled + ")", null, () => LoadBar.Install(harmony));
            };
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += once;
            Install("terrain-blocker event lookup (enabled=" + TerrainBlockers.Enabled + ")", null, () => TerrainBlockers.Install(harmony));
            // Every static that points into a world is dropped when a scene unloads, so no reload keeps the old world alive.
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += _ => ClearSceneState();
            var check = new GameObject("LoadSpeed graph check");
            UnityEngine.Object.DontDestroyOnLoad(check);
            check.AddComponent<GraphCheck>();
            Install("O(1) node count in MechanicalGraphRegistry.AddGraph (enabled=" + GraphCountPatch.Enabled + ")", null, () =>
                harmony.Patch(AccessTools.Method(typeof(MechanicalGraphRegistry), nameof(MechanicalGraphRegistry.AddGraph)),
                    prefix: new HarmonyMethod(typeof(GraphCountPatch), nameof(GraphCountPatch.AddGraphPrefix))));
            Install("union-by-size in MechanicalGraphFactory.Join", args.Contains("-loadSpeedNoGraphUnion") ? "-loadSpeedNoGraphUnion" : !LoadSpeedSettings.Stored("GraphUnion") ? "Mod Settings" : null, () =>
            {
                GraphUnion.Init();
                harmony.Patch(AccessTools.Method(Types.ByName("Timberborn.MechanicalSystem.MechanicalGraphFactory"), "Join"),
                    prefix: new HarmonyMethod(typeof(GraphUnion), nameof(GraphUnion.JoinPrefix)));
            });
            Install("child-name index in DynamicPathModel.InitializeModels", args.Contains("-loadSpeedNoPathChildIndex") ? "-loadSpeedNoPathChildIndex" : !LoadSpeedSettings.Stored("PathChildIndex") ? "Mod Settings" : null, () =>
            {
                harmony.Patch(AccessTools.Method(Types.ByName("Timberborn.PathSystem.DynamicPathModel"), "InitializeModels"),
                    prefix: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.Begin)),
                    finalizer: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.End)));
                harmony.Patch(AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildRecursive"),
                    prefix: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.FindPrefix)));
            });
        }

        private static void ClearSceneState()
        {
            GraphCountPatch.Registry = null;
            GraphCheck.Reported = null;
            TerrainBlockers.ClearScene();
            PathTemplates.ClearScene();
            StageTemplates.ClearScene();
            ColliderTemplates.ClearScene();
            NaturalTemplates.ClearScene();
            LazyToolPreviews.ClearScene();
            FlatBannerIndex.ClearScene();
            TerrainColliderChunks.ClearScene();
            TubeTrackerEvents.ClearScene();
            ModelTagStrip.ClearScene();
            SlimVariants.ClearScene();
            ButtressEvents.ClearScene();
            YielderRangeIndex.ClearScene();
            LazyPlantingPreviews.ClearScene();
            DirectSaveJson.ClearScene();
            AsyncSave.ClearScene();
            MergeableDefer.ClearScene();
        }

        private static void Install(string name, string disabledBy, Action patch)
        {
            if (disabledBy != null) { Debug.Log($"[LoadSpeed] skipped ({disabledBy}): {name}"); return; }
            try { patch(); Debug.Log("[LoadSpeed] installed: " + name); }
            catch (Exception e) { Debug.LogError($"[LoadSpeed] not installed, stock behavior kept: {name}: {e}"); }
        }
    }

    internal static class GraphCountPatch
    {
        private static readonly AccessTools.FieldRef<MechanicalGraph, HashSet<MechanicalNode>> Nodes =
            AccessTools.FieldRefAccess<MechanicalGraph, HashSet<MechanicalNode>>("_nodes");

        public static bool Enabled = true;
        public static MechanicalGraphRegistry Registry;
        public static float LastCall;

        // Also records the registry for GraphCheck; with -loadSpeedNoGraphCount the stock body runs unchanged.
        public static bool AddGraphPrefix(MechanicalGraphRegistry __instance, MechanicalGraph __0)
        {
            Registry = __instance;
            LastCall = Time.realtimeSinceStartup;
            return !Enabled || Nodes(__0).Count == 1;
        }

        internal static HashSet<MechanicalNode> Of(MechanicalGraph graph) => Nodes(graph);
    }

    // Stock Join creates an empty graph and moves every node of every joined graph into it, so a network
    // that grows one node at a time is rebuilt from scratch on each join: O(n^2) node moves on load. Union by size
    // keeps the largest graph and moves only the others' nodes into it (each node moves O(log n) times).
    // Same final node sets, counters (sums of node actuals) and registry contents; Created/Removed events still
    // fire for the graphs that appear or disappear. Stock marks the merged graph dirty for model updates through
    // the GeneratorAdded events of moved generators; when the kept graph already has generators, one
    // GeneratorAdded event is posted for it so its shaft models refresh as they would after a stock join.
    internal static class GraphUnion
    {
        private static AccessTools.FieldRef<MechanicalGraph, List<MechanicalNode>> Generators;
        private static AccessTools.FieldRef<MechanicalGraph, EventBus> Bus;
        private static Action<MechanicalGraph, MechanicalNode> AddNode;
        private static ConstructorInfo GeneratorAdded;

        // Resolved before patching, so a game update that changes these members leaves Join stock instead of failing inside a load.
        public static void Init()
        {
            Generators = AccessTools.FieldRefAccess<MechanicalGraph, List<MechanicalNode>>("_generators");
            Bus = AccessTools.FieldRefAccess<MechanicalGraph, EventBus>("_eventBus");
            AddNode = AccessTools.MethodDelegate<Action<MechanicalGraph, MechanicalNode>>(AccessTools.Method(typeof(MechanicalGraph), "AddNode"));
            GeneratorAdded = AccessTools.Constructor(Types.ByName("Timberborn.MechanicalSystem.MechanicalGraphGeneratorAddedEvent"), new[] { typeof(MechanicalGraph) })
                ?? throw new MissingMethodException("MechanicalGraphGeneratorAddedEvent(MechanicalGraph)");
        }
        private static readonly List<MechanicalGraph> Graphs = new List<MechanicalGraph>();

        public static bool JoinPrefix(IEnumerable<MechanicalGraph> __0)
        {
            Graphs.Clear();
            Graphs.AddRange(__0);
            MechanicalGraph kept = null;
            foreach (var g in Graphs)
                if (kept == null || GraphCountPatch.Of(g).Count > GraphCountPatch.Of(kept).Count) kept = g;
            var moved = false;
            foreach (var g in Graphs)
            {
                if (ReferenceEquals(g, kept)) continue;
                foreach (var node in GraphCountPatch.Of(g).ToArray()) { AddNode(kept, node); moved = true; }
            }
            if (moved && kept != null && Generators(kept).Count > 0) Bus(kept).Post(GeneratorAdded.Invoke(new object[] { kept }));
            Graphs.Clear();
            return false;
        }
    }
}

namespace LoadSpeed
{
    // DynamicPathModel.InitializeModels (once per path, ~18,600 in a 1,557-beaver test save) makes 12 FindChild calls on
    // the same model; each one walks the hierarchy depth-first and reads Object.name, which allocates a new string
    // per visited node. While InitializeModels runs on one path, this builds a name index for that path once, in
    // the same depth-first order, keeping the first match per name, and answers FindChildRecursive from it. Only
    // SetActive and material changes happen in between, so names and order cannot change; the stock search runs
    // for any other root and outside InitializeModels.
    internal static class PathChildIndex
    {
        private static GameObject root;
        public static bool Verify;
        public static long Lookups, Mismatches;

        // The reference answer for -loadSpeedVerify, from Unity's own hierarchy walk instead of the index:
        // GetComponentsInChildren lists parents before their children and siblings in order, starting with the parent itself.
        private static Transform FirstByName(Transform parent, string name)
        {
            foreach (var candidate in parent.GetComponentsInChildren<Transform>(true))
                if (candidate != parent && candidate.name == name) return candidate;
            return null;
        }

        private static readonly Dictionary<string, Transform> Index = new Dictionary<string, Transform>();

        public static void Begin(BaseComponent __instance)
        {
            root = __instance.GameObject;
            Index.Clear();
            Fill(root.transform);
        }

        public static Exception End(Exception __exception)
        {
            root = null;
            Index.Clear();
            return __exception;
        }

        // Same preorder as the stock search: a child is checked before its own children, then the next sibling.
        private static void Fill(Transform parent)
        {
            for (var i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                Index.TryAdd(child.name, child);
                Fill(child);
            }
        }

        public static bool FindPrefix(GameObject __0, string __1, ref Transform __result)
        {
            if (root == null || !ReferenceEquals(__0, root)) return true;
            __result = Index.TryGetValue(__1, out var hit) ? hit : null;
            ++Lookups;
            if (Verify && !ReferenceEquals(__result, FirstByName(root.transform, __1))) ++Mismatches;
            return false;
        }
    }
}

namespace LoadSpeed
{
    // Correctness evidence for A/B: once graph building has been quiet for 3 s after a load, logs a summary
    // of every power network that does not depend on graph identity or hash order. Both arms run it (the baseline
    // arm installs the mod with every fix switched off), so equal lines mean equal networks.
    internal sealed class GraphCheck : MonoBehaviour
    {
        public static MechanicalGraphRegistry Reported;

        private void Update()
        {
            var registry = GraphCountPatch.Registry;
            if (registry == null || ReferenceEquals(registry, Reported) || Time.realtimeSinceStartup - GraphCountPatch.LastCall < 3f) return;
            Reported = registry;
            try
            {
                var graphs = registry.MechanicalGraphs;
                var sizes = graphs.Select(g => GraphCountPatch.Of(g).Count).OrderByDescending(n => n).ToList();
                long sumSquares = sizes.Sum(n => (long)n * n);
                Debug.Log($"[LoadSpeed] graphs={graphs.Count} nodes={sizes.Sum()} sumSquares={sumSquares} largest={string.Join(",", sizes.Take(5))} "
                    + $"generators={graphs.Sum(g => g.Generators.Count)} batteries={graphs.Sum(g => g.Batteries.Count)} "
                    + $"supply={graphs.Sum(g => g.PowerSupply)} demand={graphs.Sum(g => g.PowerDemand)} "
                    + $"charge={graphs.Sum(g => g.BatteryCharge)} capacity={graphs.Sum(g => g.BatteryCapacity)} "
                    + $"pathLookups={PathChildIndex.Lookups} pathMismatches={(PathChildIndex.Verify ? PathChildIndex.Mismatches.ToString() : "unchecked")} "
                    + TerrainBlockers.Summary() + " " + PathTemplates.Summary() + " " + StageTemplates.Summary() + " " + ColliderTemplates.Summary() + " " + NaturalTemplates.Summary() + " " + LazyToolPreviews.Summary() + " " + FlatBannerIndex.Summary() + " " + $"terrainColliders={TerrainColliderChunks.Made} " + TubeTrackerEvents.Summary() + " " + ButtressEvents.Summary() + " " + MergeableDefer.Summary() + " "  + OrdinalAssetPaths.Summary() + " " + DynamicModelNames.Summary() + " " + YielderRangeIndex.Summary() + " " + LazyPlantingPreviews.Summary() + " " + DirectSaveJson.Summary() + " " + AsyncSave.Summary() + " " + ModelTagStrip.Summary() + " " + SlimVariants.Summary() + " " + Types.Summary() + $" t3mpWrappers={T3mpWrapperCache.Calls} moreModLogsPatched={MoreModLogsClock.Patched} "
                    + $"orphans={graphs.Sum(g => GraphCountPatch.Of(g).Count(n => !ReferenceEquals(n.Graph, g)))}");
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] graph check failed: " + e.Message); }
            try { EventCensus.Report(); }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] event census failed: " + e.Message); }
            if (DirectSaveJson.Bench && DirectSaveJson.Saver != null)
            {
                try { DirectSaveJson.RunBench(DirectSaveJson.Saver); }
                catch (Exception e) { Debug.LogWarning("[LoadSpeed] save bench failed: " + e); }
                try { AsyncSave.RunCheck(DirectSaveJson.Saver); }
                catch (Exception e) { Debug.LogWarning("[LoadSpeed] background save check failed: " + e); }
            }
        }
    }
}
