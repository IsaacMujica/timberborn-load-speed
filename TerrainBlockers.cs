using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Timberborn.BlockSystem;
using Timberborn.Common;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Every TerraformingDirectionalBlocker in the unfinished state registers itself on the EventBus and so
    // receives every EnteredUnfinishedState, ExitedUnfinishedState and EnteredFinishedState event of every building,
    // and EventBus.Register/Unregister reflect over its methods each time. On load that is (blockers x buildings)
    // handler calls; the profile showed ClearStackableIfWasBlocking, a two-line method, at 3 s of self time.
    //
    // Each of the three handlers only acts on a block object that has a block at the blocker's "below" coordinate:
    // OnEnteredUnfinishedState through IsValidBlockerBlockObject (PositionedBlocks.HasBlockAt(below)), and
    // ClearStackableIfWasBlocking through StackableBlocker, which is only ever set to such an object. So one
    // dispatcher, registered once, looks up the blockers by the event object's block coordinates and calls the
    // stock handler on just those, in registration order. Register/Unregister keep the EventBus's deferral while
    // an event is being posted. -loadSpeedVerify also scans every blocker and counts any the lookup missed.
    internal static class TerrainBlockers
    {
        public static bool Enabled = true, Verify;
        public static long Registrations, Unregistrations, Events, Calls, Mismatches;

        private static Type blockerType;
        private static FieldInfo blockObjectField, stackableDataField, perAxisField;
        private static PropertyInfo stackableProp, blockingProp, blockedByProp;
        private static MethodInfo onEnteredUnfinished, onExitedUnfinished, onEnteredFinished, isValidBlocker;
        private static MethodInfo busRegister, busUnregister;
        private static Action<EventBus, Action> invokeOrEnqueue;

        private static EventBus bus;
        private static readonly Dictionary<Vector3Int, List<Entry>> ByBelow = new Dictionary<Vector3Int, List<Entry>>();
        private static readonly Dictionary<object, Entry> Indexed = new Dictionary<object, Entry>(ReferenceComparer.Instance);
        private static readonly HashSet<object> Active = new HashSet<object>(ReferenceComparer.Instance); // both arms, for the summary
        private static long nextSeq;

        private sealed class Entry { public object Blocker; public Vector3Int Below; public long Seq; }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }

        public static void Install(Harmony harmony)
        {
            blockerType = Types.ByName("Timberborn.Terraforming.TerraformingDirectionalBlocker") ?? throw new TypeLoadException("TerraformingDirectionalBlocker");
            var dataType = AccessTools.Inner(blockerType, "BlockerData") ?? throw new TypeLoadException("BlockerData");
            blockObjectField = Need(AccessTools.Field(blockerType, "_blockObject"));
            stackableDataField = Need(AccessTools.Field(blockerType, "_blockerDataWithStackable"));
            perAxisField = Need(AccessTools.Field(blockerType, "_perAxisBlockerData"));
            stackableProp = Need(AccessTools.Property(dataType, "StackableBlocker"));
            blockingProp = Need(AccessTools.Property(dataType, "Blocking"));
            blockedByProp = Need(AccessTools.Property(dataType, "BlockedBy"));
            onEnteredUnfinished = Need(AccessTools.Method(blockerType, "OnEnteredUnfinishedState", new[] { typeof(EnteredUnfinishedStateEvent) }));
            onExitedUnfinished = Need(AccessTools.Method(blockerType, "OnExitedUnfinishedState", new[] { typeof(ExitedUnfinishedStateEvent) }));
            onEnteredFinished = Need(AccessTools.Method(blockerType, "OnEnteredFinishedState", new[] { typeof(EnteredFinishedStateEvent) }));
            isValidBlocker = Need(AccessTools.Method(blockerType, "IsValidBlockerBlockObject", new[] { typeof(BlockObject), typeof(Vector3Int) }));
            busRegister = Need(AccessTools.Method(typeof(EventBus), nameof(EventBus.Register), new[] { typeof(object) }));
            busUnregister = Need(AccessTools.Method(typeof(EventBus), nameof(EventBus.Unregister), new[] { typeof(object) }));
            invokeOrEnqueue = AccessTools.MethodDelegate<Action<EventBus, Action>>(Need(AccessTools.Method(typeof(EventBus), "InvokeOrEnqueue", new[] { typeof(Action) })));

            // The dispatcher is exact only if the blocker handles no events beyond the three it reroutes.
            var handled = blockerType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.GetCustomAttribute<OnEventAttribute>() != null).Select(m => m.Name).OrderBy(n => n).ToArray();
            var expected = new[] { onEnteredFinished.Name, onEnteredUnfinished.Name, onExitedUnfinished.Name }.OrderBy(n => n).ToArray();
            if (!handled.SequenceEqual(expected)) throw new InvalidOperationException("blocker handles events " + string.Join(",", handled));

            var enter = Need(AccessTools.Method(blockerType, "OnEnterUnfinishedState"));
            var exit = Need(AccessTools.Method(blockerType, "OnExitUnfinishedState"));
            harmony.Patch(enter, postfix: new HarmonyMethod(typeof(TerrainBlockers), nameof(TrackEnter)));
            harmony.Patch(exit, postfix: new HarmonyMethod(typeof(TerrainBlockers), nameof(TrackExit)));
            if (!Enabled) return;
            harmony.Patch(enter, transpiler: new HarmonyMethod(typeof(TerrainBlockers), nameof(RerouteRegister)));
            try { harmony.Patch(exit, transpiler: new HarmonyMethod(typeof(TerrainBlockers), nameof(RerouteUnregister))); }
            catch
            {
                // Register and Unregister must be rerouted together, or the index would keep blockers the bus dropped.
                harmony.Unpatch(enter, HarmonyPatchType.Transpiler, harmony.Id);
                Enabled = false;
                throw;
            }
        }

        private static T Need<T>(T member) where T : class => member ?? throw new MissingMemberException(typeof(T).Name);

        private static IEnumerable<CodeInstruction> RerouteRegister(IEnumerable<CodeInstruction> code) =>
            Reroute(code, busRegister, AccessTools.Method(typeof(TerrainBlockers), nameof(Register)));

        private static IEnumerable<CodeInstruction> RerouteUnregister(IEnumerable<CodeInstruction> code) =>
            Reroute(code, busUnregister, AccessTools.Method(typeof(TerrainBlockers), nameof(Unregister)));

        // Replaces exactly one EventBus call; (bus, subscriber) stays on the stack for the static replacement.
        private static IEnumerable<CodeInstruction> Reroute(IEnumerable<CodeInstruction> code, MethodInfo from, MethodInfo to)
        {
            var list = code.ToList();
            var hits = list.Where(i => i.Calls(from)).ToList();
            if (hits.Count != 1) throw new InvalidOperationException($"expected one call to {from.Name}, found {hits.Count}");
            hits[0].opcode = OpCodes.Call;
            hits[0].operand = to;
            return list;
        }

        public static void Register(EventBus eventBus, object blocker)
        {
            ++Registrations;
            Attach(eventBus);
            var below = ((BlockObject)blockObjectField.GetValue(blocker)).Coordinates.Below();
            invokeOrEnqueue(eventBus, () =>
            {
                if (Indexed.ContainsKey(blocker)) return; // stock Register of a subscriber already present is a no-op too
                var entry = new Entry { Blocker = blocker, Below = below, Seq = nextSeq++ };
                Indexed.Add(blocker, entry);
                if (!ByBelow.TryGetValue(below, out var list)) ByBelow[below] = list = new List<Entry>();
                list.Add(entry);
            });
        }

        public static void Unregister(EventBus eventBus, object blocker)
        {
            ++Unregistrations;
            invokeOrEnqueue(eventBus, () =>
            {
                if (!Indexed.TryGetValue(blocker, out var entry)) return;
                Indexed.Remove(blocker);
                var list = ByBelow[entry.Below];
                list.Remove(entry);
                if (list.Count == 0) ByBelow.Remove(entry.Below);
            });
        }

        // A new EventBus means a new game scene: drop the old scene's blockers and subscribe once to the new bus.
        private static void Attach(EventBus eventBus)
        {
            if (ReferenceEquals(eventBus, bus)) return;
            bus = eventBus;
            ByBelow.Clear();
            Indexed.Clear();
            Active.Clear();
            eventBus.Register(new Dispatcher());
        }

        public static void ClearScene()
        {
            bus = null;
            ByBelow.Clear();
            Indexed.Clear();
            Active.Clear();
            Hits.Clear();
            Seen.Clear();
        }

        public static void TrackEnter(object __instance) => Active.Add(__instance);
        public static void TrackExit(object __instance) => Active.Remove(__instance);

        private static readonly List<Entry> Hits = new List<Entry>();
        private static readonly HashSet<object> Seen = new HashSet<object>(ReferenceComparer.Instance);

        private static void Dispatch(BlockObject blockObject, object evt, MethodInfo handler, bool isClear)
        {
            ++Events;
            Hits.Clear();
            Seen.Clear();
            foreach (var block in blockObject.PositionedBlocks.GetAllBlocks())
                if (ByBelow.TryGetValue(block.Coordinates, out var list))
                    foreach (var e in list) if (Seen.Add(e.Blocker)) Hits.Add(e);
            if (Verify) Check(blockObject, isClear);
            if (Hits.Count == 0) return;
            var targets = Hits.OrderBy(e => e.Seq).Select(e => e.Blocker).ToArray(); // handlers may re-enter Dispatch
            var args = new[] { evt };
            foreach (var t in targets) { ++Calls; handler.Invoke(t, args); }
        }

        // Counts blockers the stock per-blocker delivery would have acted on but the lookup did not select.
        private static void Check(BlockObject blockObject, bool isClear)
        {
            foreach (var entry in Indexed.Values)
            {
                if (Seen.Contains(entry.Blocker)) continue;
                var acts = isClear
                    ? ReferenceEquals(stackableProp.GetValue(stackableDataField.GetValue(entry.Blocker)), blockObject)
                    : (bool)isValidBlocker.Invoke(entry.Blocker, new object[] { blockObject, entry.Below });
                if (acts) ++Mismatches;
            }
        }

        public static string Summary()
        {
            int stackable = 0, blocking = 0, blockedBy = 0;
            foreach (var blocker in Active)
            {
                if (stackableProp.GetValue(stackableDataField.GetValue(blocker)) != null) ++stackable;
                foreach (var data in ((System.Collections.IDictionary)perAxisField.GetValue(blocker)).Values)
                {
                    if (blockingProp.GetValue(data) != null) ++blocking;
                    if (blockedByProp.GetValue(data) != null) ++blockedBy;
                }
            }
            return $"terrainBlockers={Active.Count} stackable={stackable} blocking={blocking} blockedBy={blockedBy} "
                + $"rerouted={Enabled} registrations={Registrations} events={Events} calls={Calls} "
                + $"blockerMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";
        }

        public sealed class Dispatcher
        {
            [OnEvent]
            public void OnEnteredUnfinishedState(EnteredUnfinishedStateEvent e) => Dispatch(e.BlockObject, e, onEnteredUnfinished, false);

            [OnEvent]
            public void OnExitedUnfinishedState(ExitedUnfinishedStateEvent e) => Dispatch(e.BlockObject, e, onExitedUnfinished, true);

            [OnEvent]
            public void OnEnteredFinishedState(EnteredFinishedStateEvent e) => Dispatch(e.BlockObject, e, onEnteredFinished, true);
        }
    }
}
