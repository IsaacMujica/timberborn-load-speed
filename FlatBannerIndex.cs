using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Timberborn.BaseComponentSystem;
using Timberborn.BlockSystem;
using Timberborn.Common;
using Timberborn.EntitySystem;
using UnityEngine;

namespace LoadSpeed
{
    // The Flat Banner mod (Calloatti.FlatBanner) checks each banner by walking its whole EntityRegistry: the
    // validator's IsValid (twice) and the BlockObject postfix's HasConflictingTwin (once). Loading a 74,800-entity save
    // validates every banner that way: 30 s of 318 s. This class leaves the mod's own checks alone. During
    // EntitiesLoader.BatchLoad (all coordinates already loaded, nothing moves) the prefixes point the registry field
    // the mod reads at a small registry that holds only the entities at the banner's cell (and the cell below, for the
    // validator), taken from a cell index of the full registry. The index is rebuilt whenever the registry's count
    // changes (an invalid object deleted mid-batch). The finalizers put the full registry back and empty the small one.
    // With Verify on, the original method also runs on the full registry in the first load and disagreements are counted. Outside
    // BatchLoad, and when Flat Banner is not installed, nothing changes.
    internal static class FlatBannerIndex
    {
        internal static bool Enabled = true, Verify;
        internal static int Fast, Verified, Mismatches;
        private static bool active, checking;
        private static object indexedRegistry;
        private static int indexedCount = -1;
        private static readonly Dictionary<Vector3Int, List<EntityComponent>> Index = new Dictionary<Vector3Int, List<EntityComponent>>();
        private static readonly EntityRegistry Small = new EntityRegistry();
        private static AccessTools.FieldRef<EntityRegistry, List<EntityComponent>> entityList;

        private static Func<BaseComponent, object> getBanner;
        private static FieldInfo registryField, anchorField;
        private static MethodInfo validatorIsValid, twinHasConflicting;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var validator = Types.ByName("Calloatti.FlatBanner.FlatBannerValidator");
            if (validator == null) { Debug.Log("[LoadSpeed] Flat Banner not installed; its cell index stays off"); return; }
            var banner = Types.ByName("Calloatti.FlatBanner.FlatBanner");
            var anchor = Types.ByName("Calloatti.FlatBanner.FlatBannerSideAnchor");
            var twinPatch = validator.Assembly.GetType("Calloatti.FlatBanner.FlatBannerSideAttachPatch+BlockObjectIsValidPatch", true);
            getBanner = (Func<BaseComponent, object>)Delegate.CreateDelegate(typeof(Func<BaseComponent, object>),
                AccessTools.Method(typeof(BaseComponent), nameof(BaseComponent.GetComponent)).MakeGenericMethod(banner));
            registryField = AccessTools.Field(validator, "_entityRegistry");
            anchorField = AccessTools.Field(anchor, "_entityRegistry");
            var entitiesField = AccessTools.Field(typeof(EntityRegistry), "_entitiesInInstantiationOrder")
                ?? throw new MissingFieldException(nameof(EntityRegistry), "_entitiesInInstantiationOrder");
            entityList = AccessTools.FieldRefAccess<EntityRegistry, List<EntityComponent>>(entitiesField);
            validatorIsValid = AccessTools.Method(validator, "IsValid");
            twinHasConflicting = AccessTools.Method(twinPatch, "HasConflictingTwin");
            var batchLoad = AccessTools.Method(Types.ByName("Timberborn.WorldPersistence.EntitiesLoader"), "BatchLoad");
            harmony.Patch(batchLoad, prefix: new HarmonyMethod(typeof(FlatBannerIndex), nameof(Begin)), finalizer: new HarmonyMethod(typeof(FlatBannerIndex), nameof(End)));
            harmony.Patch(validatorIsValid,
                prefix: new HarmonyMethod(typeof(FlatBannerIndex), nameof(ValidatorPrefix)) { priority = Priority.Last },
                finalizer: new HarmonyMethod(typeof(FlatBannerIndex), nameof(ValidatorFinalizer)) { priority = Priority.First });
            harmony.Patch(twinHasConflicting,
                prefix: new HarmonyMethod(typeof(FlatBannerIndex), nameof(TwinPrefix)) { priority = Priority.Last },
                finalizer: new HarmonyMethod(typeof(FlatBannerIndex), nameof(TwinFinalizer)) { priority = Priority.First });
        }

        private static void Begin() { active = true; indexedRegistry = null; indexedCount = -1; }

        private static Exception End(Exception __exception) { active = false; if (Verified > 0) Verify = false; Index.Clear(); indexedRegistry = null; return __exception; }

        internal static void ClearScene() { active = false; Index.Clear(); indexedRegistry = null; Fast = 0; Verified = 0; Mismatches = 0; }

        internal static string Summary() => $"flatBannerFast={Fast} flatBannerMismatches={(Verified > 0 ? Mismatches + " of " + Verified : "unchecked")}";

        private static void Rebuild(EntityRegistry registry)
        {
            var entities = registry.Entities;
            Index.Clear();
            for (var i = 0; i < entities.Count; i++)
            {
                var entity = entities[i];
                var blockObject = entity.GetComponent<BlockObject>();
                if (blockObject == null) continue;
                if (!Index.TryGetValue(blockObject.Coordinates, out var list)) Index[blockObject.Coordinates] = list = new List<EntityComponent>(2);
                list.Add(entity);
            }
            indexedRegistry = registry;
            indexedCount = entities.Count;
        }

        // Fills Small with the entities at the cell (and the cell below first when below is true), in registry order.
        private static EntityRegistry Near(EntityRegistry full, Vector3Int cell, bool below)
        {
            if (!ReferenceEquals(full, indexedRegistry) || full.Entities.Count != indexedCount) Rebuild(full);
            var list = entityList(Small);
            list.Clear();
            if (below && Index.TryGetValue(cell.Below(), out var under)) list.AddRange(under);
            if (Index.TryGetValue(cell, out var here)) list.AddRange(here);
            return Small;
        }

        private static void ValidatorPrefix(object __instance, BlockObject __0, out EntityRegistry __state)
        {
            __state = null;
            if (!active || checking || getBanner(__0) == null) return;
            var full = registryField.GetValue(__instance) as EntityRegistry;
            if (full == null) return;
            registryField.SetValue(__instance, Near(full, __0.Coordinates, true));
            __state = full;
            ++Fast;
        }

        private static Exception ValidatorFinalizer(object __instance, BlockObject __0, bool __result, EntityRegistry __state, Exception __exception)
        {
            if (__state != null)
            {
                registryField.SetValue(__instance, __state);
                entityList(Small).Clear();
                if (Verify && __exception == null)
                {
                    checking = true;
                    ++Verified;
                    try
                    {
                        if ((bool)validatorIsValid.Invoke(__instance, new object[] { __0, null }) != __result) ++Mismatches;
                    }
                    finally { checking = false; }
                }
            }
            return __exception;
        }

        private static void TwinPrefix(BlockObject __0, out EntityRegistry __state)
        {
            __state = null;
            if (!active || checking) return;
            var full = anchorField.GetValue(null) as EntityRegistry;
            if (full == null) return;
            anchorField.SetValue(null, Near(full, __0.Coordinates, false));
            __state = full;
            ++Fast;
        }

        private static Exception TwinFinalizer(BlockObject __0, bool __result, EntityRegistry __state, Exception __exception)
        {
            if (__state != null)
            {
                anchorField.SetValue(null, __state);
                entityList(Small).Clear();
                if (Verify && __exception == null)
                {
                    checking = true;
                    ++Verified;
                    try
                    {
                        if ((bool)twinHasConflicting.Invoke(null, new object[] { __0 }) != __result) ++Mismatches;
                    }
                    finally { checking = false; }
                }
            }
            return __exception;
        }
    }
}
