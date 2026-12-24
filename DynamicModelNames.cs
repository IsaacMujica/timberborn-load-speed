using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Bobingabout's keyword dynamic models (BobingaboutDynamicModelVariation keyword constructors) list every
    // child of the building, then for each option keep the children whose name contains the option's model name. Each
    // option reads every child's name again from Unity (2.9 s on a very large test save: 3 colour options on ~40,000
    // levees and platforms). Inside one constructor the names do not change, so each child's name is read once and
    // reused for the other options. The cache is emptied when each constructor starts.
    internal static class DynamicModelNames
    {
        internal static bool Enabled = true;
        internal static long Reads, Hits;
        private static readonly Dictionary<object, string> Names = new Dictionary<object, string>(new ByReference());

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var variation = Types.ByName("Bobingabout.DynamicModel.BobingaboutDynamicModelVariation");
            if (variation == null) { Debug.Log("[LoadSpeed] Bobingabout dynamic models not installed; names stay stock"); return; }
            var getName = AccessTools.PropertyGetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
            var lambdas = variation.GetNestedTypes(BindingFlags.NonPublic)
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("<.ctor>", StringComparison.Ordinal) && PatchProcessor.ReadMethodBody(m).Any(i => Equals(i.Value, getName)))
                .ToList();
            if (lambdas.Count == 0) throw new MissingMethodException("Bobingabout keyword name filters not found");
            foreach (var ctor in variation.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                harmony.Patch(ctor, prefix: new HarmonyMethod(typeof(DynamicModelNames), nameof(ClearScene)));
            foreach (var m in lambdas) harmony.Patch(m, transpiler: new HarmonyMethod(typeof(DynamicModelNames), nameof(Transpiler)));
        }

        internal static string Summary() => $"dynamicNameReads={Reads} dynamicNameHits={Hits}";

        // Called before each model is built (stock behaviour of this cache) and when a scene is left: the keys are the previous world's model objects. A name read again costs only its first read.
        internal static void ClearScene() => Names.Clear();

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var getName = AccessTools.PropertyGetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
            var cached = AccessTools.Method(typeof(DynamicModelNames), nameof(Name));
            foreach (var i in code) { if (i.Calls(getName)) { i.opcode = System.Reflection.Emit.OpCodes.Call; i.operand = cached; } yield return i; }
        }

        internal static string Name(UnityEngine.Object o)
        {
            if (o is null) return o.name; // same exception as the original call
            if (Names.TryGetValue(o, out var name)) { ++Hits; return name; }
            ++Reads;
            return Names[o] = o.name;
        }

        private sealed class ByReference : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
