using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Do not create what nobody is looking at. During a load, the joined shape a levee, wall or
    // cover will show (SlimVariants) is only noted down. It is made when its 16 x 16 part of the map comes into the
    // camera's view: everything in view before the first frame, later a limited time per frame, nearest part first. Once
    // made it stays. Pieces placed while playing are made at once. Only looks wait: the building itself is complete.
    internal static class ViewFill
    {
        internal static bool Enabled = true;
        internal static long Deferred, Made;
        internal static double LongestMs;
        private const int Size = 16;

        private sealed class Part { public Bounds Bounds; public readonly List<(GameObject entity, GameObject root)> Waiting = new List<(GameObject, GameObject)>(); }

        private static readonly Dictionary<(int, int), Part> Parts = new Dictionary<(int, int), Part>();
        private static readonly HashSet<GameObject> Roots = new HashSet<GameObject>();
        private static readonly List<((int, int) key, float distance)> InView = new List<((int, int), float)>();
        private static readonly Plane[] Planes = new Plane[6];
        private static bool loading;
        private static int fullSteps;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var loader = AccessTools.Method(Types.ByName("Timberborn.WorldPersistence.EntitiesLoader"), "LoadAndInitialize") ?? throw new System.MissingMethodException("LoadAndInitialize");
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll") ?? throw new System.MissingMethodException("LoadAll");
            // Last: MergeableDefer picks the shapes in its own LoadAll finalizer.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(ViewFill), nameof(EndLoad)) { priority = Priority.Last });
            harmony.Patch(loader, prefix: new HarmonyMethod(typeof(ViewFill), nameof(BeginLoad)));
        }

        private static void BeginLoad() => loading = true;

        internal static bool Defer(GameObject entity, GameObject root)
        {
            if (!loading) return false;
            if (!Roots.Add(root)) return true;
            var at = entity.transform.position;
            var key = (Mathf.FloorToInt(at.x / Size), Mathf.FloorToInt(at.z / Size));
            // A margin of 4 covers large pieces and shows them slightly before they enter the picture.
            var box = new Bounds(at, new Vector3(8, 8, 8));
            if (!Parts.TryGetValue(key, out var part)) Parts[key] = part = new Part { Bounds = box };
            else part.Bounds.Encapsulate(box);
            part.Waiting.Add((entity, root));
            ++Deferred;
            return true;
        }

        internal static bool IsWaiting(GameObject root) => Roots.Contains(root);

        // Everything in view is made at once, now and in the first frames, because the game may still place its camera.
        private static void EndLoad()
        {
            if (!loading) return;
            loading = false;
            fullSteps = 3;
            Step(double.MaxValue);
        }

        internal static void Tick()
        {
            // At least 4 ms, and at most a tenth of a slow frame, so a city at a few FPS still fills in quickly.
            if (loading || Parts.Count == 0) return;
            if (fullSteps > 0) { --fullSteps; Step(double.MaxValue); }
            else Step(Mathf.Max(4f, Time.unscaledDeltaTime * 100f));
        }

        private static void Step(double budgetMs)
        {
            var camera = Camera.main;
            if (camera == null) return;
            GeometryUtility.CalculateFrustumPlanes(camera, Planes);
            var eye = camera.transform.position;
            InView.Clear();
            foreach (var kv in Parts)
                if (GeometryUtility.TestPlanesAABB(Planes, kv.Value.Bounds)) InView.Add((kv.Key, kv.Value.Bounds.SqrDistance(eye)));
            if (InView.Count == 0) return;
            InView.Sort((a, b) => a.distance.CompareTo(b.distance));
            var start = Stopwatch.GetTimestamp();
            double Spent() => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            foreach (var (key, _) in InView)
            {
                var waiting = Parts[key].Waiting;
                while (waiting.Count > 0)
                {
                    var (entity, root) = waiting[waiting.Count - 1];
                    waiting.RemoveAt(waiting.Count - 1);
                    Roots.Remove(root);
                    if (SlimVariants.FillWaiting(entity, root)) ++Made;
                    if (Spent() > budgetMs) break;
                }
                if (waiting.Count == 0) Parts.Remove(key);
                if (Spent() > budgetMs) break;
            }
            if (budgetMs < double.MaxValue) LongestMs = System.Math.Max(LongestMs, Spent());
        }

        internal static void ClearScene() { Parts.Clear(); Roots.Clear(); InView.Clear(); loading = false; fullSteps = 0; Deferred = Made = 0; LongestMs = 0; }

        internal static string Summary() => Enabled ? $"viewDeferred={Deferred} viewMade={Made} viewParts={Parts.Count}" : "viewFill=stock";
    }
}
