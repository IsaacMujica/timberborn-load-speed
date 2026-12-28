using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoadSpeed
{
    // X-Ray (IgorZ.XRay) saves the shadow settings of every ground tile in one shared pair of fields and then
    // switches the tile's shadows off. Turning its mode on also rebuilds every tile, which runs the same method again
    // on tiles that are already off, so the saved value becomes "off" and leaving the mode writes that back: the ground
    // casts no shadow until the save is loaded again. Here a call on a tile whose shadows are already off keeps the
    // values saved before it. Runs only while X-Ray mode is on. The switch is read on each call, so it works without a restart.
    internal static class XRayShadows
    {
        internal static bool Allowed = true; // false with -loadSpeedNoXRayShadows
        internal static bool Suspended; // SelfCheck only, for its run without the fix
        internal static bool Enabled => Allowed && !Suspended && LoadSpeedSettings.Stored("XRayShadows");

        internal static void Install(Harmony harmony)
        {
            if (!Allowed) return;
            var service = Types.ByName("IgorZ.XRay.Core.TransparentTerrainMeshService");
            if (service == null) { Debug.Log("[LoadSpeed] X-Ray not installed; nothing to fix"); return; }
            // One Patch call: a missing method or field (another X-Ray version) throws before anything changes.
            harmony.Patch(AccessTools.Method(service, "SetXRayRenderer", new[] { typeof(Renderer) }) ?? throw new MissingMethodException("TransparentTerrainMeshService.SetXRayRenderer(Renderer)"),
                prefix: new HarmonyMethod(typeof(XRayShadows), nameof(Before)),
                postfix: new HarmonyMethod(typeof(XRayShadows), nameof(After)));
        }

        // Harmony's three underscores plus the field name, which starts with one itself.
        private static void Before(Renderer __0, ShadowCastingMode ____originalShadowCastingMode, bool ____originalReceiveShadows, out (bool Keep, ShadowCastingMode Cast, bool Receive) __state) =>
            __state = (__0.shadowCastingMode == ShadowCastingMode.Off && Enabled, ____originalShadowCastingMode, ____originalReceiveShadows);

        private static void After(ref ShadowCastingMode ____originalShadowCastingMode, ref bool ____originalReceiveShadows, (bool Keep, ShadowCastingMode Cast, bool Receive) __state)
        {
            if (!__state.Keep) return;
            ____originalShadowCastingMode = __state.Cast;
            ____originalReceiveShadows = __state.Receive;
        }
    }
}
