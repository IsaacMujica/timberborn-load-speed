using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // A path tile makes 12 model holders (6 ground, 6 roof) and shows one; a tubeway makes its models the same way.
    // Stock fills every holder when the entity is made: each clone carries the parts of all of them. SlimVariants already
    // empties the cached template's holders and stashes their parts. This keeps the holders empty in the clones too: an
    // empty holder is filled from the stash (by SlimVariants) when the game is about to show it. Stock GetModelVariant
    // would fail on an empty holder (no renderer for the material), so its prefix does the same steps without that one,
    // and the material is set on the holder's first renderer before its parts are registered (BeforeParts).
    // A fill is not made while the entity's own Awake runs (EntityMaterials registers the parts it finds then); such a
    // holder is deferred and filled once the entity is awake, at the end of the load or on a later frame.
    internal static class LazyPathModels
    {
        internal static bool Enabled = true;
        internal static long PathHolders, FilledHolders, Failures, PathTemplates, TubeTemplates, DeferredCount, DeferredFilled, DeferredDropped;
        private static bool installed;
        private static int awakeDepth;
        private static PropertyInfo gameObjectProp, modelPrefixProp;
        private static FieldInfo tubeSpecField;
        // Holders that the game looked up or added while a template's first entity awakes, per entity.
        private static readonly Dictionary<GameObject, List<GameObject>> PathFound = new Dictionary<GameObject, List<GameObject>>(SlimVariants.ByReference.Instance);
        private static readonly Dictionary<GameObject, List<GameObject>> TubeFound = new Dictionary<GameObject, List<GameObject>>(SlimVariants.ByReference.Instance);
        // Path holders recorded above, for SlimVariants' signature check (their material is set by stock code).
        private static readonly HashSet<GameObject> PathHeld = new HashSet<GameObject>(SlimVariants.ByReference.Instance);
        // Empty path holders made by the prefix, and the material their first renderer gets before their parts are registered.
        private static readonly Dictionary<GameObject, Material> Materials = new Dictionary<GameObject, Material>(SlimVariants.ByReference.Instance);
        private static readonly HashSet<GameObject> Holders = new HashSet<GameObject>(SlimVariants.ByReference.Instance);
        // Fills asked for during an Awake: the entity and its holder, filled later. The entity itself is kept, not its component.
        private static readonly List<(GameObject Entity, GameObject Holder)> Deferred = new List<(GameObject Entity, GameObject Holder)>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every type and member is resolved before the first patch, so a changed game leaves both arms stock.
            var pathType = Need(Types.ByName("Timberborn.PathSystem.DynamicPathModel"), "DynamicPathModel");
            var tubeType = Need(Types.ByName("Timberborn.TubeSystem.TubeModel"), "TubeModel");
            var tubeSpec = Need(Types.ByName("Timberborn.TubeSystem.TubeModelSpec"), "TubeModelSpec");
            var baseType = Need(Types.ByName("Timberborn.BaseComponentSystem.BaseComponent"), "BaseComponent");
            var lifecycle = Need(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "SingletonLifecycleService");
            gameObjectProp = Need(AccessTools.Property(baseType, "GameObject"), "BaseComponent.GameObject");
            var getVariant = Need(AccessTools.Method(pathType, "GetModelVariant", new[] { typeof(string), typeof(string), typeof(Material) }), "DynamicPathModel.GetModelVariant");
            var pathShown = Need(AccessTools.Method(pathType, "SetCurrentModel"), "DynamicPathModel.SetCurrentModel");
            var pathAwake = Need(AccessTools.Method(pathType, "Awake", Type.EmptyTypes), "DynamicPathModel.Awake");
            var tubeAdded = Need(AccessTools.Method(tubeType, "AddModelIfValid"), "TubeModel.AddModelIfValid");
            var tubeShown = Need(AccessTools.Method(tubeType, "SetCurrentModel"), "TubeModel.SetCurrentModel");
            var tubeAwake = Need(AccessTools.Method(tubeType, "Awake", Type.EmptyTypes), "TubeModel.Awake");
            var loadAll = Need(AccessTools.Method(lifecycle, "LoadAll"), "SingletonLifecycleService.LoadAll");
            tubeSpecField = Need(AccessTools.Field(tubeType, "_tubeModelSpec"), "TubeModel._tubeModelSpec");
            modelPrefixProp = Need(AccessTools.Property(tubeSpec, "ModelPrefix"), "TubeModelSpec.ModelPrefix");
            if (modelPrefixProp.PropertyType != typeof(string)) throw new MissingMemberException("TubeModelSpec.ModelPrefix is not a string");
            harmony.Patch(getVariant, prefix: new HarmonyMethod(typeof(LazyPathModels), nameof(GetVariantFirst)), postfix: new HarmonyMethod(typeof(LazyPathModels), nameof(PathRecorded)));
            harmony.Patch(pathShown, prefix: new HarmonyMethod(typeof(LazyPathModels), nameof(PathShown)));
            harmony.Patch(pathAwake, prefix: new HarmonyMethod(typeof(LazyPathModels), nameof(BeginAwake)), finalizer: new HarmonyMethod(typeof(LazyPathModels), nameof(EndAwake)));
            harmony.Patch(tubeAdded, postfix: new HarmonyMethod(typeof(LazyPathModels), nameof(TubeRecorded)));
            harmony.Patch(tubeShown, prefix: new HarmonyMethod(typeof(LazyPathModels), nameof(TubeShown)));
            harmony.Patch(tubeAwake, prefix: new HarmonyMethod(typeof(LazyPathModels), nameof(BeginAwake)), finalizer: new HarmonyMethod(typeof(LazyPathModels), nameof(EndAwake)));
            // Last, like ViewFill: the deferred holders are filled after the load's own finalizers.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(LazyPathModels), nameof(EndLoad)) { priority = Priority.Last });
            installed = true;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        private static GameObject EntityOf(object component) => (GameObject)gameObjectProp.GetValue(component);

        private static void BeginAwake() => ++awakeDepth;

        private static Exception EndAwake(Exception __exception)
        {
            --awakeDepth;
            return __exception;
        }

        // Stock GetModelVariant, except that an empty planned holder is not given a material and renderer lookup.
        private static bool GetVariantFirst(object __instance, string __0, string __1, Material __2, ref GameObject __result)
        {
            var entity = EntityOf(__instance);
            var child = Timberborn.Common.GameObjectExtensions.FindChild(entity, __0 + __1); // the stock lookup
            if (child == null || child.GetComponentInChildren<Renderer>(true) != null || !SlimVariants.PlannedVariant(entity, child)) return true;
            child.SetActive(false);
            Materials[child] = __2;
            Holders.Add(child);
            __result = child;
            return false;
        }

        // While a template's first entity awakes, the holders the game uses are recorded for the template.
        private static void PathRecorded(object __instance, GameObject __result)
        {
            if (!SlimVariants.Learning || __result == null) return;
            Record(PathFound, EntityOf(__instance), __result);
            PathHeld.Add(__result);
        }

        private static void TubeRecorded(object __instance, GameObject __0)
        {
            if (!SlimVariants.Learning || __0 == null) return;
            var prefix = (string)modelPrefixProp.GetValue(tubeSpecField.GetValue(__instance));
            if (prefix != null && __0.name.StartsWith(prefix)) Record(TubeFound, EntityOf(__instance), __0);
        }

        private static void Record(Dictionary<GameObject, List<GameObject>> found, GameObject entity, GameObject holder)
        {
            if (!found.TryGetValue(entity, out var list)) found[entity] = list = new List<GameObject>();
            list.Add(holder);
        }

        private static void PathShown(object __instance, GameObject __0) => FillShown(__instance, __0);

        private static void TubeShown(object __instance, GameObject __0) => FillShown(__instance, __0);

        // The holder the game is about to show: an empty planned holder is filled first, so the game's own code finds its parts.
        // During an Awake the fill waits in Deferred.
        private static void FillShown(object component, GameObject holder)
        {
            if (holder == null || holder.transform.childCount > 0) return;
            var entity = EntityOf(component);
            if (!SlimVariants.PlannedVariant(entity, holder)) return;
            if (awakeDepth > 0) { Deferred.Add((entity, holder)); ++DeferredCount; return; }
            if (!SlimVariants.FillVariant(entity, holder)) ++Failures;
        }

        // Fills the deferred holders whose entity is awake and whose holder is still empty and shown; the rest are dropped,
        // except entities that are not awake yet, which stay for a later call.
        internal static void Tick()
        {
            if (Deferred.Count > 0) Drain();
            if (checkAt == 0f || Time.realtimeSinceStartup < checkAt) return;
            checkAt = 0f;
            // Once per load: a path holder that is shown but has no parts would be an invisible path.
            ShownEmpty = 0;
            foreach (var holder in Holders) if (holder != null && holder.activeSelf && holder.transform.childCount == 0) ++ShownEmpty;
            if (ShownEmpty > 0) Debug.LogError("[LoadSpeed] path models: " + ShownEmpty + " shown path(s) have no model");
            Debug.Log("[LoadSpeed] saved: " + Summary());
        }

        private static float checkAt;
        internal static int ShownEmpty;

        private static void EndLoad(Exception __exception)
        {
            if (__exception == null) { Drain(); checkAt = Time.realtimeSinceStartup + 10f; }
        }

        private static void Drain()
        {
            if (awakeDepth > 0) return;
            var kept = new List<(GameObject Entity, GameObject Holder)>();
            foreach (var (entity, holder) in Deferred)
            {
                // A destroyed holder is gone with its entity; nothing else is read from a destroyed entity.
                if (holder == null || entity == null) continue;
                if (!entity.activeInHierarchy) { kept.Add((entity, holder)); continue; }
                if (holder.transform.childCount > 0 || !holder.activeSelf) continue;
                if (!SlimVariants.PlannedVariant(entity, holder)) { ++DeferredDropped; continue; }
                if (SlimVariants.FillVariant(entity, holder)) ++DeferredFilled;
                else ++Failures;
            }
            Deferred.Clear();
            Deferred.AddRange(kept);
        }

        // SlimVariants' signature check leaves out the material of a path holder's first renderer (stock code sets it in Awake).
        internal static bool IsPathHolder(GameObject holder) => PathHeld.Contains(holder);

        // Before the parts of a holder are registered (EntityMaterials reads them): its first renderer gets the material stock would give it.
        internal static void BeforeParts(GameObject root)
        {
            if (!Materials.TryGetValue(root, out var material)) return;
            Materials.Remove(root);
            var drawn = root.GetComponentInChildren<Renderer>(true);
            if (drawn != null) drawn.sharedMaterial = material;
        }

        // SlimVariants calls this at the end of every fill.
        internal static void OnFill(GameObject root)
        {
            if (Holders.Remove(root)) ++FilledHolders;
        }

        // The holders recorded for an entity, for SlimVariants.Learn.
        internal static GameObject[] HoldersOf(GameObject entity)
        {
            var all = new List<GameObject>();
            if (PathFound.TryGetValue(entity, out var paths)) all.AddRange(paths);
            if (TubeFound.TryGetValue(entity, out var tubes)) all.AddRange(tubes);
            return all.ToArray();
        }

        // SlimVariants.Learn accepted the template of this entity: its holders are counted and the records are dropped.
        internal static void Accepted(GameObject entity)
        {
            if (PathFound.TryGetValue(entity, out var paths)) { PathHolders += paths.Count; ++PathTemplates; PathFound.Remove(entity); }
            if (TubeFound.TryGetValue(entity, out var tubes)) { ++TubeTemplates; TubeFound.Remove(entity); }
        }

        internal static void ClearScene()
        {
            PathFound.Clear();
            TubeFound.Clear();
            PathHeld.Clear();
            Materials.Clear();
            Holders.Clear();
            Deferred.Clear();
            PathHolders = FilledHolders = Failures = PathTemplates = TubeTemplates = DeferredCount = DeferredFilled = DeferredDropped = ShownEmpty = 0;
            checkAt = 0f;
        }

        internal static string Summary() => installed
            ? $"pathModels=lazy pathHolders={PathHolders} pathFilled={FilledHolders} pathFailures={Failures} pathTemplates={PathTemplates} tubeTemplates={TubeTemplates} deferred={DeferredCount} deferredFilled={DeferredFilled} deferredDropped={DeferredDropped} shownEmpty={ShownEmpty}"
            : "pathModels=stock";
    }
}
