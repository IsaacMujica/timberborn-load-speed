using System;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // A sprite made with a tight outline builds a mesh from the picture's outline even when the caller
    // does not want the fallback physics shape that goes with it. That outline work is the cost, and nothing is drawn
    // differently from a full rectangle: the transparent pixels stay transparent. Only the mesh type changes, and only
    // when the caller asked for no fallback physics shape.
    internal static class SpriteOutlines
    {
        internal static bool Enabled;
        internal static long Calls, Changed, Left;

        internal static void Install(Harmony harmony)
        {
            // The longest overload with a SpriteMeshType: the one that takes the secondary textures and the fallback flag.
            var create = AccessTools.Method(typeof(Sprite), "Create", new[]
            {
                typeof(Texture2D), typeof(Rect), typeof(Vector2), typeof(float), typeof(uint),
                typeof(SpriteMeshType), typeof(Vector4), typeof(bool), typeof(SecondarySpriteTexture[]),
            });
            if (create == null) throw new MissingMethodException("UnityEngine.Sprite.Create (9 parameters) not found");
            var blocked = PatchOwners.Others(create);
            if (blocked != null) throw new InvalidOperationException("Sprite.Create patched by " + blocked);
            harmony.Patch(create, prefix: new HarmonyMethod(typeof(SpriteOutlines), nameof(Prefix)));
        }

        // __5 is the mesh type and __7 is generateFallbackPhysicsShape of the overload installed above.
        private static void Prefix(ref SpriteMeshType __5, bool __7)
        {
            if (!Enabled) return;
            Calls++;
            if (__5 == SpriteMeshType.Tight && !__7)
            {
                __5 = SpriteMeshType.FullRect;
                Changed++;
            }
            else Left++;
        }

        internal static string Summary() =>
            "calls " + Calls + ", changed " + Changed + ", left alone " + Left;
    }
}
