using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace LoadSpeed
{
    // Shared helper for HeapGiveBack and UnityGiveBack: DiscardVirtualMemory on whole pages that the caller owns.
    // The contents of a discarded page are undefined afterwards, so nobody reads them.
    internal static class PageDiscard
    {
        [DllImport("kernel32")] private static extern uint DiscardVirtualMemory(IntPtr address, UIntPtr size);

        // Null when DiscardVirtualMemory can be used here, otherwise the reason it cannot.
        internal static string Unsupported()
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer && Application.platform != RuntimePlatform.WindowsEditor) return "not Windows";
            // A call with no range does nothing; it shows whether the import exists before any load depends on it.
            try { DiscardVirtualMemory(IntPtr.Zero, UIntPtr.Zero); return null; }
            catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException) { return "DiscardVirtualMemory missing"; }
        }

        // Zero on success. The range must be whole pages inside memory the caller owns.
        // Windows refuses a range that crosses two of its own reservations (error 87). Mono joins neighbouring ones, so an
        // array can lie across the border: then each side is discarded on its own.
        internal static uint Discard(long address, long bytes)
        {
            var error = DiscardVirtualMemory((IntPtr)address, (UIntPtr)(ulong)bytes);
            if (error != InvalidParameter) return error;
            for (long from = address, end = address + bytes; from < end;)
            {
                if (VirtualQuery((IntPtr)from, out var region, (UIntPtr)(ulong)Marshal.SizeOf<Region>()) == UIntPtr.Zero) return error;
                var to = Math.Min(end, region.BaseAddress.ToInt64() + region.RegionSize.ToInt64());
                if (to <= from || (from == address && to == end)) return error; // one reservation: the refusal has another reason
                var part = DiscardVirtualMemory((IntPtr)from, (UIntPtr)(ulong)(to - from));
                if (part != 0) return part;
                from = to;
            }
            return 0;
        }

        private const uint InvalidParameter = 87;

        [DllImport("kernel32")] private static extern UIntPtr VirtualQuery(IntPtr address, out Region region, UIntPtr size);

        // MEMORY_BASIC_INFORMATION, 64-bit.
        [StructLayout(LayoutKind.Sequential)]
        private struct Region
        {
            internal IntPtr BaseAddress, AllocationBase;
            internal uint AllocationProtect, PartitionId;
            internal IntPtr RegionSize;
            internal uint State, Protect, Type, Padding;
        }
    }
}
