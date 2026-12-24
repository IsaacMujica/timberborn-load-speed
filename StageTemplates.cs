using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // ConstructionSiteProgressVisualizer.Awake takes the children of the building's unfinished model as
    // construction stages and HideAll() deactivates every one of them, then shows the current stage if the building
    // is still unfinished. Each building is switched on with all its stages active, so Unity activates and at once
    // deactivates every stage hierarchy (13.3 s in HideAll in the profile of a 1,557-beaver test save). This hides
    // the stages once in the cached template, so clones start with them inactive and HideAll has nothing to do.
    // The stock code still runs unchanged and shows the same stage; only blueprints that have the visualizer
    // (which hides the stages anyway) are touched.
    internal static class StageTemplates
    {
        public static bool Enabled = true;
        private static bool tracking = true; // only until the after-load summary, so gameplay adds nothing
        public static long TemplatesChanged, StagesHidden;
        private static readonly HashSet<GameObject> Seen = new HashSet<GameObject>();
        private static readonly List<GameObject> StageObjects = new List<GameObject>(); // both arms, for the summary
        private static PropertyInfo prefabProp, specsProp, unfinishedNameProp;
        private static Type visualizerSpec, buildingModelSpec;
        private static FieldInfo stagesField;

        public static void Install(Harmony harmony)
        {
            var visualizer = Types.ByName("Timberborn.ConstructionSites.ConstructionSiteProgressVisualizer") ?? throw new TypeLoadException("ConstructionSiteProgressVisualizer");
            var initializeStages = AccessTools.Method(visualizer, "InitializeStages") ?? throw new MissingMethodException("InitializeStages");
            stagesField = AccessTools.Field(visualizer, "_stages") ?? throw new MissingFieldException("_stages");
            var instantiator = Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator") ?? throw new TypeLoadException("TemplateInstantiator");
            var getCached = AccessTools.Method(instantiator, "GetCachedTemplate") ?? throw new MissingMethodException("GetCachedTemplate");
            prefabProp = AccessTools.Property(getCached.ReturnType, "Prefab") ?? throw new MissingMemberException("CachedTemplate.Prefab");
            specsProp = AccessTools.Property(getCached.GetParameters()[0].ParameterType, "Specs") ?? throw new MissingMemberException("Blueprint.Specs");
            visualizerSpec = Types.ByName("Timberborn.ConstructionSites.ConstructionSiteProgressVisualizerSpec") ?? throw new TypeLoadException("ConstructionSiteProgressVisualizerSpec");
            buildingModelSpec = Types.ByName("Timberborn.Buildings.BuildingModelSpec") ?? throw new TypeLoadException("BuildingModelSpec");
            unfinishedNameProp = AccessTools.Property(buildingModelSpec, "UnfinishedModelName") ?? throw new MissingMemberException("UnfinishedModelName");
            // All lookups above run before any patch, so a changed game leaves both arms stock.
            harmony.Patch(initializeStages, postfix: new HarmonyMethod(typeof(StageTemplates), nameof(TrackStages)));
            if (Enabled) harmony.Patch(getCached, postfix: new HarmonyMethod(typeof(StageTemplates), nameof(HideStages)));
        }

        public static void TrackStages(object __instance)
        {
            foreach (var stage in (List<GameObject>)stagesField.GetValue(__instance)) if (tracking) StageObjects.Add(stage);
        }

        public static void HideStages(object __0, object __result)
        {
            try
            {
                var prefab = (GameObject)prefabProp.GetValue(__result);
                if (prefab == null || !Seen.Add(prefab)) return;
                var specs = ((IEnumerable)specsProp.GetValue(__0)).Cast<object>().ToList();
                if (!specs.Any(visualizerSpec.IsInstanceOfType)) return;
                var model = specs.FirstOrDefault(buildingModelSpec.IsInstanceOfType);
                var name = model == null ? null : (string)unfinishedNameProp.GetValue(model);
                if (string.IsNullOrEmpty(name)) return; // InitializeStages finds no stages either
                var unfinished = Timberborn.Common.GameObjectExtensions.FindChild(prefab, name); // BuildingModel's lookup
                if (unfinished == null) return;
                var hidden = 0;
                foreach (Transform stage in unfinished.transform)
                    if (stage.gameObject.activeSelf) { stage.gameObject.SetActive(false); ++hidden; }
                if (hidden > 0) { ++TemplatesChanged; StagesHidden += hidden; }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] stage template left as is: " + e.Message); }
        }

        public static void ClearScene() { Seen.Clear(); StageObjects.Clear(); tracking = true; }

        // Active construction stages after load; stock shows one stage per unfinished building and none otherwise.
        public static string Summary()
        {
            int alive = 0, active = 0;
            tracking = false;
            foreach (var go in StageObjects) { if (go == null) continue; ++alive; if (go.activeSelf) ++active; }
            StageObjects.Clear(); // the summary is taken once per load
            return $"stages={alive} activeStages={active} stageTemplates={TemplatesChanged} hiddenStages={StagesHidden}";
        }
    }
}
