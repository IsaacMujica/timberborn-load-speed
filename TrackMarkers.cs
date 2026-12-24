using System;
using System.Linq.Expressions;
using HarmonyLib;
using Timberborn.BaseComponentSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (train track markers, mod ChooChoo). TrackSectionMeshShower.TryCollect copies the marker meshes
    // of a track section when the section overlay is first shown; until then the copies only take memory. While the
    // overlay is hidden and the section has no draws yet, the markers are only hidden here (same walk as CollectMarkers:
    // "Unfinished" is skipped, a "Marker" with a mesh is switched off, children are always walked) and the original is
    // skipped. _collected stays false, so TryCollect runs on its own once the overlay is visible.
    internal static class TrackMarkers
    {
        internal static bool Enabled = true;
        internal static long Skipped, Hidden;
        private const string ShowerName = "ChooChoo.TrackSystem.TrackSectionMeshShower";
        private static string state = "stock";
        private static bool installed;
        // Built once at install from the ChooChoo types; the calls made per update are compiled delegates, not reflection.
        private static Func<object, object> visibilityOf;
        private static Func<object, bool> isVisible, noDraws;
        private static Func<object, Transform> rootOf;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var shower = Types.ByName(ShowerName);
            if (shower == null)
            {
                state = "absent";
                Debug.Log("[LoadSpeed] track markers: ChooChoo not installed");
                return;
            }
            // Every member is resolved before the first patch, so a changed game leaves the sections stock.
            var tryCollect = Need(AccessTools.Method(shower, "TryCollect", Type.EmptyTypes), "TrackSectionMeshShower.TryCollect");
            var visField = Need(AccessTools.Field(shower, "_visibility"), "_visibility");
            var throughField = Need(AccessTools.Field(shower, "_throughDraws"), "_throughDraws");
            var stubField = Need(AccessTools.Field(shower, "_stubDraws"), "_stubDraws");
            var visibleProp = Need(AccessTools.Property(visField.FieldType, "Visible"), "TrackSectionOverlayVisibility.Visible");
            if (visibleProp.PropertyType != typeof(bool)) throw new MissingMemberException("Visible is not bool");
            var throughCount = Need(AccessTools.Property(throughField.FieldType, "Count"), "_throughDraws.Count");
            var stubCount = Need(AccessTools.Property(stubField.FieldType, "Count"), "_stubDraws.Count");
            var transform = Need(AccessTools.Property(typeof(BaseComponent), "Transform"), "BaseComponent.Transform");

            var self = Expression.Parameter(typeof(object), "section");
            var asShower = Expression.Convert(self, shower);
            var vis = Expression.Parameter(typeof(object), "visibility");
            visibilityOf = Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.Field(asShower, visField), typeof(object)), self).Compile();
            isVisible = Expression.Lambda<Func<object, bool>>(Expression.Property(Expression.Convert(vis, visField.FieldType), visibleProp), vis).Compile();
            noDraws = Expression.Lambda<Func<object, bool>>(Expression.AndAlso(
                Expression.Equal(Expression.Property(Expression.Field(asShower, throughField), throughCount), Expression.Constant(0)),
                Expression.Equal(Expression.Property(Expression.Field(asShower, stubField), stubCount), Expression.Constant(0))), self).Compile();
            rootOf = Expression.Lambda<Func<object, Transform>>(Expression.Property(Expression.Convert(self, typeof(BaseComponent)), transform), self).Compile();

            harmony.Patch(tryCollect, prefix: new HarmonyMethod(typeof(TrackMarkers), nameof(BeforeTryCollect)));
            installed = true;
            state = "on";
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        // Returns false to skip TryCollect: the section is hidden and has no draws yet.
        private static bool BeforeTryCollect(object __instance)
        {
            var visibility = visibilityOf(__instance);
            if (visibility == null || isVisible(visibility) || !noDraws(__instance)) return true;
            HideMarkers(rootOf(__instance));
            ++Skipped;
            return false;
        }

        private static void HideMarkers(Transform t)
        {
            var name = t.name;
            if (name.IndexOf("Unfinished", StringComparison.OrdinalIgnoreCase) >= 0) return;
            if (name.IndexOf("Marker", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var filter = t.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null) { t.gameObject.SetActive(false); ++Hidden; }
            }
            for (var i = 0; i < t.childCount; i++) HideMarkers(t.GetChild(i));
        }

        internal static void ClearScene()
        {
            Skipped = Hidden = 0;
        }

        internal static string Summary() => installed
            ? $"trackMarkers=on skipped={Skipped} markersHidden={Hidden}"
            : "trackMarkers=" + state;
    }
}
