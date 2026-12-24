using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // After a load the game builds one hidden planting preview model for every marked planting spot
    // (PlantablePreviewService.PostLoad), although they are only seen in planting mode. Here PostLoad builds none; a spot's
    // preview is built, hidden, the first time the game asks for it (ShowPreview when planting mode opens or the visible
    // level changes, GetPreview when a spot is highlighted), which is the state PostLoad would have left it in. Hiding a
    // preview that was never built is already a no-op in the game. Spots marked after the load are built at once, as before.
    internal static class LazyPlantingPreviews
    {
        internal static bool Enabled = true, Verify;
        internal static long Skipped, Built, Mismatches;
        private static bool active, building;
        private static FieldInfo previewsField, plantingField;
        private static MethodInfo arrayGet, createPreview, hide, getResourceAt, plantingCoordinates;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var service = Types.ByName("Timberborn.PlantingUI.PlantablePreviewService") ?? throw new MissingMemberException("PlantablePreviewService");
            previewsField = AccessTools.Field(service, "_previews") ?? throw new MissingFieldException("_previews");
            plantingField = AccessTools.Field(service, "_plantingService") ?? throw new MissingFieldException("_plantingService");
            arrayGet = AccessTools.Method(previewsField.FieldType, "Get", new[] { typeof(int), typeof(int), typeof(int) }) ?? throw new MissingMethodException("previews Get");
            createPreview = AccessTools.Method(service, "CreatePreview", new[] { typeof(string), typeof(Vector3Int) }) ?? throw new MissingMethodException("CreatePreview");
            hide = AccessTools.Method(createPreview.ReturnType, "Hide") ?? throw new MissingMethodException("PlantablePreview.Hide");
            getResourceAt = AccessTools.Method(plantingField.FieldType, "GetResourceAt", new[] { typeof(Vector3Int) }) ?? throw new MissingMethodException("GetResourceAt");
            plantingCoordinates = AccessTools.PropertyGetter(plantingField.FieldType, "PlantingCoordinates") ?? throw new MissingMethodException("PlantingCoordinates");
            var show = AccessTools.Method(service, "ShowPreview", new[] { typeof(Vector3Int) }) ?? throw new MissingMethodException("ShowPreview");
            var get = AccessTools.Method(service, "GetPreview", new[] { typeof(Vector3Int) }) ?? throw new MissingMethodException("GetPreview");
            var unset = AccessTools.Method(service, "OnPlantingCoordinatesUnset") ?? throw new MissingMethodException("OnPlantingCoordinatesUnset");
            var postLoad = AccessTools.Method(service, "PostLoad") ?? throw new MissingMethodException("PostLoad");
            harmony.Patch(show, prefix: new HarmonyMethod(typeof(LazyPlantingPreviews), nameof(Ensure)));
            harmony.Patch(get, prefix: new HarmonyMethod(typeof(LazyPlantingPreviews), nameof(Ensure)));
            harmony.Patch(unset, prefix: new HarmonyMethod(typeof(LazyPlantingPreviews), nameof(UnsetPrefix)));
            harmony.Patch(postLoad, prefix: new HarmonyMethod(typeof(LazyPlantingPreviews), nameof(PostLoadPrefix)));
        }

        internal static void ClearScene() { active = building = false; Skipped = Built = Mismatches = 0; }

        internal static string Summary() => $"plantingPreviewsSkipped={Skipped} plantingPreviewsBuilt={Built} plantingPreviewMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";

        private static bool PostLoadPrefix(object __instance)
        {
            if (plantingCoordinates.Invoke(plantingField.GetValue(__instance), null) is System.Collections.IEnumerable spots)
                foreach (var _ in spots) ++Skipped;
            active = true;
            // -loadSpeedVerify: build every preview through the lazy path now and check each ends built and hidden,
            // the state the game's PostLoad leaves it in.
            if (Verify && plantingCoordinates.Invoke(plantingField.GetValue(__instance), null) is System.Collections.IEnumerable all)
                foreach (Vector3Int c in all)
                {
                    Ensure(__instance, c);
                    var preview = Slot(__instance, c);
                    if (preview == null || Traverse.Create(preview).Property("IsShown").GetValue<bool>()) ++Mismatches;
                }
            return false;
        }

        private static object Slot(object service, Vector3Int c) => arrayGet.Invoke(previewsField.GetValue(service), new object[] { c.x, c.y, c.z });

        private static void Ensure(object __instance, Vector3Int __0)
        {
            if (!active || building || Slot(__instance, __0) != null) return;
            if (!(getResourceAt.Invoke(plantingField.GetValue(__instance), new object[] { __0 }) is string resource)) return;
            building = true;
            try { hide.Invoke(createPreview.Invoke(__instance, new object[] { resource, __0 }), null); ++Built; }
            finally { building = false; }
        }

        // Never built: there is nothing to destroy, and the slot is already empty.
        private static bool UnsetPrefix(object __instance, object __0)
        {
            if (!active) return true;
            var c = Traverse.Create(__0).Property("Coordinates").GetValue<Vector3Int>();
            return Slot(__instance, c) != null;
        }
    }
}
