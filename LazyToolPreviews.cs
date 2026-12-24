using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using Timberborn.BlockObjectTools;
using Timberborn.BlockSystem;

namespace LoadSpeed
{
    // Every building tool in the bottom bar gets a PreviewPlacer when the game scene loads, and
    // PreviewPlacerFactory.Create builds the tool's first preview right then (a full model instantiation with a
    // timbermesh import); the remaining previews already sit behind a Lazy. On a 154-mod save the profiler put 83 s
    // (21.6%) of a 384 s load under EagerlyCreateFirstPreview. This prefix builds the same PreviewPlacer with the first
    // preview inside the same Lazy, so all previews are made the first time the tool needs them, as the others are.
    // The array the Lazy returns is identical: [first, then amount - 1 more from PreviewFactory.Create].
    internal static class LazyToolPreviews
    {
        internal static bool Enabled = true, Verify;
        internal static int Created;
        private static readonly List<KeyValuePair<Lazy<Preview[]>, int>> Pending = new List<KeyValuePair<Lazy<Preview[]>, int>>();
        private static AccessTools.FieldRef<PreviewPlacerFactory, PreviewShower> shower;
        private static AccessTools.FieldRef<PreviewPlacerFactory, PreviewFactory> factory;
        private static AccessTools.FieldRef<PreviewPlacerFactory, BlockObjectValidationService> validation;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            shower = AccessTools.FieldRefAccess<PreviewPlacerFactory, PreviewShower>("_previewShower");
            factory = AccessTools.FieldRefAccess<PreviewPlacerFactory, PreviewFactory>("_previewFactory");
            validation = AccessTools.FieldRefAccess<PreviewPlacerFactory, BlockObjectValidationService>("_blockObjectValidationService");
            harmony.Patch(AccessTools.Method(typeof(PreviewPlacerFactory), nameof(PreviewPlacerFactory.Create)),
                prefix: new HarmonyMethod(typeof(LazyToolPreviews), nameof(CreatePrefix)));
        }

        private static bool CreatePrefix(PreviewPlacerFactory __instance, PlaceableBlockObjectSpec __0, ref PreviewPlacer __result)
        {
            var spec = __0;
            var amount = spec.Layout.GetPreviewCount();
            var previewFactory = factory(__instance);
            var previews = new Lazy<Preview[]>(() =>
            {
                var array = new Preview[amount];
                for (var i = 0; i < amount; i++) array[i] = previewFactory.Create(spec);
                return array;
            });
            ++Created;
            if (Verify) Pending.Add(new KeyValuePair<Lazy<Preview[]>, int>(previews, amount));
            __result = new PreviewPlacer(shower(__instance), validation(__instance), spec.Layout.ShouldShowAllPreviews(), previews);
            return false;
        }
    
        // -loadSpeedVerify: after the load, make every deferred preview now and check each array is complete.
        internal static string Summary()
        {
            if (!Verify || Pending.Count == 0) return $"lazyPreviewPlacers={Created} lazyPreviewCheck=unchecked";
            int ok = 0, bad = 0, failed = 0, previews = 0;
            var clock = Stopwatch.StartNew();
            foreach (var p in Pending)
            {
                try
                {
                    var array = p.Key.Value;
                    previews += array.Length;
                    if (array.Length == p.Value && Array.TrueForAll(array, x => x != null)) ++ok; else ++bad;
                }
                catch (Exception e) { if (failed++ == 0) UnityEngine.Debug.LogWarning("[LoadSpeed] lazy preview failed: " + e); }
            }
            var summary = $"lazyPreviewPlacers={Created} lazyPreviewCheck ok={ok} bad={bad} failed={failed} previews={previews} forcedMs={clock.ElapsedMilliseconds}";
            Pending.Clear();
            return summary;
        }

        internal static void ClearScene() { Pending.Clear(); Created = 0; }
    }
}
