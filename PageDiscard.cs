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
        internal static uint Discard(long address, long bytes) => DiscardVirtualMemory((IntPtr)address, (UIntPtr)(ulong)bytes);
    }
}
