using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // DynamicPathModel.Awake runs when a path entity is switched on, with every child already active.
    // InitializeModels then calls GetModelVariant for 6 ground and 6 roof variants, and each one does
    // child.SetActive(false): Unity activates 12 model hierarchies per path tile and immediately deactivates them.
    // The profile of a 1,557-beaver test save put 31.5 s of the load in GetModelVariant, almost all in SetActive.
    // This hides those variant children once in the cached template, before any clone is made, so clones start
    // with them inactive and the stock SetActive(false) finds nothing to do. The stock code still runs unchanged:
    // it finds the same children, sets their material and shows the matching one, so the end state is the same.
    internal static class PathTemplates
    {
        public static bool Enabled = true;
        private static bool tracking = true; // only until the after-load summary, so gameplay adds nothing
        public static long TemplatesChanged, ChildrenHidden;
        private static readonly string[] Variants = { "0000", "0010", "1010", "0011", "0111", "1111" }; // InitializeModels' list
        private static readonly HashSet<GameObject> Seen = new HashSet<GameObject>();
        private static readonly List<GameObject> VariantObjects = new List<GameObject>(); // both arms, for the summary
        private static PropertyInfo prefabProp, specsProp, groundProp, roofProp;
        private static Type specType;

        public static void Install(Harmony harmony)
        {
            var dynamicPathModel = Types.ByName("Timberborn.PathSystem.DynamicPathModel") ?? throw new TypeLoadException("DynamicPathModel");
            var getVariant = AccessTools.Method(dynamicPathModel, "GetModelVariant", new[] { typeof(string), typeof(string), typeof(Material) })
                ?? throw new MissingMethodException("DynamicPathModel.GetModelVariant");
            var instantiator = Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator") ?? throw new TypeLoadException("TemplateInstantiator");
            var getCached = AccessTools.Method(instantiator, "GetCachedTemplate") ?? throw new MissingMethodException("GetCachedTemplate");
            prefabProp = AccessTools.Property(getCached.ReturnType, "Prefab") ?? throw new MissingMemberException("CachedTemplate.Prefab");
            specsProp = AccessTools.Property(getCached.GetParameters()[0].ParameterType, "Specs") ?? throw new MissingMemberException("Blueprint.Specs");
            specType = Types.ByName("Timberborn.PathSystem.DynamicPathModelSpec") ?? throw new TypeLoadException("DynamicPathModelSpec");
            groundProp = AccessTools.Property(specType, "GroundModelPrefix") ?? throw new MissingMemberException("GroundModelPrefix");
            roofProp = AccessTools.Property(specType, "RoofModelPrefix") ?? throw new MissingMemberException("RoofModelPrefix");
            // All lookups above run before any patch, so a changed game leaves both arms stock.
            harmony.Patch(getVariant, postfix: new HarmonyMethod(typeof(PathTemplates), nameof(TrackVariant)));
            if (Enabled) harmony.Patch(getCached, postfix: new HarmonyMethod(typeof(PathTemplates), nameof(HideVariants)));
        }

        public static void TrackVariant(GameObject __result) { if (__result != null) if (tracking) VariantObjects.Add(__result); }

        public static void HideVariants(object __0, object __result)
        {
            try
            {
                var prefab = (GameObject)prefabProp.GetValue(__result);
                if (prefab == null || !Seen.Add(prefab)) return;
                var spec = ((System.Collections.IEnumerable)specsProp.GetValue(__0)).Cast<object>().FirstOrDefault(s => specType.IsInstanceOfType(s));
                if (spec == null) return;
                var hidden = 0;
                foreach (var prefix in new[] { (string)groundProp.GetValue(spec), (string)roofProp.GetValue(spec) })
                {
                    if (string.IsNullOrWhiteSpace(prefix)) continue; // AddModel skips these too
                    foreach (var variant in Variants)
                    {
                        var child = Timberborn.Common.GameObjectExtensions.FindChild(prefab, prefix + variant); // the stock lookup
                        if (child != null && child.activeSelf) { child.SetActive(false); ++hidden; }
                    }
                }
                if (hidden > 0) { ++TemplatesChanged; ChildrenHidden += hidden; }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] path template left as is: " + e.Message); }
        }

        public static void ClearScene() { Seen.Clear(); VariantObjects.Clear(); tracking = true; }

        // Active variant children after load; the stock end state has only each tile's current model active.
        public static string Summary()
        {
            int alive = 0, active = 0;
            tracking = false;
            foreach (var go in VariantObjects) { if (go == null) continue; ++alive; if (go.activeSelf) ++active; }
            VariantObjects.Clear(); // the summary is taken once per load
            return $"pathVariants={alive} activeVariants={active} pathTemplates={TemplatesChanged} hiddenInTemplates={ChildrenHidden}";
        }
    }
}
