using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Harmony audit 2026-12-22: AccessTools.TypeByName scans every type of every loaded assembly on a miss (120-350 ms
    // each), and Load Speed asks for types from mods that may not be installed: about 1 s per game start. This asks each
    // assembly for the exact full name instead (nested types with '+') and caches the answer; cached misses are dropped
    // when another assembly loads. Switch "TypeCache" / -loadSpeedNoTypeCache uses AccessTools.TypeByName again;
    // -loadSpeedVerify compares both for every name and logs any difference.
    internal static class Types
    {
        internal static bool Enabled = true, Verify;
        internal static int Lookups, Misses, Mismatches;
        private static readonly Dictionary<string, Type> Cache = new Dictionary<string, Type>();
        private static readonly object Gate = new object();
        private static bool hooked;

        internal static Type ByName(string name)
        {
            if (!Enabled) return AccessTools.TypeByName(name);
            Type found;
            lock (Gate)
            {
                if (!hooked) { hooked = true; AppDomain.CurrentDomain.AssemblyLoad += (_, __) => { lock (Gate) { var misses = new List<string>(); foreach (var kv in Cache) if (kv.Value == null) misses.Add(kv.Key); foreach (var k in misses) Cache.Remove(k); } }; }
                ++Lookups;
                if (!Cache.TryGetValue(name, out found))
                {
                    found = null;
                    foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        try { found = a.GetType(name, false); } catch { } // unfinished dynamic assemblies can throw
                        if (found != null) break;
                    }
                    Cache[name] = found;
                    if (found == null) ++Misses;
                }
            }
            if (Verify)
            {
                var stock = AccessTools.TypeByName(name);
                if (stock != found) { ++Mismatches; Debug.LogWarning($"[LoadSpeed] type lookup differs for {name}: cached={found?.AssemblyQualifiedName ?? "null"} stock={stock?.AssemblyQualifiedName ?? "null"}"); }
            }
            return found;
        }

        internal static string Summary() => $"typeLookups={Lookups} typeMisses={Misses} typeMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";
    }
}
