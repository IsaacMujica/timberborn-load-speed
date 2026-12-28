using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Timberborn.Localization;
using Timberborn.SingletonSystem;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoadSpeed
{
    // Lines for the scripted in-game checks, only with -loadSpeedSelfCheck. Without the flag nothing here is
    // bound or called. It never changes the town: X-Ray mode is switched on and off through X-Ray's own manager, the
    // Spanish texts are read with the game's own loader without changing the language, and a construction model with
    // moving parts is compared with the game's own when it is made.
    internal sealed class SelfCheck : IUpdatableSingleton
    {
        internal static bool On;
        private static long compared, different;
        private static string firstDifference = "none";

        private readonly ILocalizationService localization;
        private float next;
        private int step, waitFrames;
        private string moving;
        private object manager, terrain;
        private List<(Renderer Tile, ShadowCastingMode Cast, bool Receive)> before;
        private string control;

        public SelfCheck(ILocalizationService localization) { this.localization = localization; compared = different = 0; firstDifference = "none"; }

        internal static void Compare(string building, string expected, string made, Func<string> difference)
        {
            ++compared;
            if (expected != made && ++different == 1) firstDifference = building + " " + difference();
        }

        public void UpdateSingleton()
        {
            // Frames as well as time: the ground is rebuilt over the frames after a mode change.
            if (++waitFrames < 60 || Time.realtimeSinceStartup < next) return;
            next = Time.realtimeSinceStartup + 3f;
            waitFrames = 0;
            LogMoving();
            if (step > 5) return;
            try { Step(step++); }
            catch (Exception e)
            {
                step = 6;
                XRayShadows.Suspended = false;
                Debug.LogWarning("[LoadSpeed] selfcheck failed: " + e);
            }
        }

        private void LogMoving()
        {
            var line = $"movingTemplates={SlimVariants.MovingTemplates} movingFilled={SlimVariants.MovingFilled} failures={SlimVariants.Failures} compared={compared} different={different} first={firstDifference}";
            if (line == moving) return;
            moving = line;
            Debug.Log("[LoadSpeed] selfcheck moving: " + line);
        }

        private void Step(int at)
        {
            switch (at)
            {
                case 0: return; // the first seconds after the load
                case 1:
                    Spanish();
                    var type = Types.ByName("IgorZ.XRay.Core.XRayModeManager");
                    manager = type == null ? null : AccessTools.Property(type, "Instance").GetValue(null);
                    if (manager == null) { step = 6; Debug.Log("[LoadSpeed] selfcheck xray: not installed"); return; }
                    terrain = AccessTools.Field(type, "_transparentTerrainMeshService").GetValue(manager);
                    before = Tiles().Select(t => (t, t.shadowCastingMode, t.receiveShadows)).ToList();
                    // First without the fix: this shows that the check can see the fault.
                    XRayShadows.Suspended = true;
                    SetMode(true);
                    return;
                case 2: SetMode(false); return;
                case 3:
                    control = Count();
                    foreach (var (tile, cast, receive) in before) if (tile != null) { tile.shadowCastingMode = cast; tile.receiveShadows = receive; }
                    XRayShadows.Suspended = false;
                    SetMode(true);
                    return;
                case 4: control += " inMode=" + Count(); SetMode(false); return;
                case 5:
                    Debug.Log($"[LoadSpeed] selfcheck xray: enabled={XRayShadows.Enabled} before={before.Count(b => b.Cast != ShadowCastingMode.Off)}/{before.Count} withoutFix={control} withFix={Count()}");
                    return;
            }
        }

        private void SetMode(bool on) => AccessTools.Method(manager.GetType(), "SetActiveMode", new[] { typeof(bool) }).Invoke(manager, new object[] { on });

        private List<Renderer> Tiles() =>
            ((IEnumerable)AccessTools.Method(terrain.GetType(), "GetTerrainRenderers", new[] { typeof(bool) }).Invoke(terrain, new object[] { true })).Cast<Renderer>().ToList();

        // Ground tiles that cast shadows / all ground tiles.
        private string Count() { var tiles = Tiles(); return tiles.Count(t => t.shadowCastingMode != ShadowCastingMode.Off) + "/" + tiles.Count; }

        private void Spanish()
        {
            var loader = AccessTools.Field(localization.GetType(), "_localizationLoader").GetValue(localization);
            var get = AccessTools.Method(loader.GetType(), "GetLocalization", new[] { typeof(string), typeof(bool) });
            // true: no warning for the texts other mods have not translated.
            var english = (Dictionary<string, string>)get.Invoke(loader, new object[] { "enUS", true });
            var spanish = (Dictionary<string, string>)get.Invoke(loader, new object[] { "esES", true });
            var keys = english.Keys.Where(k => k.StartsWith("LoadSpeed.", StringComparison.Ordinal)).ToList();
            var same = keys.Where(k => !spanish.TryGetValue(k, out var text) || string.IsNullOrEmpty(text) || text == english[k]).ToList();
            Debug.Log($"[LoadSpeed] selfcheck spanish: keys={keys.Count} untranslated={same.Count} first={same.FirstOrDefault() ?? "none"} sample={(spanish.TryGetValue("LoadSpeed.LazyUnfinished", out var sample) ? sample : "none")}");
        }
    }
}
