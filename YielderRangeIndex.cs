using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Timberborn.EntitySystem;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Every finished farm, gatherer and scavenger (InRangeYielders) is registered on the EventBus and
    // hears about every object created: ~71 buildings x 82,000 objects at load on a very large test save. Each call asks the
    // building's retriever for a yielder (a GetComponent) and tests it against the building's range.
    // Here the buildings are kept behind one listener. Their ranges (BuildingTerrainRange._range, copied each time the
    // game recomputes it in UpdateRange) are filed by cell. For each new object, each known retriever type is asked once;
    // only the buildings whose range holds the yielder's cell get the game's own OnEntityInitialized call, in registration
    // order. A building whose range is waiting to be recomputed, or whose retriever type is not one of the game's three
    // stateless ones, gets the call every time, as before. Deletions go to every building, as before.
    // With -loadSpeedVerify each skipped building is checked against its live range and counted if it should have matched.
    internal static class YielderRangeIndex
    {
        internal static bool Enabled = true, Verify;
        internal static long Events, Calls, Skipped, Mismatches;
        private static Type yieldersType, rangeType;
        private static AccessTools.FieldRef<object, object> retrieverField, rangeField;
        private static AccessTools.FieldRef<object, bool> dirtyField;
        private static FieldInfo cellsField;
        private static MethodInfo onInitialized, onDeleted, tryGetYielder, yielderCoordinates, getRange;
        private static readonly HashSet<string> Stateless = new HashSet<string>
        {
            "Timberborn.Fields.FarmHouseYielderRetriever", "Timberborn.Gathering.GathererFlagYielderRetriever", "Timberborn.Ruins.ScavengerYielderRetriever",
        };

        private sealed class Entry
        {
            internal object Yielders, Range, Retriever;
            internal int Seq;
            internal bool Known;
            internal readonly List<Vector3Int> Cells = new List<Vector3Int>();
        }

        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly Dictionary<object, Entry> ByYielders = new Dictionary<object, Entry>();
        private static readonly Dictionary<object, Entry> ByRange = new Dictionary<object, Entry>();
        private static readonly Dictionary<Vector3Int, List<Entry>> ByCell = new Dictionary<Vector3Int, List<Entry>>();
        private static readonly Dictionary<Type, Entry> FirstOfType = new Dictionary<Type, Entry>();
        private static EventBus registeredOn;
        private static int nextSeq;
        private static readonly Listener Instance = new Listener();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            yieldersType = Types.ByName("Timberborn.Yielding.InRangeYielders") ?? throw new MissingMemberException("InRangeYielders");
            rangeType = Types.ByName("Timberborn.BuildingsNavigation.BuildingTerrainRange") ?? throw new MissingMemberException("BuildingTerrainRange");
            retrieverField = AccessTools.FieldRefAccess<object, object>(AccessTools.Field(yieldersType, "_yielderRetriever"));
            rangeField = AccessTools.FieldRefAccess<object, object>(AccessTools.Field(yieldersType, "_buildingTerrainRange"));
            dirtyField = AccessTools.FieldRefAccess<object, bool>(AccessTools.Field(rangeType, "_dirty"));
            cellsField = AccessTools.Field(rangeType, "_range") ?? throw new MissingFieldException("_range");
            onInitialized = AccessTools.Method(yieldersType, "OnEntityInitialized") ?? throw new MissingMethodException("OnEntityInitialized");
            onDeleted = AccessTools.Method(yieldersType, "OnEntityDeleted") ?? throw new MissingMethodException("OnEntityDeleted");
            var retrieverInterface = Types.ByName("Timberborn.Yielding.IYielderRetriever");
            tryGetYielder = AccessTools.Method(retrieverInterface, "TryGetYielder") ?? throw new MissingMethodException("TryGetYielder");
            yielderCoordinates = AccessTools.PropertyGetter(Types.ByName("Timberborn.Yielding.Yielder"), "Coordinates") ?? throw new MissingMethodException("Yielder.Coordinates");
            getRange = AccessTools.Method(rangeType, "GetRange");
            var register = AccessTools.Method(typeof(EventBus), nameof(EventBus.Register), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Register(object)");
            var unregister = AccessTools.Method(typeof(EventBus), nameof(EventBus.Unregister), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Unregister(object)");
            var updateRange = AccessTools.Method(rangeType, "UpdateRange") ?? throw new MissingMethodException("UpdateRange");
            harmony.Patch(updateRange, postfix: new HarmonyMethod(typeof(YielderRangeIndex), nameof(RangeUpdated)));
            harmony.Patch(unregister, prefix: new HarmonyMethod(typeof(YielderRangeIndex), nameof(UnregisterPrefix)));
            harmony.Patch(register, prefix: new HarmonyMethod(typeof(YielderRangeIndex), nameof(RegisterPrefix)));
        }

        internal static void ClearScene()
        {
            Yielding.Clear();
            Candidates.Clear(); Chosen.Clear(); // per-use temporaries
            Entries.Clear(); ByYielders.Clear(); ByRange.Clear(); ByCell.Clear(); FirstOfType.Clear();
            registeredOn = null; nextSeq = 0; Events = Calls = Skipped = Mismatches = 0;
        }

        internal static string Summary() => $"yielderBuildings={Entries.Count} yielderEvents={Events} yielderCalls={Calls} yielderSkipped={Skipped} yielderMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";

        private static bool RegisterPrefix(EventBus __instance, object __0)
        {
            if (__0 == null || __0.GetType() != yieldersType) return true;
            if (!ReferenceEquals(registeredOn, __instance)) { registeredOn = __instance; __instance.Register(Instance); }
            if (ByYielders.ContainsKey(__0)) return false;
            var retriever = retrieverField(__0);
            var entry = new Entry { Yielders = __0, Range = rangeField(__0), Retriever = retriever, Seq = nextSeq++, Known = retriever != null && Stateless.Contains(retriever.GetType().FullName) };
            Entries.Add(entry);
            ByYielders[__0] = entry;
            if (entry.Range != null) { ByRange[entry.Range] = entry; Refile(entry); }
            if (entry.Known && !FirstOfType.ContainsKey(retriever.GetType())) FirstOfType[retriever.GetType()] = entry;
            return false;
        }

        private static bool UnregisterPrefix(object __0)
        {
            if (__0 == null || __0.GetType() != yieldersType || !ByYielders.TryGetValue(__0, out var entry)) return true;
            Unfile(entry);
            Entries.Remove(entry);
            ByYielders.Remove(__0);
            if (entry.Range != null) ByRange.Remove(entry.Range);
            var type = entry.Retriever?.GetType();
            if (type != null && FirstOfType.TryGetValue(type, out var first) && ReferenceEquals(first, entry))
            {
                FirstOfType.Remove(type);
                var next = Entries.FirstOrDefault(e => e.Known && e.Retriever.GetType() == type);
                if (next != null) FirstOfType[type] = next;
            }
            return false;
        }

        private static void RangeUpdated(object __instance)
        {
            if (ByRange.TryGetValue(__instance, out var entry)) Refile(entry);
        }

        private static void Unfile(Entry entry)
        {
            foreach (var cell in entry.Cells)
                if (ByCell.TryGetValue(cell, out var list)) { list.Remove(entry); if (list.Count == 0) ByCell.Remove(cell); }
            entry.Cells.Clear();
        }

        private static void Refile(Entry entry)
        {
            Unfile(entry);
            if (!(cellsField.GetValue(entry.Range) is HashSet<Vector3Int> cells)) return;
            foreach (var cell in cells)
            {
                entry.Cells.Add(cell);
                if (!ByCell.TryGetValue(cell, out var list)) ByCell[cell] = list = new List<Entry>();
                list.Add(entry);
            }
        }

        private static bool Dirty(Entry e) => e.Range == null || dirtyField(e.Range);

        private static readonly List<Entry> Candidates = new List<Entry>();
        private static readonly HashSet<Entry> Chosen = new HashSet<Entry>();

        private static readonly HashSet<Type> Yielding = new HashSet<Type>();

        // The game's OnEntityInitialized returns at once when its retriever finds no yielder (it does not even read the range),
        // so a known-type building is skipped whenever its type finds none, dirty range or not.
        private static void Initialized(EntityInitializedEvent e)
        {
            ++Events;
            Candidates.Clear();
            Chosen.Clear();
            Yielding.Clear();
            var args = new object[] { e.Entity, null };
            foreach (var kv in FirstOfType)
            {
                args[1] = null;
                if (!(bool)tryGetYielder.Invoke(kv.Value.Retriever, args) || args[1] == null) continue;
                Yielding.Add(kv.Key);
                var cell = (Vector3Int)yielderCoordinates.Invoke(args[1], null);
                if (!ByCell.TryGetValue(cell, out var list)) continue;
                foreach (var entry in list)
                    if (entry.Retriever.GetType() == kv.Key && Chosen.Add(entry)) Candidates.Add(entry);
            }
            foreach (var entry in Entries)
                if ((!entry.Known || (Dirty(entry) && Yielding.Contains(entry.Retriever.GetType()))) && Chosen.Add(entry)) Candidates.Add(entry);
            Candidates.Sort((a, b) => a.Seq.CompareTo(b.Seq));
            var call = new object[] { e };
            foreach (var entry in Candidates.ToArray()) { onInitialized.Invoke(entry.Yielders, call); ++Calls; }
            Skipped += Entries.Count - Candidates.Count;
            if (Verify) Check(e);
        }

        private static void Check(EntityInitializedEvent e)
        {
            var args = new object[] { e.Entity, null };
            foreach (var entry in Entries)
            {
                if (Chosen.Contains(entry) || entry.Retriever == null) continue;
                args[1] = null;
                if (!(bool)tryGetYielder.Invoke(entry.Retriever, args) || args[1] == null) continue;
                var cell = (Vector3Int)yielderCoordinates.Invoke(args[1], null);
                if (getRange.Invoke(entry.Range, null) is IEnumerable<Vector3Int> live && live.Contains(cell)) ++Mismatches;
            }
        }

        public sealed class Listener
        {
            [OnEvent] public void OnEntityInitialized(EntityInitializedEvent e) => Initialized(e);

            [OnEvent]
            public void OnEntityDeleted(EntityDeletedEvent e)
            {
                var call = new object[] { e };
                foreach (var entry in Entries.ToArray()) onDeleted.Invoke(entry.Yielders, call);
            }
        }
    }
}
