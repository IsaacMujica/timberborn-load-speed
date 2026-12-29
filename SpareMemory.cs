using UnityEngine;

namespace LoadSpeed
{
    // On a PC with much memory, use it for a faster load instead of giving it back. The PC's
    // total memory is read once, at game start, and decides by itself; no player has to choose. Every load also looks at the
    // memory that is free at that moment, so a large PC that is busy with other programs keeps the low memory way.
    // With spare memory: more new memory before a collection during a load (LoadCollections), and no give-back during or after
    // the load (UnityGiveBack, HeapGiveBack). The one collection at the end of the load stays, on the loading screen: without it
    // the garbage of the load would stop the game a moment after the town appears.
    internal static class SpareMemory
    {
        internal static bool Enabled = true;
        internal const long RoomyMB = 6144; // new memory before a collection, instead of LoadCollections.RoomyLimitMB
        private const long MinTotalMB = 40960; // 48 and 64 GB PCs. shortcut: 32 GB PCs keep the low memory way, include them once one was measured
        private const long MinForGameMB = 24576; // free memory plus what the game already uses, so the town being loaded doesn't switch it off
        private const long MinFreeMB = 12288;    // always left free, for the other programs
        private static long totalMB = -1; // -1: unknown (not Windows), counts as a small PC
        private static bool large;

        internal static void Install()
        {
            totalMB = LoadCollections.TotalMemoryMB();
            large = Enabled && totalMB >= MinTotalMB;
            Debug.Log($"[LoadSpeed] spare memory: totalMB={totalMB} minTotalMB={MinTotalMB} minForGameMB={MinForGameMB} minFreeMB={MinFreeMB} largePc={large}");
        }

        internal static bool Plenty() => Plenty(LoadCollections.FreeMemoryMB());

        // Also called from the background thread of LoadCollections: no Unity calls here.
        internal static bool Plenty(long freeMB) => large && freeMB >= MinFreeMB && freeMB + MemoryReading.WorkingSetMB() >= MinForGameMB;
    }
}
