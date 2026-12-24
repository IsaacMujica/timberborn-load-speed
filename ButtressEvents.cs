using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Timberborn.BlockSystem;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Japanese Buttress (Titan.JapaneseButtress) registers every ButtressCovers on the EventBus for block set,
    // unset, finished and unfinished events, so each of the ~75,000 blocks placed during a load is announced to every
    // buttress, and each one computes two wall cells to learn the block is not next to it (9-10 s on a very large test save).
    // ButtressCovers.Changed(other, ignore) only acts when the other block's wall cell is within one cell of its own on
    // every axis. Here the buttresses sit in an index by their own wall cell (fixed once placed: they register in
    // PostInitializeEntity), one listener computes the event block's wall cell once, and calls the mod's own Changed
    // on the buttresses in the 27 cells around it, with the same arguments its handlers pass. A buttress that is not
    // placed yet when it registers keeps the stock registration.
    internal static class ButtressEvents
    {
        internal static bool Enabled = true;
        internal static long Events, Calls;
        private static Type coversType;
        private static AccessTools.FieldRef<object, BlockObject> block;
        private static Func<BlockObject, Vector3Int> wallCell;
        private static Action<object, BlockObject, BlockObject> changed;
        private static readonly Dictionary<Vector3Int, List<object>> ByCell = new Dictionary<Vector3Int, List<object>>();
        private static readonly Dictionary<object, Vector3Int> Cells = new Dictionary<object, Vector3Int>();
        private static EventBus registeredOn;
        private static readonly Listener Instance = new Listener();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            coversType = Types.ByName("Titan.JapaneseButtress.ButtressCovers");
            if (coversType == null) { Debug.Log("[LoadSpeed] Japanese Buttress not installed; its events stay stock"); return; }
            block = AccessTools.FieldRefAccess<object, BlockObject>(AccessTools.Field(coversType, "_block"));
            wallCell = AccessTools.MethodDelegate<Func<BlockObject, Vector3Int>>(AccessTools.Method(coversType, "WallCell"));
            var changedMethod = AccessTools.Method(coversType, "Changed");
            changed = (covers, other, ignore) => changedMethod.Invoke(covers, new object[] { other, ignore });
            // Both methods are found before either is patched: 0.11.0 patched Register and then failed on the
            // overloaded Unregister, leaving the pair half installed.
            var register = AccessTools.Method(typeof(EventBus), nameof(EventBus.Register), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Register(object)");
            var unregister = AccessTools.Method(typeof(EventBus), nameof(EventBus.Unregister), new[] { typeof(object) }) ?? throw new MissingMethodException("EventBus.Unregister(object)");
            harmony.Patch(unregister, prefix: new HarmonyMethod(typeof(ButtressEvents), nameof(UnregisterPrefix)));
            harmony.Patch(register, prefix: new HarmonyMethod(typeof(ButtressEvents), nameof(RegisterPrefix)));
        }

        internal static void ClearScene() { ByCell.Clear(); Cells.Clear(); registeredOn = null; Events = 0; Calls = 0; }

        internal static string Summary() => $"buttresses={Cells.Count} buttressEvents={Events} buttressCalls={Calls}";

        private static bool RegisterPrefix(EventBus __instance, object __0)
        {
            if (__0 == null || __0.GetType() != coversType) return true;
            var own = block(__0);
            if (own == null || !own.Positioned) return true;
            if (!ReferenceEquals(registeredOn, __instance)) { registeredOn = __instance; __instance.Register(Instance); }
            if (Cells.ContainsKey(__0)) return false;
            var cell = wallCell(own);
            Cells[__0] = cell;
            if (!ByCell.TryGetValue(cell, out var list)) ByCell[cell] = list = new List<object>();
            list.Add(__0);
            return false;
        }

        private static bool UnregisterPrefix(object __0)
        {
            if (__0 == null || __0.GetType() != coversType || !Cells.TryGetValue(__0, out var cell)) return true;
            Cells.Remove(__0);
            if (ByCell.TryGetValue(cell, out var list)) { list.Remove(__0); if (list.Count == 0) ByCell.Remove(cell); }
            return false;
        }

        private static void Dispatch(BlockObject other, BlockObject ignore)
        {
            ++Events;
            if (other == null || Cells.Count == 0) return;
            var center = wallCell(other);
            for (var dx = -1; dx <= 1; ++dx)
            for (var dy = -1; dy <= 1; ++dy)
            for (var dz = -1; dz <= 1; ++dz)
                if (ByCell.TryGetValue(center + new Vector3Int(dx, dy, dz), out var list))
                    foreach (var covers in list.ToArray()) { changed(covers, other, ignore); ++Calls; }
        }

        public sealed class Listener
        {
            [OnEvent] public void OnSet(BlockObjectSetEvent e) => Dispatch(e.BlockObject, null);
            [OnEvent] public void OnUnset(BlockObjectUnsetEvent e) => Dispatch(e.BlockObject, e.BlockObject);
            [OnEvent] public void OnFinished(EnteredFinishedStateEvent e) => Dispatch(e.BlockObject, null);
            [OnEvent] public void OnUnfinished(ExitedFinishedStateEvent e) => Dispatch(e.BlockObject, e.BlockObject);
        }
    }
}
