using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // ChooChoo's one-way train tracks each get two sign posts (#Signal and #ChainSignal, about 20 parts each), and BuildTwin
    // clones both again for the reverse direction. 2,905 of 3,159 tracks are TwoWay and show none of them, yet all of them
    // carried the parts. This leaves the signs and the twin out until the track is not TwoWay or a signal is asked for: the
    // signs' parts come from SlimVariants' templates (FillSigns), the twin from BuildTwin (Make). A track with an authored
    // reverse sign is left as it is.
    internal static class TrackSigns
    {
        internal static bool Enabled = true;
        internal static long TracksWaiting, Made, Failures;
        private const string TrackName = "ChooChoo.TrackSystem.OneWayTrack";
        private const string LightName = "ChooChoo.TrackSystem.TrackSignalLightController";
        private const string BaseName = "Timberborn.BaseComponentSystem.BaseComponent";
        private const string CacheName = "Timberborn.BaseComponentSystem.ComponentCache";
        private static bool installed, building;
        private static Type trackType, baseType, lightType, cacheType;
        private static FieldInfo signal, chainSignal, reverseSignal, reverseChainSignal, nodeTransform, twinRoot, mode, lightingScoped, lightToggle, cacheComponents;
        private static PropertyInfo gameObjectProp;
        private static MethodInfo buildTwin, applyVisual, signalWorldPosition, scopeLighting;
        private static object twoWay;
        private static readonly HashSet<object> Failed = new HashSet<object>(SlimVariants.ByReference.Instance); // tracks whose Make failed: not retried

        // The switch is on and the one-way track type exists; SlimVariants uses this to decide whether to install.
        internal static bool Active => Enabled && Types.ByName(TrackName) != null;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            trackType = Types.ByName(TrackName);
            if (trackType == null) { Debug.Log("[LoadSpeed] track signs: ChooChoo one-way tracks not installed"); return; }
            // Every type, field and method is resolved before the first patch, so a changed game leaves the tracks stock.
            baseType = Need(Types.ByName(BaseName), BaseName);
            gameObjectProp = Need(AccessTools.Property(baseType, "GameObject"), "BaseComponent.GameObject");
            cacheType = Need(Types.ByName(CacheName), CacheName);
            cacheComponents = Need(AccessTools.Field(cacheType, "_components"), "ComponentCache._components");
            signal = Need(AccessTools.Field(trackType, "_signal"), "_signal");
            chainSignal = Need(AccessTools.Field(trackType, "_chainSignal"), "_chainSignal");
            reverseSignal = Need(AccessTools.Field(trackType, "_reverseSignal"), "_reverseSignal");
            reverseChainSignal = Need(AccessTools.Field(trackType, "_reverseChainSignal"), "_reverseChainSignal");
            var node = signal.FieldType;
            foreach (var f in new[] { chainSignal, reverseSignal, reverseChainSignal })
                if (f.FieldType != node) throw new MissingFieldException("sign fields have different types");
            if (node != typeof(Transform)) nodeTransform = Need(AccessTools.Field(node, "Transform"), "SignNode.Transform");
            twinRoot = Need(AccessTools.Field(trackType, "_twinRoot"), "_twinRoot");
            mode = Need(AccessTools.Field(trackType, "_mode"), "_mode");
            if (!Enum.IsDefined(mode.FieldType, "TwoWay")) throw new MissingFieldException("OneWayMode.TwoWay");
            twoWay = Enum.Parse(mode.FieldType, "TwoWay");
            buildTwin = Need(AccessTools.Method(trackType, "BuildTwin", Type.EmptyTypes), "BuildTwin");
            applyVisual = Need(AccessTools.Method(trackType, "ApplyVisual", Type.EmptyTypes), "ApplyVisual");
            signalWorldPosition = Need(AccessTools.Method(trackType, "SignalWorldPosition", new[] { typeof(int) }), "SignalWorldPosition");
            lightType = Need(Types.ByName(LightName), LightName);
            lightingScoped = Need(AccessTools.Field(lightType, "_lightingScoped"), "_lightingScoped");
            lightToggle = Need(AccessTools.Field(lightType, "_toggle"), "_toggle");
            scopeLighting = Need(AccessTools.Method(lightType, "ScopeLightingToLanterns", Type.EmptyTypes), "ScopeLightingToLanterns");
            harmony.Patch(buildTwin, prefix: new HarmonyMethod(typeof(TrackSigns), nameof(BeforeBuildTwin)));
            harmony.Patch(applyVisual, prefix: new HarmonyMethod(typeof(TrackSigns), nameof(BeforeApplyVisual)));
            harmony.Patch(signalWorldPosition, prefix: new HarmonyMethod(typeof(TrackSigns), nameof(BeforeSignalWorldPosition)));
            harmony.Patch(scopeLighting, prefix: new HarmonyMethod(typeof(TrackSigns), nameof(BeforeScope)));
            installed = true;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        internal static bool IsTrack(object component) => component != null && trackType != null && trackType.IsInstanceOfType(component);

        // Managed: has a sign post and no authored reverse one, so BuildTwin would clone the reverse signs.
        internal static bool Managed(object track) =>
            (signal.GetValue(track) != null || chainSignal.GetValue(track) != null)
            && reverseSignal.GetValue(track) == null && reverseChainSignal.GetValue(track) == null;

        // The sign posts of a managed track, or an empty array. SlimVariants learns them with the template.
        internal static GameObject[] SignRoots(object track)
        {
            if (!installed || track == null || !Managed(track)) return Array.Empty<GameObject>();
            var roots = new List<GameObject>(2);
            foreach (var node in new[] { signal.GetValue(track), chainSignal.GetValue(track) })
            {
                var root = RootOf(node);
                if (root != null) roots.Add(root.gameObject);
            }
            return roots.ToArray();
        }

        private static Transform RootOf(object node)
        {
            if (node == null) return null;
            if (node is Transform t) return t;
            return (Transform)nodeTransform.GetValue(node);
        }

        private static bool BeforeBuildTwin(object __instance)
        {
            if (building || !Managed(__instance)) return true;
            ++TracksWaiting;
            return false;
        }

        private static void BeforeApplyVisual(object __instance)
        {
            if (Managed(__instance) && !mode.GetValue(__instance).Equals(twoWay) && twinRoot.GetValue(__instance) == null) Make(__instance);
        }

        private static void BeforeSignalWorldPosition(object __instance)
        {
            if (!Managed(__instance) || twinRoot.GetValue(__instance) != null) return;
            Make(__instance);
            applyVisual.Invoke(__instance, null);
        }

        // Holds the lighting back while a managed track has no twin yet; once the twin exists the game's own code runs.
        private static bool BeforeScope(object __instance)
        {
            if (!baseType.IsInstanceOfType(__instance)) return true;
            var entity = (GameObject)gameObjectProp.GetValue(__instance);
            if (entity == null) return true;
            var track = ComponentOf(entity, TrackName);
            return track == null || !(Managed(track) && twinRoot.GetValue(track) == null);
        }

        private static void Make(object track)
        {
            if (Failed.Contains(track)) return;
            // Not reached from the entity's own Awake: there _mode is still TwoWay, so ApplyVisual does not call this.
            var entity = (GameObject)gameObjectProp.GetValue(track);
            try
            {
                SlimVariants.FillSigns(entity, SignRoots(track));
                building = true;
                buildTwin.Invoke(track, null);
                var twin = (Transform)twinRoot.GetValue(track);
                if (twin == null) throw new InvalidOperationException("BuildTwin made no twin root");
                SlimVariants.AddParts(entity, twin.gameObject);
                var controller = ComponentOf(entity, LightName);
                if (controller != null && lightToggle.GetValue(controller) != null)
                {
                    lightingScoped.SetValue(controller, false);
                    scopeLighting.Invoke(controller, null);
                }
                ++Made;
            }
            catch (Exception e)
            {
                Failed.Add(track);
                if (++Failures <= 5) Debug.LogError("[LoadSpeed] track signs: could not make the signs of " + entity.name + ": " + e);
            }
            finally { building = false; }
        }

        // The entity's component of the given type, found through the component cache like SlimVariants does.
        private static object ComponentOf(GameObject entity, string typeName)
        {
            var cache = entity.GetComponent(cacheType);
            if (cache == null) return null;
            foreach (var c in (System.Collections.IList)cacheComponents.GetValue(cache))
                if (c != null && c.GetType().FullName == typeName) return c;
            return null;
        }

        internal static void ClearScene()
        {
            Failed.Clear();
            building = false;
            TracksWaiting = Made = Failures = 0;
        }

        internal static string Summary() => installed
            ? $"trackSigns=lazy tracksWaiting={TracksWaiting} tracksMade={Made} trackFailures={Failures}"
            : "trackSigns=stock";
    }
}
