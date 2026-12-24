using System;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine.Profiling;

namespace LoadSpeed
{
    // Memory readings for the passes that free memory. Working set and private bytes come from
    // K32GetProcessMemoryInfo on the pseudo handle -1 (PROCESS_MEMORY_COUNTERS_EX, x64 layout). Process.WorkingSet64
    // returns 0 under the game's Mono. A reading is -1 when the call fails. No garbage collection is run for a reading.
    internal static class MemoryReading
    {
        private const double MB = 1024.0 * 1024.0;

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx counters, uint size);

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            public uint Size, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        internal struct Snapshot
        {
            public double WorkingSetMB, PrivateMB, UnityMB, ReservedMB, MonoHeapMB, MonoUsedMB;
        }

        // Working set, private bytes, Unity's allocated and reserved memory, and Mono's heap at this moment. No collection is forced.
        internal static Snapshot Take()
        {
            var counters = ReadCounters(out var ok);
            return new Snapshot
            {
                WorkingSetMB = ok ? counters.WorkingSetSize.ToUInt64() / MB : -1,
                PrivateMB = ok ? counters.PrivateUsage.ToUInt64() / MB : -1,
                UnityMB = Profiler.GetTotalAllocatedMemoryLong() / MB,
                ReservedMB = Profiler.GetTotalReservedMemoryLong() / MB,
                MonoHeapMB = Profiler.GetMonoHeapSizeLong() / MB,
                MonoUsedMB = Profiler.GetMonoUsedSizeLong() / MB,
            };
        }

        internal static double WorkingSetMB()
        {
            var counters = ReadCounters(out var ok);
            return ok ? counters.WorkingSetSize.ToUInt64() / MB : -1;
        }

        private static ProcessMemoryCountersEx ReadCounters(out bool ok)
        {
            var counters = new ProcessMemoryCountersEx { Size = (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx)) };
            ok = K32GetProcessMemoryInfo(new IntPtr(-1), out counters, counters.Size);
            return counters;
        }

        // "workingSetMB=a->b privateMB=a->b unityMB=a->b reservedMB=a->b monoHeapMB=a->b monoUsedMB=a->b" for a pass that started with a and ended with b.
        internal static string Format(Snapshot before, Snapshot after) =>
            $"workingSetMB={F(before.WorkingSetMB)}->{F(after.WorkingSetMB)} privateMB={F(before.PrivateMB)}->{F(after.PrivateMB)} unityMB={F(before.UnityMB)}->{F(after.UnityMB)} "
            + $"reservedMB={F(before.ReservedMB)}->{F(after.ReservedMB)} monoHeapMB={F(before.MonoHeapMB)}->{F(after.MonoHeapMB)} monoUsedMB={F(before.MonoUsedMB)}->{F(after.MonoUsedMB)}";

        private static string F(double value) => value.ToString("F0", CultureInfo.InvariantCulture);
    }
}
