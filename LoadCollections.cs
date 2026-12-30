using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Scripting;

namespace LoadSpeed
{
    // On a large save the game's automatic collections stopped the game for 86 of 195 s of a load:
    // 53 collections of 1 to 6 s each, many only 2 s apart, because Mono collected again after little new memory.
    // The game's automatic collections are paused only while LoadAll runs. A background thread collects after
    // BudgetMB of growth, or half the heap or a quarter of the free memory (up to RoomyLimitMB) when that is more, sooner when the PC is low on memory. It stands aside when another mod already controls
    // collections (GCMode is not Enabled when the load starts).
    // 0.17.15: Manual does not stop every automatic collection. When Mono needs a larger heap it also collects after more than
    // 500 new objects with finalizers, without looking at the Manual flag. Only Disabled stops that, but then GC.Collect does
    // nothing either, so the background thread goes to Manual for its own collection and back.
    internal static class LoadCollections
    {
        internal static bool Enabled = true;
        internal static bool Strict = true;
        private const int ModeDisabled = 0, ModeEnabled = 1, ModeManual = 2; // same numbers as GarbageCollector.Mode
        private const long StrictFreeMB = 1024; // below this Mono may collect by itself again instead of running out of memory

        [DllImport("mono-2.0-bdwgc", EntryPoint = "mono_unity_gc_set_mode")]
        private static extern void SetMode(int mode);

        [DllImport("mono-2.0-bdwgc", EntryPoint = "mono_unity_gc_is_disabled")]
        private static extern int IsDisabled();

        internal static int BudgetMB = 1024;
        internal static int Collections;
        internal static double PauseMs, LongestMs;
        // stock (not installed), on, other (another mod controls collections for this load)
        private static string state = "stock";
        private static string modeAtEnd = "-"; // anything but Manual (Disabled when strict): another mod changed the control during the load
        private static Run active;
        private static Thread worker;
        private static volatile string watchError;
        internal static bool ToTheEnd = true;
        private static int heldFrame, heldCount; // the frame when LoadAll ended (-1: not held on), and the collection count before the finalizers
        // From the first finalizer of LoadAll on the background thread collects only when the PC is low on memory: the planned
        // collection is at most a few seconds away (0.24.0 on a 32 GB PC still did both, 2026-12-29).
        private static volatile bool nearEnd;
        private static string endedAt = "-"; // load end, clean-up (what ToTheEnd is for), next frame, other
        internal static long LowMemoryLimit = 256L << 20; // test flag -loadSpeedLowMB=
        internal static long PretendRoomMB; // test flag -loadSpeedPretendRoomMB=: acts as if the game had only this much memory, 0 = off
        private const long LowMemoryFreeMB = 3072;
        internal static long RoomyLimitMB = 2048; // a quarter of the free memory may be used before a collection, up to this. 4096 before 0.17.16: with strict mode that much garbage really piles up, and the peak rose from 17.2 to 18.6 GB

        private sealed class Run { public volatile bool Stop; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var loadAll = AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll")
                ?? throw new MissingMethodException("SingletonLifecycleService.LoadAll");
            // Prefix Last: another mod's collection control has started before this one.
            // Finalizer after every other one, and then held on until the collection of HeapGiveBack in the same frame: a collection
            // that was due at the end of LoadAll ran inside this mod's own last steps, and HeapGiveBack collected again a moment
            // later (4 of 25 big loads, 3.5 to 7.8 s each, measured 2026-12-29). Only ending later would just move it, because
            // Mono collects at the first new object once the mode is Enabled. -2 is below Priority.Last; -1 means "not set" to Harmony.
            harmony.Patch(loadAll,
                prefix: new HarmonyMethod(typeof(LoadCollections), nameof(LoadAllPrefix)) { priority = Priority.Last },
                finalizer: new HarmonyMethod(typeof(LoadCollections), nameof(LoadAllFinalizer)) { priority = ToTheEnd ? -2 : Priority.First });
            if (ToTheEnd) harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(LoadCollections), nameof(LoadAllNearEnd)) { priority = Priority.First });
            if (Strict)
                try { IsDisabled(); }
                catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException)
                {
                    Strict = false;
                    Debug.Log("[LoadSpeed] load collections: strict mode is not available on this system");
                }
            state = "on";
        }

        private static void LoadAllPrefix()
        {
            try
            {
                if (active != null) End("other");
                heldFrame = -1;
                nearEnd = false;
                state = "on";
                if (GarbageCollector.GCMode != GarbageCollector.Mode.Enabled) { state = "other"; return; }
                GarbageCollector.GCMode = Strict ? GarbageCollector.Mode.Disabled : GarbageCollector.Mode.Manual;
                Collections = 0;
                PauseMs = LongestMs = 0;
                watchError = null;
                var next = new Run();
                active = next;
                worker = new Thread(() => Watch(next)) { Name = "LoadSpeed collections", IsBackground = true, Priority = System.Threading.ThreadPriority.AboveNormal };
                worker.Start();
            }
            catch (Exception e)
            {
                End("other");
                Debug.LogWarning("[LoadSpeed] load collections not started, stock collections kept: " + e.Message);
            }
        }

        // Background thread: no Unity calls here (no Debug.Log, GarbageCollector or Profiler).
        private static void Watch(Run run)
        {
            try
            {
                var budget = BudgetMB * 1024L * 1024L;
                var floor = GC.GetTotalMemory(false);
                var freeMB = -1L;
                for (var round = 0; !run.Stop; round++)
                {
                    Thread.Sleep(10);
                    if (round % 20 == 0) { freeMB = FreeMemoryMB(); Hold(run, freeMB); }
                    // A collection's cost grows with the heap, so the limit does too: with two cities in memory 1 GB alone was too often.
                    var limit = freeMB >= 0 && freeMB < LowMemoryFreeMB ? Math.Max(LowMemoryLimit, floor / 8) : Math.Max(Math.Max(budget, floor / 2), Math.Min(freeMB >> 2, SpareMemory.Plenty(freeMB) ? Math.Max(SpareMemory.RoomyMB, RoomyLimitMB) : RoomyLimitMB) << 20);
                    if (nearEnd && !(freeMB >= 0 && freeMB < LowMemoryFreeMB)) continue;
                    var used = GC.GetTotalMemory(false);
                    if (used < floor) floor = used;
                    if (used - floor < limit) continue;
                    if (run.Stop) break;
                    var start = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (!Switch(run, ModeManual)) break;
                    GC.Collect();
                    Hold(run, freeMB);
                    var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    ++Collections;
                    PauseMs += ms;
                    if (ms > LongestMs) LongestMs = ms;
                    floor = GC.GetTotalMemory(false);
                }
            }
            catch (Exception e)
            {
                Switch(run, ModeEnabled);
                watchError = e.Message;
            }
        }

        // Keeps Mono's own collections off.
        private static void Hold(Run run, long freeMB) => Switch(run, freeMB >= 0 && freeMB < StrictFreeMB ? ModeManual : ModeDisabled);

        // False once the load has ended: then the mode is not touched again, so collections can never stay off.
        // Always inside the lock: Mono counts its "disabled" calls, and two threads at once could leave the count wrong.
        private static bool Switch(Run run, int mode)
        {
            lock (run)
            {
                if (run.Stop) return false;
                if (Strict) SetMode(mode);
                return true;
            }
        }

        // Free physical or page-file memory in MB, the smaller of the two; -1 when unknown (not Windows or the call fails).
        internal static long FreeMemoryMB()
        {
            try
            {
                var status = new MemoryStatusEx { dwLength = 64 };
                if (!GlobalMemoryStatusEx(ref status)) return -1;
                var free = (long)(Math.Min(status.ullAvailPhys, status.ullAvailPageFile) >> 20);
                return PretendRoomMB > 0 ? Math.Min(free, Math.Max(0, PretendRoomMB - (long)MemoryReading.WorkingSetMB())) : free;
            }
            catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException) { return -1; }
        }

        // Physical memory of the PC in MB; -1 when unknown. The test flag for a small PC lowers it too.
        internal static long TotalMemoryMB()
        {
            try
            {
                var status = new MemoryStatusEx { dwLength = 64 };
                if (!GlobalMemoryStatusEx(ref status)) return -1;
                var total = (long)(status.ullTotalPhys >> 20);
                return PretendRoomMB > 0 ? Math.Min(total, PretendRoomMB) : total;
            }
            catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException) { return -1; }
        }

        private static void LoadAllNearEnd()
        {
            nearEnd = true;
            heldCount = GC.CollectionCount(0);
        }

        // Runs after LoadAll; an exception from the load is returned unchanged.
        private static Exception LoadAllFinalizer(Exception __exception)
        {
            try
            {
                if (ToTheEnd && active != null && __exception == null && watchError == null && CleanBeforeShow.Waiting) heldFrame = Time.frameCount;
                else End("load end");
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] load collections end failed: " + e.Message); }
            return __exception;
        }

        internal static bool Held => active != null && heldFrame >= 0;

        // Right before the collection of HeapGiveBack: Manual, so that collection works and Mono starts none of its own.
        internal static void BeforeCollect()
        {
            var run = active;
            if (!Held) return;
            lock (run)
            {
                run.Stop = true;
                modeAtEnd = GarbageCollector.GCMode.ToString();
                GarbageCollector.GCMode = GarbageCollector.Mode.Manual;
                if (Strict) SetMode(ModeManual);
            }
        }

        internal static void Release(string where) { if (Held) End(where); }

        private static void End(string where)
        {
            var run = active;
            if (run == null) return;
            active = null;
            endedAt = where + (heldFrame >= 0 ? " sinceLoad=" + (GC.CollectionCount(0) - heldCount) : "");
            heldFrame = -1;
            lock (run)
            {
                if (!run.Stop) modeAtEnd = GarbageCollector.GCMode.ToString();
                run.Stop = true;
                if (Strict || GarbageCollector.GCMode == GarbageCollector.Mode.Manual) GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
                if (Strict) SetMode(ModeEnabled); // the background thread changes the mode without Unity knowing
            }
            worker?.Join(10000);
            var error = watchError;
            if (error != null) Debug.LogWarning("[LoadSpeed] load collections: stopped early: " + error);
            Debug.Log("[LoadSpeed] load collections: " + Summary());
        }

        // Called every frame from GraphCheck. A background thread that failed ends here, so normal collection comes back.
        internal static void Tick()
        {
            if (active != null && watchError != null) End("other");
            else if (Held && Time.frameCount > heldFrame) End("next frame"); // the clean-up did not run: never keep collections off in play
        }

        internal static string Summary() => Enabled
            ? $"loadCollections={state} strict={(Strict ? "on" : "off")} budgetMB={BudgetMB} roomyMB={RoomyLimitMB} lowMB={LowMemoryLimit >> 20} pretendRoomMB={PretendRoomMB} collections={Collections} pauseMs={PauseMs.ToString("F0", CultureInfo.InvariantCulture)} longestMs={LongestMs.ToString("F0", CultureInfo.InvariantCulture)} modeAtEnd={modeAtEnd} endedAt={endedAt}"
            : "loadCollections=off";
    }
}
