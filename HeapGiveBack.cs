using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace LoadSpeed
{
    // Memory work (heap). Mono keeps the memory a load needed and never returns the empty part to Windows. Once
    // per load, after the load and its background work, this fills the empty space with its own arrays, gives the whole
    // 4 KB pages inside them back with DiscardVirtualMemory and drops the arrays. Nothing reads those pages again: they
    // belong to arrays that are dead after the pass. Working set falls; the heap's reported size does not.
    // The time limit of the pass starts after its one collection, so a slow collection does not leave the pass empty.
    // 0.17.8: when the time limit ends the pass early, it goes on in short slices, one per frame, and keeps its arrays until
    // the end, so the same empty space is not taken twice. After a reload about 3.9 GB of empty heap was left before.
    // The arrays are dead after the pass and the next normal collection takes them: no second collection is forced.
    internal static class HeapGiveBack
    {
        internal static bool Enabled = true;
        internal static long GivenBytes, Arrays, Errors;
        internal static double CollectMs, PassMs, WorkingSetBeforeMB, WorkingSetAfterMB, HeapGrowthMB;
        // stock (not installed), unsupported (not Windows or no DiscardVirtualMemory), on
        private static string state = "stock";
        private static bool installed, pending;
        private static float loadEnd;
        private const long MaxBytes = 8L << 30;
        private const double SliceMs = 100, MaxSlicesMs = 30000;
        private const double MaxPassMs = 8000, MaxWaitSeconds = 20, MB = 1024.0 * 1024.0;
        private static readonly int[] Sizes = { 16 << 20, 4 << 20, 1 << 20, 256 << 10, 64 << 10, 16 << 10, 8 << 10 };
        // Per size, in Sizes order: arrays made and the time spent on that size (where the pass time goes).
        private static readonly long[] SizeArrays = new long[7];
        private static readonly double[] SizeMs = new double[7];
        private static bool discardErrorLogged;
        private static List<byte[]> held; // set while a pass runs or goes on in slices
        private static int size;          // index in Sizes the pass has reached
        private static double sliceMs;    // time spent in slices
        private static bool skipped;      // spare memory: only the collection ran
        private static long heapBefore;

        // True from the load's end until the pass has run; UnityGiveBack waits for it.
        internal static bool Pending => pending || held != null;

        // True while the pass goes on in slices, one per frame.
        internal static bool InSlices => held != null;

        // Test mode (EmptyOldCity): runs this give-back once more, on the next Tick.
        internal static void Rearm() { if (installed) { pending = true; loadEnd = Time.realtimeSinceStartup; } }

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var reason = PageDiscard.Unsupported();
            if (reason != null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] heap give-back: " + reason + ", not installed");
                return;
            }
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            // Last: the load's own finalizers run first, so this pass starts after the data is all in place.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(HeapGiveBack), nameof(EndLoad)) { priority = Priority.Last });
            installed = true;
            state = "on";
        }

        // Runs after a load that succeeded; an exception from the load is returned unchanged.
        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) { pending = true; loadEnd = Time.realtimeSinceStartup; }
            return __exception;
        }

        // Called every frame from GraphCheck. Waits for the background batches of the other fixes, at most 20 s after the load.
        internal static void Tick()
        {
            if (held != null) { Slice(); return; }
            if (!pending) return;
            if ((BlueprintText.Busy || MeshCopies.Busy || OutlandLists.Busy || BundleModels.Busy) &&Time.realtimeSinceStartup - loadEnd < MaxWaitSeconds) return;
            pending = false;
            Run();
        }

        private static void Run()
        {
            held = new List<byte[]>(200000);
            size = 0;
            sliceMs = 0;
            WorkingSetBeforeMB = WorkingSetMB();
            FreeOldCity.Drain(FreeOldCity.Collect); // the old UI's pending step, so the collection below can take the old world
            var collectStart = System.Diagnostics.Stopwatch.GetTimestamp();
            LoadCollections.BeforeCollect();
            try
            {
                if (ReloadCollect.Enabled && OldCityLists.Recorded) ReloadCollect.Twice(); // a reload: old objects behind finalizers are free only at the second one
                else { GC.Collect(); GC.WaitForPendingFinalizers(); }
            }
            finally { LoadCollections.Release("clean-up"); }
            CollectMs = Spent(collectStart);
            OldCityLists.Report();
            if (!EmptyOldCity.OnFile) EmptyOldCity.Run(); // test mode runs it from EmptyOldCity.Tick instead
            skipped = SpareMemory.Plenty();
            if (skipped) { heapBefore = Profiler.GetMonoHeapSizeLong(); Finish(); return; }
            // The pass time limit starts here, after the collection.
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            heapBefore = Profiler.GetMonoHeapSizeLong();
            var done = Fill(MaxPassMs);
            PassMs = Spent(start);
            if (done) Finish();
        }

        // One slice per frame. Ends when no empty space is left, or at the slices' own time limit.
        private static void Slice()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var done = Fill(SliceMs);
            sliceMs += Spent(start);
            if (done || sliceMs > MaxSlicesMs) Finish();
        }

        private static void Finish()
        {
            held = null;
            WorkingSetAfterMB = WorkingSetMB();
            HeapGrowthMB = (Profiler.GetMonoHeapSizeLong() - heapBefore) / MB;
            Debug.Log("[LoadSpeed] saved: " + Summary());
        }

        // Fills empty heap space for at most limitMs, from the size reached so far. True when nothing is left to do.
        private static bool Fill(double limitMs)
        {
            var mode = GarbageCollector.GCMode;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var heapStart = Profiler.GetMonoHeapSizeLong();
            try
            {
                GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                for (; size < Sizes.Length; size++)
                {
                    var sizeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    while (true)
                    {
                        if (GivenBytes >= MaxBytes) return true;
                        if (Spent(start) > limitMs) { SizeMs[size] += Spent(sizeStart); return false; }
                        var array = new byte[Sizes[size] - 64];
                        held.Add(array);
                        ++Arrays;
                        ++SizeArrays[size];
                        GiveBack(array);
                        var heap = Profiler.GetMonoHeapSizeLong();
                        if (heap > heapStart) { heapStart = heap; break; } // no free space of this size is left
                    }
                    SizeMs[size] += Spent(sizeStart);
                }
                return true;
            }
            catch (Exception e) // any error ends the pass, so it is not repeated every frame
            {
                state = "unsupported";
                Debug.LogError("[LoadSpeed] heap give-back stopped, memory unchanged: " + e);
                return true;
            }
            finally
            {
                GarbageCollector.GCMode = mode;
            }
        }

        // Only whole pages inside the array: the first page boundary at or after its start, up to the last one before its end.
        private static void GiveBack(byte[] array)
        {
            var handle = GCHandle.Alloc(array, GCHandleType.Pinned);
            try
            {
                var p = handle.AddrOfPinnedObject().ToInt64();
                var from = (p + 4095) & ~4095L;
                var to = (p + array.Length) & ~4095L;
                if (to <= from) return;
                var error = PageDiscard.Discard(from, to - from);
                if (error == 0) { GivenBytes += to - from; return; }
                ++Errors;
                if (!discardErrorLogged) { discardErrorLogged = true; Debug.LogWarning("[LoadSpeed] heap give-back: first discard failed, Win32 error " + error); }
            }
            finally { handle.Free(); }
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // Working set of this process, -1 when the call fails (MemoryReading).
        private static double WorkingSetMB() => MemoryReading.WorkingSetMB();

        internal static void ClearScene()
        {
            pending = false;
            held = null;
            sliceMs = 0;
            skipped = false;
            GivenBytes = Arrays = Errors = 0;
            CollectMs = PassMs = WorkingSetBeforeMB = WorkingSetAfterMB = HeapGrowthMB = 0;
            Array.Clear(SizeArrays, 0, SizeArrays.Length);
            Array.Clear(SizeMs, 0, SizeMs.Length);
        }

        // "16M:n/ms,4M:n/ms,..." in Sizes order.
        private static string SizesText()
        {
            var parts = new string[Sizes.Length];
            for (var s = 0; s < Sizes.Length; s++)
            {
                var label = Sizes[s] >= 1 << 20 ? (Sizes[s] >> 20) + "M" : (Sizes[s] >> 10) + "K";
                parts[s] = label + ":" + SizeArrays[s] + "/" + SizeMs[s].ToString("F0", CultureInfo.InvariantCulture);
            }
            return string.Join(",", parts);
        }

        internal static string Summary() => installed
            ? $"heapGiveBack={state} skipped={skipped} givenMB={(GivenBytes / MB).ToString("F0", CultureInfo.InvariantCulture)} arrays={Arrays} errors={Errors} sizes={SizesText()} collectMs={CollectMs.ToString("F0", CultureInfo.InvariantCulture)} passMs={PassMs.ToString("F0", CultureInfo.InvariantCulture)} sliceMs={sliceMs.ToString("F0", CultureInfo.InvariantCulture)} workingSetMB={WorkingSetBeforeMB.ToString("F0", CultureInfo.InvariantCulture)}->{WorkingSetAfterMB.ToString("F0", CultureInfo.InvariantCulture)} heapGrowthMB={HeapGrowthMB.ToString("F1", CultureInfo.InvariantCulture)}"
            : "heapGiveBack=" + state;
    }
}
