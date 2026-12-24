using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Every BuildingDecal component subscribes to BuildingDecalProvider.OnDecalsReloaded in Awake. A field-like
    // event re-copies the whole invocation list on each += (Delegate.Combine), so n decals cost O(n^2): 7 s of the
    // large test save load. These prefixes keep the handlers in a List instead and leave one dispatcher in the event field,
    // which calls them in subscription order and stops at the first exception, as the multicast delegate does.
    // -= removes the last equal handler, as Delegate.Remove does. The only raise site reads the field and invokes it.
    internal static class DecalEventList
    {
        internal static bool Enabled = true;
        private static AccessTools.FieldRef<object, Action> field;
        private static readonly ConditionalWeakTable<object, List<Action>> Lists = new ConditionalWeakTable<object, List<Action>>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var provider = Types.ByName("BuildingDecal.Services.BuildingDecalProvider");
            if (provider == null) { Debug.Log("[LoadSpeed] Building Decal not installed; its event stays stock"); return; }
            field = AccessTools.FieldRefAccess<object, Action>(AccessTools.Field(provider, "OnDecalsReloaded"));
            harmony.Patch(AccessTools.Method(provider, "add_OnDecalsReloaded"), prefix: new HarmonyMethod(typeof(DecalEventList), nameof(Add)));
            harmony.Patch(AccessTools.Method(provider, "remove_OnDecalsReloaded"), prefix: new HarmonyMethod(typeof(DecalEventList), nameof(Remove)));
        }

        private static List<Action> ListOf(object provider)
        {
            if (Lists.TryGetValue(provider, out var list)) return list;
            list = new List<Action>();
            var existing = field(provider); // handlers added before the patch, if any, keep their place
            if (existing != null) foreach (var d in existing.GetInvocationList()) list.Add((Action)d);
            Lists.Add(provider, list);
            field(provider) = () => { foreach (var handler in list.ToArray()) handler(); };
            return list;
        }

        private static bool Add(object __instance, Action __0)
        {
            if (__0 == null) return false;
            lock (Lists) ListOf(__instance).Add(__0);
            return false;
        }

        private static bool Remove(object __instance, Action __0)
        {
            if (__0 == null) return false;
            lock (Lists)
            {
                var list = ListOf(__instance);
                var at = list.LastIndexOf(__0);
                if (at >= 0) list.RemoveAt(at);
            }
            return false;
        }
    }
}
