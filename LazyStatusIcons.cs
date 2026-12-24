using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Every building gets four objects for its floating status icon (about 296,000 objects in a very large test city), and fewer
    // than 1 in 100 buildings shows one. Here a building's icon is made the first time it has a status to show. Until then
    // its fields point at one shared, hidden icon, because the game (PostLoadEntity) and other mods (TimberPhysics'
    // StatusIconFixer) read them without a null check. Beavers, bots and other mods' own icons stay stock.
    internal static class LazyStatusIcons
    {
        internal static bool Enabled = true;
        internal static long Made;
        internal static int Failures;

        private sealed class Waiting
        {
            public object Offsetter;
            public Transform Parent;
            public float Radius;
            public Vector3? LocalPosition; // last SetIconLocalPosition
            public bool? RootShown;        // last ToggleRoot
        }

        private static readonly Dictionary<object, Waiting> Icons = new Dictionary<object, Waiting>(SlimVariants.ByReference.Instance);
        private static long deferred;
        private static object building; // the BuildingStatusIconOffsetter that is asking for its icon
        private static GameObject stash, sharedIcon;
        private static Transform sharedRoot, sharedCollider;
        private static MeshRenderer sharedRenderer;
        private static MethodInfo initializeIcon, setLocalPosition, toggleRoot, setRoot, gridToWorld;
        private static PropertyInfo root, position;
        private static FieldInfo statusIcon, colliderTransform, iconRenderer, radius, initialized;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var cycler = Need(Types.ByName("Timberborn.StatusSystem.StatusIconCycler"), "StatusIconCycler");
            var offsetter = Need(Types.ByName("Timberborn.BuildingStatuses.BuildingStatusIconOffsetter"), "BuildingStatusIconOffsetter");
            initializeIcon = Need(AccessTools.Method(cycler, "InitializeIcon", new[] { typeof(Transform), typeof(float) }), "InitializeIcon");
            setLocalPosition = Need(AccessTools.Method(cycler, "SetIconLocalPosition", new[] { typeof(Vector3) }), "SetIconLocalPosition");
            toggleRoot = Need(AccessTools.Method(cycler, "ToggleRoot", new[] { typeof(bool) }), "ToggleRoot");
            root = Need(AccessTools.Property(cycler, "Root"), "Root");
            setRoot = Need(root.GetSetMethod(true), "set_Root");
            statusIcon = Need(AccessTools.Field(cycler, "_statusIcon"), "_statusIcon");
            colliderTransform = Need(AccessTools.Field(cycler, "_colliderTransform"), "_colliderTransform");
            iconRenderer = Need(AccessTools.Field(cycler, "_statusIconRenderer"), "_statusIconRenderer");
            radius = Need(AccessTools.Field(cycler, "_radius"), "_radius");
            position = Need(AccessTools.Property(offsetter, "Position"), "Position");
            initialized = Need(AccessTools.Field(offsetter, "_isInitialized"), "_isInitialized");
            gridToWorld = Need(AccessTools.Method(Types.ByName("Timberborn.Coordinates.CoordinateSystem"), "GridToWorld", new[] { typeof(Vector3) }), "GridToWorld");
            var show = Need(AccessTools.Method(cycler, "ShowIcon"), "ShowIcon");
            var delete = Need(AccessTools.Method(cycler, "DeleteEntity"), "DeleteEntity");
            var ask = Need(AccessTools.Method(offsetter, "PreInitializeEntity"), "PreInitializeEntity");
            // The patch that starts deferring goes last: without the others an icon would never be made.
            harmony.Patch(show, prefix: Hook(nameof(BeforeShow)));
            harmony.Patch(setLocalPosition, prefix: Hook(nameof(BeforeMove)));
            harmony.Patch(toggleRoot, prefix: Hook(nameof(BeforeToggle)));
            harmony.Patch(delete, prefix: Hook(nameof(BeforeDelete)));
            harmony.Patch(initializeIcon, prefix: Hook(nameof(BeforeInitialize)));
            harmony.Patch(ask, prefix: Hook(nameof(AskStart)), finalizer: Hook(nameof(AskEnd)));
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(LazyStatusIcons), name) { priority = Priority.First };

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        internal static void ClearScene()
        {
            Icons.Clear(); building = null; stash = sharedIcon = null; sharedRoot = sharedCollider = null; sharedRenderer = null;
            deferred = Made = 0; Failures = 0;
        }

        internal static string Summary() => Enabled ? $"statusIconsDeferred={deferred} statusIconsMade={Made} statusIconFailures={Failures}" : "statusIcons=stock";

        private static void AskStart(object __instance) => building = __instance;
        private static void AskEnd() => building = null;

        private static bool BeforeInitialize(object __instance, Transform __0, float __1)
        {
            if (building == null) return true;
            try
            {
                if (sharedRoot == null)
                {
                    // The first building's icon is made in full by the game, and copied as the shared one.
                    var asking = building;
                    building = null;
                    try { initializeIcon.Invoke(__instance, new object[] { __0, __1 }); }
                    finally { building = asking; }
                    stash = new GameObject("LoadSpeed status icon");
                    stash.SetActive(false);
                    var copy = UnityEngine.Object.Instantiate((GameObject)root.GetValue(__instance), stash.transform).transform;
                    sharedIcon = copy.GetChild(0).gameObject;
                    sharedCollider = copy.GetChild(1);
                    sharedRenderer = sharedIcon.GetComponentInChildren<MeshRenderer>(true);
                    sharedRoot = copy;
                    return false;
                }
                Icons[__instance] = new Waiting { Offsetter = building, Parent = __0, Radius = __1 };
                setRoot.Invoke(__instance, new object[] { sharedRoot.gameObject });
                statusIcon.SetValue(__instance, sharedIcon);
                colliderTransform.SetValue(__instance, sharedCollider);
                iconRenderer.SetValue(__instance, sharedRenderer);
                radius.SetValue(__instance, __1);
                ++deferred;
                return false;
            }
            catch (Exception e)
            {
                Icons.Remove(__instance);
                Fail(e);
                return true;
            }
        }

        private static void BeforeShow(object __instance)
        {
            if (!Icons.TryGetValue(__instance, out var icon)) return;
            Icons.Remove(__instance); // from here on every call below is the game's own
            try
            {
                initializeIcon.Invoke(__instance, new object[] { icon.Parent, icon.Radius });
                ++Made;
                // PostLoadEntity has already moved the root, but it moved the shared one.
                if ((bool)initialized.GetValue(icon.Offsetter))
                    ((GameObject)root.GetValue(__instance)).transform.position = (Vector3)gridToWorld.Invoke(null, new[] { position.GetValue(icon.Offsetter) });
                if (icon.LocalPosition.HasValue) setLocalPosition.Invoke(__instance, new object[] { icon.LocalPosition.Value });
                if (icon.RootShown.HasValue) toggleRoot.Invoke(__instance, new object[] { icon.RootShown.Value });
                // TimberPhysics turns the collider into a trigger once per building, when it is initialized.
                if (sharedCollider.GetComponent<Collider>() is Collider from && from != null && from.isTrigger && ((Transform)colliderTransform.GetValue(__instance)).GetComponent<Collider>() is Collider to && to != null) to.isTrigger = true;
            }
            catch (Exception e) { Fail(e); }
        }

        private static bool BeforeMove(object __instance, Vector3 __0)
        {
            if (!Icons.TryGetValue(__instance, out var icon)) return true;
            icon.LocalPosition = __0;
            return false;
        }

        private static bool BeforeToggle(object __instance, bool __0)
        {
            if (!Icons.TryGetValue(__instance, out var icon)) return true;
            icon.RootShown = __0;
            return false;
        }

        private static void BeforeDelete(object __instance) => Icons.Remove(__instance);

        private static void Fail(Exception e)
        {
            if (++Failures <= 5) Debug.LogError("[LoadSpeed] status icon made on first use failed: " + e);
        }
    }
}
