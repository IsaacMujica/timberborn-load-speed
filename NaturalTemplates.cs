using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Growable.InitializeEntity builds two NaturalResourceLifecycleModels from the full model's "Mature" and
    // "Seedling" children, each with "#Alive", "#Dying" and optional "#Dead" children. On load
    // NaturalResourceModel.ShowCurrentModel hides all of them and then Show sets each child of the current stage
    // active or inactive explicitly, so the end state does not depend on the template. Every tree and crop is
    // switched on with all six active, and Unity activates and at once deactivates them (Growable.HideModel 4.1 s in
    // the 0.4.0 profile). This deactivates them once in the cached template. Only entities (EntityService.Instantiate)
    // run InitializeEntity; every other clone (building, plant and tooltip previews) keeps the template's state, so
    // any clone made outside EntityService gets them switched back on, while still inactive, to match stock.
    internal static class NaturalTemplates
    {
        public static bool Enabled = true;
        public static long TemplatesChanged, ModelsHidden, PreviewsRestored;
        private static readonly string[] Stages = { "Mature", "Seedling" };      // Growable.InitializeEntity
        private static readonly string[] States = { "#Alive", "#Dying", "#Dead" }; // NaturalResourceLifecycleModel.Create
        private static bool tracking = true; // only until the after-load summary, so gameplay adds nothing
        private static readonly HashSet<GameObject> Seen = new HashSet<GameObject>();
        private static readonly Dictionary<object, List<string>> Hidden = new Dictionary<object, List<string>>(); // blueprint -> "stage/state"
        private static readonly List<object> Growables = new List<object>(); // both arms, for the summary
        private static PropertyInfo prefabProp, specsProp, fullNameProp, componentGameObjectProp;
        [ThreadStatic] private static int entityDepth;
        private static Type growableSpec, modelSpec;
        private static MethodInfo findChildIfNameNotEmpty;

        public static void Install(Harmony harmony)
        {
            var growable = Types.ByName("Timberborn.Growing.Growable") ?? throw new TypeLoadException("Growable");
            var awake = AccessTools.Method(growable, "Awake") ?? throw new MissingMethodException("Growable.Awake");
            componentGameObjectProp = AccessTools.Property(growable, "GameObject") ?? throw new MissingMemberException("BaseComponent.GameObject");
            growableSpec = Types.ByName("Timberborn.Growing.GrowableSpec") ?? throw new TypeLoadException("GrowableSpec");
            modelSpec = Types.ByName("Timberborn.BlockObjectModelSystem.BlockObjectModelSpec") ?? throw new TypeLoadException("BlockObjectModelSpec");
            fullNameProp = AccessTools.Property(modelSpec, "FullModelName") ?? throw new MissingMemberException("FullModelName");
            findChildIfNameNotEmpty = AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildIfNameNotEmpty")
                ?? throw new MissingMethodException("FindChildIfNameNotEmpty");
            var instantiator = Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator") ?? throw new TypeLoadException("TemplateInstantiator");
            var getCached = AccessTools.Method(instantiator, "GetCachedTemplate") ?? throw new MissingMethodException("GetCachedTemplate");
            prefabProp = AccessTools.Property(getCached.ReturnType, "Prefab") ?? throw new MissingMemberException("CachedTemplate.Prefab");
            specsProp = AccessTools.Property(getCached.GetParameters()[0].ParameterType, "Specs") ?? throw new MissingMemberException("Blueprint.Specs");
            var instantiate = AccessTools.Method(instantiator, "Instantiate") ?? throw new MissingMethodException("TemplateInstantiator.Instantiate");
            if (instantiate.ReturnType != typeof(GameObject)) throw new MissingMethodException("TemplateInstantiator.Instantiate returns " + instantiate.ReturnType);
            var entityService = Types.ByName("Timberborn.EntitySystem.EntityService") ?? throw new TypeLoadException("EntityService");
            var entityInstantiate = AccessTools.GetDeclaredMethods(entityService).Where(m => m.Name == "Instantiate").ToList();
            if (entityInstantiate.Count == 0) throw new MissingMethodException("EntityService.Instantiate");
            // All lookups above run before any patch, so a changed game leaves both arms stock.
            harmony.Patch(awake, postfix: new HarmonyMethod(typeof(NaturalTemplates), nameof(TrackGrowable)));
            if (!Enabled) return;
            foreach (var m in entityInstantiate)
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(NaturalTemplates), nameof(EnterEntity)), finalizer: new HarmonyMethod(typeof(NaturalTemplates), nameof(ExitEntity)));
            harmony.Patch(instantiate, postfix: new HarmonyMethod(typeof(NaturalTemplates), nameof(RestoreNonEntity)));
            harmony.Patch(getCached, postfix: new HarmonyMethod(typeof(NaturalTemplates), nameof(HideModels)));
        }

        public static void TrackGrowable(object __instance) { if (tracking) Growables.Add(__instance); }

        // The lifecycle model objects as the stock lookup finds them: direct children by name below the full model.
        private static IEnumerable<(string key, GameObject go)> Models(GameObject root, string fullName)
        {
            var full = (GameObject)findChildIfNameNotEmpty.Invoke(null, new object[] { root, fullName });
            if (full == null) yield break;
            foreach (var stage in Stages)
            {
                var s = full.transform.Find(stage);
                if (s == null) continue;
                foreach (var state in States)
                {
                    var t = s.Find(state);
                    if (t != null) yield return (stage + "/" + state, t.gameObject);
                }
            }
        }

        private static string FullName(IEnumerable specs)
        {
            var list = specs.Cast<object>().ToList();
            if (!list.Any(growableSpec.IsInstanceOfType)) return null;
            var spec = list.FirstOrDefault(modelSpec.IsInstanceOfType);
            return spec == null ? null : (string)fullNameProp.GetValue(spec);
        }

        public static void HideModels(object __0, object __result)
        {
            try
            {
                var prefab = (GameObject)prefabProp.GetValue(__result);
                if (prefab == null || !Seen.Add(prefab)) return;
                var fullName = FullName((IEnumerable)specsProp.GetValue(__0));
                if (string.IsNullOrEmpty(fullName)) return;
                var hidden = new List<string>();
                foreach (var (key, go) in Models(prefab, fullName))
                    if (go.activeSelf) { go.SetActive(false); hidden.Add(key); }
                if (hidden.Count > 0) { Hidden[__0] = hidden; ++TemplatesChanged; ModelsHidden += hidden.Count; }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] natural template left as is: " + e.Message); }
        }

        public static void EnterEntity() => ++entityDepth;
        public static Exception ExitEntity(Exception __exception) { --entityDepth; return __exception; }

        public static void RestoreNonEntity(object __0, GameObject __result)
        {
            try
            {
                if (entityDepth > 0 || __result == null) return;
                var blueprint = __0;
                if (!Hidden.TryGetValue(blueprint, out var hidden)) return;
                var root = __result;
                var fullName = FullName((IEnumerable)specsProp.GetValue(blueprint));
                var models = Models(root, fullName).ToDictionary(m => m.key, m => m.go);
                foreach (var key in hidden)
                    if (models.TryGetValue(key, out var go)) go.SetActive(true);
                    else Debug.LogWarning("[LoadSpeed] preview natural model not found: " + key);
                ++PreviewsRestored;
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] preview natural models left as is: " + e.Message); }
        }

        public static void ClearScene() { Seen.Clear(); Hidden.Clear(); Growables.Clear(); tracking = true; }

        // Active lifecycle models after load; stock shows one state of one stage per living plant.
        public static string Summary()
        {
            tracking = false;
            int plants = 0, models = 0, active = 0;
            foreach (var g in Growables)
            {
                var go = (GameObject)componentGameObjectProp.GetValue(g);
                if (go == null) continue;
                ++plants;
                foreach (Transform stage in go.GetComponentsInChildren<Transform>(true))
                {
                    if (Array.IndexOf(Stages, stage.name) < 0) continue;
                    foreach (var state in States)
                    {
                        var t = stage.Find(state);
                        if (t == null) continue;
                        ++models; if (t.gameObject.activeSelf) ++active;
                    }
                }
            }
            Growables.Clear(); // the summary is taken once per load
            return $"plants={plants} lifecycleModels={models} activeLifecycle={active} naturalTemplates={TemplatesChanged} hiddenNatural={ModelsHidden} naturalPreviews={PreviewsRestored}";
        }
    }
}
