using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Every building runs BlockObjectModelController.PostInitializeEntity -> UpdateAll ->
    // BuildingModel.UpdateModelVisibility -> ToggleModelVisibility, which sets Collider.enabled on every collider
    // under its finished, finished-uncovered, unfinished and underground models (GetComponentsInChildren(true)),
    // true for the model shown and false for the others. ToggleColliders is the only writer of Collider.enabled in
    // the game, so the end state does not depend on the template. Clones start with all those colliders enabled
    // and active, so physics adds and at once removes the colliders of every hidden model (19.1 s of
    // Collider.set_enabled in the 0.4.0 profile). This disables them once in the cached template; the stock call
    // then enables only the colliders of the shown model. T3MP's own patch on ToggleModelVisibility is untouched.
    // Previews (PreviewFactory.Create) never run UpdateModelVisibility until shown, so they keep the template's
    // collider state; the colliders disabled here are switched back on in every new preview to match stock.
    internal static class ColliderTemplates
    {
        public static bool Enabled = true;
        public static long TemplatesChanged, CollidersDisabled, PreviewsRestored;
        // Per blueprint: model name, path below the model and index among that object's colliders, for each collider disabled.
        private static readonly Dictionary<object, List<(string model, string path, int index)>> Disabled = new Dictionary<object, List<(string, string, int)>>();
        private static PropertyInfo specBlueprintProp, previewGameObjectProp;
        private static bool tracking = true; // only until the after-load summary, so gameplay adds nothing
        private static readonly HashSet<GameObject> Seen = new HashSet<GameObject>();
        private static readonly List<object> Models = new List<object>(); // both arms, for the summary
        private static PropertyInfo prefabProp, specsProp;
        private static PropertyInfo[] nameProps;
        private static PropertyInfo finishedProp, uncoveredProp, unfinishedProp;
        private static FieldInfo undergroundField;
        private static Type modelSpec;
        private static MethodInfo findChildIfNameNotEmpty;

        public static void Install(Harmony harmony)
        {
            var model = Types.ByName("Timberborn.Buildings.BuildingModel") ?? throw new TypeLoadException("BuildingModel");
            var awake = AccessTools.Method(model, "Awake") ?? throw new MissingMethodException("BuildingModel.Awake");
            finishedProp = AccessTools.Property(model, "FinishedModel") ?? throw new MissingMemberException("FinishedModel");
            uncoveredProp = AccessTools.Property(model, "FinishedUncoveredModel") ?? throw new MissingMemberException("FinishedUncoveredModel");
            unfinishedProp = AccessTools.Property(model, "UnfinishedModel") ?? throw new MissingMemberException("UnfinishedModel");
            undergroundField = AccessTools.Field(model, "_undergroundModel") ?? throw new MissingFieldException("_undergroundModel");
            modelSpec = Types.ByName("Timberborn.Buildings.BuildingModelSpec") ?? throw new TypeLoadException("BuildingModelSpec");
            nameProps = new[] { "FinishedModelName", "UnfinishedModelName", "FinishedUncoveredModelName", "UndergroundModelName" }
                .Select(n => AccessTools.Property(modelSpec, n) ?? throw new MissingMemberException(n)).ToArray();
            findChildIfNameNotEmpty = AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildIfNameNotEmpty")
                ?? throw new MissingMethodException("FindChildIfNameNotEmpty");
            var instantiator = Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator") ?? throw new TypeLoadException("TemplateInstantiator");
            var getCached = AccessTools.Method(instantiator, "GetCachedTemplate") ?? throw new MissingMethodException("GetCachedTemplate");
            prefabProp = AccessTools.Property(getCached.ReturnType, "Prefab") ?? throw new MissingMemberException("CachedTemplate.Prefab");
            specsProp = AccessTools.Property(getCached.GetParameters()[0].ParameterType, "Specs") ?? throw new MissingMemberException("Blueprint.Specs");
            var previewFactory = Types.ByName("Timberborn.BlockObjectTools.PreviewFactory") ?? throw new TypeLoadException("PreviewFactory");
            var create = AccessTools.Method(previewFactory, "Create") ?? throw new MissingMethodException("PreviewFactory.Create");
            specBlueprintProp = AccessTools.Property(create.GetParameters()[0].ParameterType, "Blueprint") ?? throw new MissingMemberException("Spec.Blueprint");
            previewGameObjectProp = AccessTools.Property(create.ReturnType, "GameObject") ?? throw new MissingMemberException("Preview.GameObject");
            // All lookups above run before any patch, so a changed game leaves both arms stock.
            harmony.Patch(awake, postfix: new HarmonyMethod(typeof(ColliderTemplates), nameof(TrackModel)));
            if (!Enabled) return;
            harmony.Patch(create, postfix: new HarmonyMethod(typeof(ColliderTemplates), nameof(RestorePreview)));
            harmony.Patch(getCached, postfix: new HarmonyMethod(typeof(ColliderTemplates), nameof(DisableColliders)));
        }

        public static void TrackModel(object __instance) { if (tracking) Models.Add(__instance); }

        public static void DisableColliders(object __0, object __result)
        {
            try
            {
                var prefab = (GameObject)prefabProp.GetValue(__result);
                if (prefab == null || !Seen.Add(prefab)) return;
                var spec = ((IEnumerable)specsProp.GetValue(__0)).Cast<object>().FirstOrDefault(modelSpec.IsInstanceOfType);
                if (spec == null) return;
                var disabled = new List<(string, string, int)>();
                foreach (var nameProp in nameProps)
                {
                    // BuildingModel.Awake's own lookup, so the same objects are touched.
                    var name = (string)nameProp.GetValue(spec);
                    var child = (GameObject)findChildIfNameNotEmpty.Invoke(null, new object[] { prefab, name });
                    if (child == null) continue;
                    foreach (var collider in child.GetComponentsInChildren<Collider>(true))
                        if (collider.enabled)
                        {
                            disabled.Add((name, PathBelow(child.transform, collider.transform), Array.IndexOf(collider.GetComponents<Collider>(), collider)));
                            collider.enabled = false;
                        }
                }
                if (disabled.Count > 0) { Disabled[__0] = disabled; ++TemplatesChanged; CollidersDisabled += disabled.Count; }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] collider template left as is: " + e.Message); }
        }

        public static void RestorePreview(object __0, object __result)
        {
            try
            {
                if (__result == null || !Disabled.TryGetValue(specBlueprintProp.GetValue(__0), out var disabled)) return;
                var root = (GameObject)previewGameObjectProp.GetValue(__result);
                foreach (var (model, path, index) in disabled)
                {
                    var child = (GameObject)findChildIfNameNotEmpty.Invoke(null, new object[] { root, model });
                    var target = child == null ? null : path.Length == 0 ? child.transform : child.transform.Find(path);
                    var colliders = target == null ? null : target.GetComponents<Collider>();
                    if (colliders != null && index >= 0 && index < colliders.Length) colliders[index].enabled = true;
                    else Debug.LogWarning("[LoadSpeed] preview collider not found: " + model + "/" + path);
                }
                ++PreviewsRestored;
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] preview colliders left as is: " + e.Message); }
        }

        private static string PathBelow(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (; t != root; t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        public static void ClearScene() { Seen.Clear(); Disabled.Clear(); Models.Clear(); tracking = true; }

        // Enabled colliders under building models after load; must match between arms.
        public static string Summary()
        {
            tracking = false;
            int models = 0, colliders = 0, enabled = 0;
            foreach (var m in Models)
            {
                var gos = new[] { (GameObject)finishedProp.GetValue(m), (GameObject)uncoveredProp.GetValue(m),
                                  (GameObject)unfinishedProp.GetValue(m), (GameObject)undergroundField.GetValue(m) };
                if (gos.All(go => go == null)) continue; // BaseComponent is not a Unity object; a destroyed entity has no models left
                ++models;
                foreach (var go in gos)
                {
                    if (go == null) continue;
                    foreach (var c in go.GetComponentsInChildren<Collider>(true)) { ++colliders; if (c.enabled) ++enabled; }
                }
            }
            Models.Clear(); // the summary is taken once per load
            return $"buildingModels={models} modelColliders={colliders} enabledColliders={enabled} colliderTemplates={TemplatesChanged} disabledInTemplates={CollidersDisabled} previewsRestored={PreviewsRestored}";
        }
    }
}
