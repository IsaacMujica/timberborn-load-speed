using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace LoadSpeed
{
    // Memory work (Unity heap). Unity keeps about 1.9 GB of empty space in its own native heap after a load: blocks
    // it reserved and no longer uses stay in the working set. Once per load, when the texture, mesh and background passes
    // are done, this allocates blocks of several sizes from two sources, gives their inner whole 4 KB pages back with
    // DiscardVirtualMemory and frees the blocks again. Source "persistent" takes blocks from Unity's persistent allocator.
    // Source "mesh" takes the position buffers of meshes that are never uploaded or drawn; it is skipped ("copy") when
    // Unity hands out a copy of the buffer on each read. The first and last page of every block are never touched, so the
    // block edges stay valid. The contents of a discarded page are undefined: nobody may read them, and no block is written to.
    internal static class UnityGiveBack
    {
        internal static bool Enabled = true;
        internal static long GivenPersistent, GivenMesh, BlocksPersistent, BlocksMesh, Errors;
        internal static double PassMs, ReservedGrowthMB;
        // 0.17.14: the same give-back also runs during the load, from EarlyFree (after the early frees)
        internal static bool DuringLoad = true;
        internal static double DuringLoadMs;
        // stock (not installed), unsupported (not Windows or no DiscardVirtualMemory), on
        private static string state = "stock", meshSource = "off";
        private static bool installed, pending, passDone, skipped;
        private static float loadEnd;
        private static MemoryReading.Snapshot before, after;
        private const long MaxBytesPersistent = 6L << 30, MaxBytesMesh = 4L << 30, Page = 4096;
        private const double MaxPassMs = 1500, MaxWaitSeconds = 90, MB = 1024.0 * 1024.0;
        private static readonly long[] Sizes = { 16L << 20, 4L << 20, 1L << 20, 256L << 10, 64L << 10, 16L << 10 };

        // True from the load's end until the pass has run. TrimAfterLoad waits for it.
        internal static bool Pending => pending;

        // Test mode (EmptyOldCity): runs this give-back once more, on the next Tick.
        internal static void Rearm() { if (installed) { pending = true; loadEnd = Time.realtimeSinceStartup; } }

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var reason = PageDiscard.Unsupported();
            if (reason != null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] unity give-back: " + reason + ", not installed");
                return;
            }
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            // Last: the load's own finalizers run first, so this pass starts after the data is all in place.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(UnityGiveBack), nameof(EndLoad)) { priority = Priority.Last });
            installed = true;
            state = "on";
        }

        // Runs after a load that succeeded; an exception from the load is returned unchanged.
        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) { pending = true; loadEnd = Time.realtimeSinceStartup; }
            return __exception;
        }

        // Called every frame from GraphCheck, after HeapGiveBack. Waits for the texture, mesh, model and heap passes, at most 90 s after the load.
        internal static void Tick()
        {
            if (!pending) return;
            var waiting = TextureCopies.Busy || BundleTextures.Busy || BundleModels.Busy || FinalMeshes.Busy || HeapGiveBack.Pending;
            if (waiting && Time.realtimeSinceStartup - loadEnd < MaxWaitSeconds) return;
            pending = false;
            skipped = SpareMemory.Plenty();
            if (skipped) { Debug.Log("[LoadSpeed] saved: " + Summary()); return; }
            Run("saved: ");
        }

        // At most twice per load, called from EarlyFree during the load, before the load ends. pending is left alone: EndLoad sets it
        // after the load, so Tick still runs the normal pass. The counters are shared; the byte limits count each run on its own.
        internal static void RunDuringLoad(string moment)
        {
            if (!installed || state != "on" || !DuringLoad || SpareMemory.Plenty()) return;
            Run("unity give-back during the load (" + moment + "): ");
            DuringLoadMs += PassMs;
        }

        private static unsafe void Run(string log)
        {
            before = MemoryReading.Take();
            var reservedAtStart = Profiler.GetTotalReservedMemoryLong();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var pointers = new List<IntPtr>();
            var meshes = new List<Mesh>();
            var held = new List<Mesh.MeshDataArray>();
            try
            {
                Sweep(ref GivenPersistent, ref BlocksPersistent, MaxBytesPersistent, size => Malloc(size, pointers));
                meshSource = "on";
                try { Sweep(ref GivenMesh, ref BlocksMesh, MaxBytesMesh, size => MeshBlock(size, meshes, held)); }
                catch (Exception e)
                {
                    meshSource = "failed";
                    ++Errors;
                    Debug.LogError("[LoadSpeed] unity give-back mesh source stopped, memory left as it is: " + e);
                }
                ReservedGrowthMB = (Profiler.GetTotalReservedMemoryLong() - reservedAtStart) / MB;
            }
            catch (Exception e)
            {
                state = "unsupported";
                ++Errors;
                Debug.LogError("[LoadSpeed] unity give-back stopped, memory left as it is: " + e);
            }
            finally
            {
                // Held arrays first, so the mesh pages are released before the meshes; each step is guarded so one failure does not skip the rest.
                foreach (var data in held)
                {
                    try { data.Dispose(); }
                    catch (Exception e) { Debug.LogWarning("[LoadSpeed] unity give-back could not dispose mesh data: " + e.Message); }
                }
                foreach (var block in pointers) UnsafeUtility.Free((void*)block, Allocator.Persistent);
                foreach (var mesh in meshes)
                {
                    try { if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh); }
                    catch (Exception e) { Debug.LogWarning("[LoadSpeed] unity give-back could not destroy a mesh: " + e.Message); }
                }
                held.Clear();
                pointers.Clear();
                meshes.Clear();
            }
            PassMs = Spent(start);
            after = MemoryReading.Take();
            passDone = true;
            Debug.Log("[LoadSpeed] " + log + Summary());
        }

        // One source: blocks of each size, each one given back, until the reserved memory stops growing for that size.
        // Stops at the source's byte limit, its own time limit, or when no block can be made (block 0).
        private static void Sweep(ref long given, ref long blocks, long maxBytes, Func<long, long> make)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var givenAtStart = given; // the byte limit is for this run; given is the total of all runs
            foreach (var size in Sizes)
            {
                while (true)
                {
                    if (given - givenAtStart >= maxBytes || Spent(start) > MaxPassMs) return;
                    var reservedBefore = Profiler.GetTotalReservedMemoryLong();
                    var block = make(size);
                    if (block == 0) return;
                    ++blocks;
                    given += GiveBack(block, size);
                    if (Profiler.GetTotalReservedMemoryLong() > reservedBefore) break; // no free space of this size is left
                }
            }
        }

        private static unsafe long Malloc(long size, List<IntPtr> pointers)
        {
            var block = (long)UnsafeUtility.Malloc(size, 16, Allocator.Persistent);
            if (block != 0) pointers.Add((IntPtr)block);
            return block;
        }

        // A mesh with a position buffer of the size. Never uploaded or drawn; its memory is only reached through AcquireReadOnlyMeshData.
        // Returns 0 (source stops) when the data is a copy on each read, so nothing is discarded.
        // Both arrays stay alive while the addresses are compared: two live copies cannot share an address. The second is disposed;
        // the first is kept in held, so its pages stay ours until the end of the pass.
        private static long MeshBlock(long size, List<Mesh> meshes, List<Mesh.MeshDataArray> held)
        {
            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            meshes.Add(mesh);
            mesh.SetVertexBufferParams((int)(size / 16), new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 4));
            var first = Mesh.AcquireReadOnlyMeshData(mesh);
            var second = default(Mesh.MeshDataArray);
            var secondTaken = false;
            var kept = false;
            try
            {
                second = Mesh.AcquireReadOnlyMeshData(mesh);
                secondTaken = true;
                var a = Pointer(first, size);
                var b = Pointer(second, size);
                if (a == 0 || b == 0) { meshSource = "failed"; return 0; }
                // Two different addresses: Unity copies the buffer on each read, so its pages are not the mesh's and nothing is discarded.
                if (a != b) { meshSource = "copy"; return 0; }
                held.Add(first);
                kept = true;
                return a;
            }
            finally
            {
                if (secondTaken) second.Dispose();
                if (!kept) first.Dispose();
            }
        }

        // The address of the vertex data, or 0 when its length is not the size asked for.
        private static unsafe long Pointer(Mesh.MeshDataArray data, long size)
        {
            var vertices = data[0].GetVertexData<byte>();
            if (vertices.Length != size) return 0;
            return (long)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(vertices);
        }

        // The whole pages inside the block, leaving its first and last page alone. Returns the bytes given back.
        private static long GiveBack(long block, long size)
        {
            var from = (block + Page + Page - 1) & ~(Page - 1);
            var to = (block + size - Page) & ~(Page - 1);
            if (to <= from) return 0;
            if (PageDiscard.Discard(from, to - from) == 0) return to - from;
            ++Errors;
            return 0;
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        internal static void ClearScene()
        {
            pending = false;
            passDone = false;
            skipped = false;
            GivenPersistent = GivenMesh = BlocksPersistent = BlocksMesh = Errors = 0;
            PassMs = ReservedGrowthMB = DuringLoadMs = 0;
            meshSource = "off";
        }

        internal static string Summary() => installed
            ? $"unityGiveBack={state} skipped={skipped} givenMB={((GivenPersistent + GivenMesh) / MB).ToString("F0", CultureInfo.InvariantCulture)} givenPersistentMB={(GivenPersistent / MB).ToString("F0", CultureInfo.InvariantCulture)} givenMeshMB={(GivenMesh / MB).ToString("F0", CultureInfo.InvariantCulture)} blocksPersistent={BlocksPersistent} blocksMesh={BlocksMesh} meshSource={meshSource} errors={Errors} passMs={PassMs.ToString("F0", CultureInfo.InvariantCulture)} duringLoadMs={DuringLoadMs.ToString("F0", CultureInfo.InvariantCulture)} reservedGrowthMB={ReservedGrowthMB.ToString("F1", CultureInfo.InvariantCulture)} {(passDone ? MemoryReading.Format(before, after) : "pass=none")}"
            : "unityGiveBack=" + state;
    }
}
