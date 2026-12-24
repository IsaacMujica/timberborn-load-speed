using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace LoadSpeed
{
    // Who else patches a method. A fix stays stock when another mod's transpiler or bool prefix could change what it replaces.
    internal static class PatchOwners
    {
        internal const string Self = "LocalAI.LoadSpeed";

        // The other owners of the method's patches, or null when only this mod (or nobody) patches it.
        internal static string Others(MethodBase method)
        {
            var info = Harmony.GetPatchInfo(method);
            if (info == null) return null;
            var others = info.Owners.Where(o => o != Self).ToList();
            return others.Count == 0 ? null : string.Join(",", others);
        }

        // A foreign transpiler, or a foreign prefix that returns bool (it can skip the original). Null when there is none.
        internal static string Blocking(MethodBase method)
        {
            var info = Harmony.GetPatchInfo(method);
            if (info == null) return null;
            var reasons = info.Transpilers.Where(p => p.owner != Self).Select(p => "transpiler by " + p.owner)
                .Concat(info.Prefixes.Where(p => p.owner != Self && p.PatchMethod.ReturnType == typeof(bool)).Select(p => "bool prefix by " + p.owner))
                .ToList();
            return reasons.Count == 0 ? null : string.Join("; ", reasons);
        }
    }
}
