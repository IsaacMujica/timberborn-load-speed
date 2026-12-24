using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (path network). NavMeshUpdater keeps three navigation sources for the terrain (regular, preview,
    // instant) and three for the roads, each with one NavMeshSourceNode per map cell. Most cells hold the same edges and
    // blockages in all three copies, and each copy has its own list. After a load, cells with equal contents in the same
    // trio share one list. A shared list is never changed: the four node methods that change the lists first give the node
    // its own copy (copy on write). Only the lists that remain are trimmed of spare capacity.
    // The game's navigation types are internal, so they are named only through Types, and the pass runs in ShareLists
    // closed over the node and edge types with MakeGenericType (as NavMeshLists does).
    internal static class NavShare
    {
        internal static bool Enabled = true, Verify;
        internal static long ListsSeen, ListsShared, ElementsShared, Detached, PassMs, Mismatches;
        // Every list object used by more than one node. Filled only by the share pass, read afterwards.
        internal static readonly HashSet<object> Shared = new HashSet<object>(SlimVariants.ByReference.Instance);
        private static bool installed, pending;
        private static object updater;
        private static FieldInfo[] sourceFields;
        private static Action<object[]> runPass;
        private static Action<object> detachEdges, detachBlockages;
        private static readonly string[] SourceNames =
        {
            "_terrainNavMeshSource", "_previewTerrainNavMeshSource", "_instantTerrainNavMeshSource",
            "_roadNavMeshSource", "_previewRoadNavMeshSource", "_instantRoadNavMeshSource",
        };

        // Every member is resolved before the first patch, so a changed game leaves this switch stock.
        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var updaterType = Need(Types.ByName("Timberborn.Navigation.NavMeshUpdater"), "NavMeshUpdater");
            var nodeType = Need(Types.ByName("Timberborn.Navigation.NavMeshSourceNode"), "NavMeshSourceNode");
            var load = Need(AccessTools.Method(updaterType, "Load"), "NavMeshUpdater.Load");
            var loadAll = Need(AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll"), "SingletonLifecycleService.LoadAll");
            var fields = new FieldInfo[SourceNames.Length];
            for (var i = 0; i < SourceNames.Length; i++) fields[i] = Need(AccessTools.Field(updaterType, SourceNames[i]), SourceNames[i]);
            var edgesField = Need(AccessTools.Field(nodeType, "_edges"), "NavMeshSourceNode._edges");
            var blockagesField = Need(AccessTools.Field(nodeType, "_blockages"), "NavMeshSourceNode._blockages");
            if (!edgesField.FieldType.IsGenericType || edgesField.FieldType.GetGenericTypeDefinition() != typeof(List<>)) throw new MissingFieldException("_edges is not a List");
            if (blockagesField.FieldType != typeof(List<int>)) throw new MissingFieldException("_blockages is not a List<int>");
            var edgeType = edgesField.FieldType.GetGenericArguments()[0];
            var emptyEdges = StaticOf(nodeType, "EmptyEdges");
            var emptyBlockages = StaticOf(nodeType, "EmptyBlockages");
            // The _nodes declared on NavMeshSource itself: the terrain and road sources declare their own unused field with the same name.
            var sourceType = Need(Types.ByName("Timberborn.Navigation.NavMeshSource"), "NavMeshSource");
            var nodesField = Need(sourceType.GetField("_nodes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly), "NavMeshSource._nodes");
            if (nodesField.FieldType != nodeType.MakeArrayType()) throw new MissingFieldException("NavMeshSource._nodes is not an array of NavMeshSourceNode");
            var helper = typeof(ShareLists<,>).MakeGenericType(nodeType, edgeType);
            var init = Need(AccessTools.Method(helper, "Init"), "ShareLists.Init");
            var run = Need(AccessTools.Method(helper, "Run"), "ShareLists.Run");
            var detachE = Need(AccessTools.Method(helper, "DetachEdges"), "ShareLists.DetachEdges");
            var detachB = Need(AccessTools.Method(helper, "DetachBlockages"), "ShareLists.DetachBlockages");
            var addEdge = Need(AccessTools.Method(nodeType, "AddEdge"), "NavMeshSourceNode.AddEdge");
            var removeEdge = Need(AccessTools.Method(nodeType, "RemoveEdge"), "NavMeshSourceNode.RemoveEdge");
            var blockEdge = Need(AccessTools.Method(nodeType, "BlockEdge"), "NavMeshSourceNode.BlockEdge");
            var unblockEdge = Need(AccessTools.Method(nodeType, "UnblockEdge"), "NavMeshSourceNode.UnblockEdge");
            init.Invoke(null, new object[] { emptyEdges, emptyBlockages, sourceType, nodesField });
            sourceFields = fields;
            runPass = AccessTools.MethodDelegate<Action<object[]>>(run);
            detachEdges = AccessTools.MethodDelegate<Action<object>>(detachE);
            detachBlockages = AccessTools.MethodDelegate<Action<object>>(detachB);
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(NavShare), nameof(Captured)));
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(NavShare), nameof(EndLoad)) { priority = Priority.Last });
            // Highest priority: other mods' prefixes may change the lists, so they must see the copy already made.
            foreach (var m in new[] { addEdge, removeEdge })
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(NavShare), nameof(DetachEdges)) { priority = int.MaxValue });
            foreach (var m in new[] { blockEdge, unblockEdge })
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(NavShare), nameof(DetachBlockages)) { priority = int.MaxValue });
            installed = true;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        // Static EmptyEdges / EmptyBlockages: a field or a property. Their lists are never shared or trimmed.
        private static object StaticOf(Type type, string name)
        {
            var field = AccessTools.Field(type, name);
            if (field != null) return Need(field.GetValue(null), name);
            return Need(AccessTools.PropertyGetter(type, name)?.Invoke(null, null), name);
        }

        private static void Captured(object __instance)
        {
            updater = __instance;
            pending = true;
        }

        // Runs only after a load that succeeded; an exception from the load is returned unchanged.
        private static Exception EndLoad(Exception __exception)
        {
            if (__exception != null || !pending) return __exception;
            pending = false;
            try { Run(); }
            catch (Exception e) { Debug.LogError("[LoadSpeed] path data sharing stopped, what was shared stays valid: " + e); }
            return __exception;
        }

        private static void DetachEdges(object __instance)
        {
            if (Shared.Count == 0) return;
            detachEdges(__instance);
        }

        private static void DetachBlockages(object __instance)
        {
            if (Shared.Count == 0) return;
            detachBlockages(__instance);
        }

        private static void Run()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var sources = new object[SourceNames.Length];
            for (var i = 0; i < sources.Length; i++) sources[i] = sourceFields[i].GetValue(updater);
            runPass(sources);
            PassMs = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            Debug.Log("[LoadSpeed] saved: " + Summary());
        }

        internal static void ClearScene()
        {
            Shared.Clear();
            Shared.TrimExcess();
            updater = null;
            pending = false;
            ListsSeen = ListsShared = ElementsShared = Detached = PassMs = Mismatches = 0;
        }

        internal static string Summary() => installed
            ? $"navShare=on navShareLists={ListsShared} navShareElements={ElementsShared} navShareDetached={Detached} navShareMs={PassMs} navShareSeen={ListsSeen} navShareMismatches={(Verify ? Mismatches.ToString() : "unchecked")}"
            : "navShare=stock";

        // Closed over the game's node type and edge type. Nothing here uses reflection per node: field access is by
        // FieldRef delegates, and the whole pass is one call from NavShare.
        internal static class ShareLists<TNode, TEdge> where TNode : class
        {
            private static AccessTools.FieldRef<TNode, List<TEdge>> edges;
            private static AccessTools.FieldRef<TNode, List<int>> blockages;
            private static object emptyEdges, emptyBlockages;
            private static Type sourceType;
            private static AccessTools.FieldRef<object, TNode[]> nodesRef;

            // source and nodes: NavMeshSource and its _nodes field, resolved once in Install.
            internal static void Init(object emptyE, object emptyB, Type source, FieldInfo nodes)
            {
                edges = AccessTools.FieldRefAccess<TNode, List<TEdge>>("_edges");
                blockages = AccessTools.FieldRefAccess<TNode, List<int>>("_blockages");
                emptyEdges = emptyE;
                emptyBlockages = emptyB;
                sourceType = source;
                nodesRef = AccessTools.FieldRefAccess<object, TNode[]>(nodes);
            }

            // The node array of a source as NavMeshSource declares it. A source that is not a NavMeshSource gives null.
            private static TNode[] NodesOf(object source) => source != null && sourceType.IsInstanceOfType(source) ? nodesRef(source) : null;

            private static string Length(TNode[] nodes) => nodes == null ? "null" : nodes.Length.ToString(CultureInfo.InvariantCulture);

            // sources: terrain (0 regular, 1 preview, 2 instant) and roads (3, 4, 5), in the order of NavShare.SourceNames.
            internal static void Run(object[] sources)
            {
                var nodes = new TNode[sources.Length][];
                var hashes = new long[sources.Length];
                for (var i = 0; i < sources.Length; i++)
                {
                    nodes[i] = NodesOf(sources[i]);
                    if (NavShare.Verify && nodes[i] != null) hashes[i] = HashNodes(nodes[i]);
                }
                for (var trio = 0; trio + 2 < nodes.Length; trio += 3)
                {
                    var a = nodes[trio];
                    var p = nodes[trio + 1];
                    var n = nodes[trio + 2];
                    if (a == null || p == null || n == null || a.Length != p.Length || a.Length != n.Length)
                    {
                        Debug.LogWarning($"[LoadSpeed] path data sharing skipped a trio of navigation sources with missing or different-sized nodes (lengths {Length(a)}, {Length(p)}, {Length(n)})");
                        continue;
                    }
                    for (var i = 0; i < a.Length; i++)
                    {
                        ShareKind(a[i], p[i], n[i], edges, emptyEdges, EqualityComparer<TEdge>.Default);
                        ShareKind(a[i], p[i], n[i], blockages, emptyBlockages, EqualityComparer<int>.Default);
                    }
                }
                if (NavShare.Verify)
                    for (var i = 0; i < nodes.Length; i++)
                    {
                        if (nodes[i] == null || HashNodes(nodes[i]) == hashes[i]) continue;
                        ++NavShare.Mismatches;
                        Debug.LogError($"[LoadSpeed] path data sharing changed navigation source {i}");
                    }
            }

            // Regular (a), preview (p) and instant (n) node of one cell. A preview or instant list is linked to the regular one
            // when equal; when neither equals the regular one, the instant list is linked to the preview one.
            private static void ShareKind<T>(TNode a, TNode p, TNode n, AccessTools.FieldRef<TNode, List<T>> field, object empty, IEqualityComparer<T> comparer)
            {
                var la = Usable(a, field, empty);
                var lp = Usable(p, field, empty);
                var li = Usable(n, field, empty);
                if (la != null)
                {
                    var pLinked = lp != null && Link(p, field, la, lp, comparer);
                    var iLinked = li != null && Link(n, field, la, li, comparer);
                    if (!pLinked && !iLinked && lp != null && li != null) Link(n, field, lp, li, comparer);
                }
                else if (lp != null && li != null) Link(n, field, lp, li, comparer);
            }

            // The node's list when it may be shared: not the game's static empty list. Counted and trimmed here, before sharing.
            private static List<T> Usable<T>(TNode node, AccessTools.FieldRef<TNode, List<T>> field, object empty)
            {
                if (node == null) return null;
                var list = field(node);
                if (list == null || ReferenceEquals(list, empty)) return null;
                ++NavShare.ListsSeen;
                if (!NavShare.Shared.Contains(list)) list.TrimExcess();
                return list;
            }

            // Same object: only marked shared. Equal contents: the node takes the canonical list, its own is dropped.
            private static bool Link<T>(TNode node, AccessTools.FieldRef<TNode, List<T>> field, List<T> canon, List<T> own, IEqualityComparer<T> comparer)
            {
                if (ReferenceEquals(own, canon))
                {
                    NavShare.Shared.Add(canon);
                    return true;
                }
                if (!SameItems(own, canon, comparer)) return false;
                field(node) = canon;
                NavShare.Shared.Add(canon);
                ++NavShare.ListsShared;
                if (!NavShare.Shared.Contains(own)) NavShare.ElementsShared += own.Count;
                return true;
            }

            private static bool SameItems<T>(List<T> x, List<T> y, IEqualityComparer<T> comparer)
            {
                if (x.Count != y.Count) return false;
                for (var i = 0; i < x.Count; i++)
                    if (!comparer.Equals(x[i], y[i])) return false;
                return true;
            }

            // Copy on write: the node gets its own copy before any change, so no shared list is ever changed.
            internal static void DetachEdges(object instance)
            {
                var node = (TNode)instance;
                var list = edges(node);
                if (!NavShare.Shared.Contains(list)) return;
                edges(node) = new List<TEdge>(list);
                ++NavShare.Detached;
            }

            internal static void DetachBlockages(object instance)
            {
                var node = (TNode)instance;
                var list = blockages(node);
                if (!NavShare.Shared.Contains(list)) return;
                blockages(node) = new List<int>(list);
                ++NavShare.Detached;
            }

            // Verify only: a 64-bit FNV-style hash over every node and list, in order. Sharing must leave it unchanged.
            private static long HashNodes(TNode[] nodes)
            {
                long h = 1469598103934665603L;
                foreach (var node in nodes)
                {
                    h = Mix(h, node == null ? 0 : 1);
                    if (node == null) continue;
                    h = HashList(h, edges(node), EqualityComparer<TEdge>.Default);
                    h = HashList(h, blockages(node), EqualityComparer<int>.Default);
                }
                return h;
            }

            private static long HashList<T>(long h, List<T> list, IEqualityComparer<T> comparer)
            {
                if (list == null) return Mix(h, -1);
                h = Mix(h, list.Count);
                foreach (var item in list) h = Mix(h, comparer.GetHashCode(item));
                return h;
            }

            private static long Mix(long h, long v)
            {
                unchecked { return (h ^ v) * 1099511628211L; }
            }
        }
    }
}
