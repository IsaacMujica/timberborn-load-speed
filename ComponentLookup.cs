using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace LoadSpeed
{
    // TypeIndexMap keys its component lookups by System.Type with the default comparer. Type.GetHashCode
    // and Equals go through the runtime on every lookup. Every Type the game uses is a unique runtime object, so
    // reference comparison gives the same answers. The map is replaced once, right after it is made, while it is empty.
    internal static class ComponentLookup
    {
        internal static bool Enabled;
        internal static long Maps, Replaced, Left;
        private static FieldInfo typeIndex;

        private sealed class TypeIdentity : IEqualityComparer<Type>
        {
            public bool Equals(Type x, Type y) => ReferenceEquals(x, y);
            public int GetHashCode(Type obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static readonly TypeIdentity Identity = new TypeIdentity();

        internal static void Install(Harmony harmony)
        {
            var type = AccessTools.TypeByName("Timberborn.BaseComponentSystem.TypeIndexMap");
            if (type == null) throw new MissingMethodException("Timberborn.BaseComponentSystem.TypeIndexMap not found");
            var ctor = AccessTools.Constructor(type, Type.EmptyTypes);
            typeIndex = AccessTools.Field(type, "_typeIndex");
            if (ctor == null || typeIndex == null) throw new MissingMethodException("TypeIndexMap constructor or _typeIndex not found");
            if (typeIndex.FieldType != typeof(Dictionary<Type, object>))
                throw new MissingFieldException("TypeIndexMap._typeIndex has type " + typeIndex.FieldType);
            var blocked = PatchOwners.Others(ctor);
            if (blocked != null) throw new InvalidOperationException("TypeIndexMap constructor patched by " + blocked);
            harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(ComponentLookup), nameof(CtorPostfix)));
        }

        // Only an empty index is replaced; one that already holds entries is left as the game made it.
        private static void CtorPostfix(object __instance)
        {
            if (!Enabled) return;
            Maps++;
            var current = typeIndex.GetValue(__instance) as ICollection;
            if (current == null || current.Count != 0) { Left++; return; }
            typeIndex.SetValue(__instance, new Dictionary<Type, object>(Identity));
            Replaced++;
        }

        internal static string Summary() =>
            "maps " + Maps + ", replaced " + Replaced + (Left > 0 ? ", left as made " + Left : "");
    }
}
