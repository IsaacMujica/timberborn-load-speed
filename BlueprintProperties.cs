using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // The blueprint reader asks for the serialized properties of the same few types again for every
    // blueprint, and each answer is a fresh reflection scan. The answers do not change while the game runs, so the first
    // answer per type is kept. Three targets, each with its own cache. A target that another mod also patches stays stock.
    internal static class BlueprintProperties
    {
        internal static bool Enabled, Verify;
        internal static long Hits, Misses, Mismatches;
        private static int logged;

        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Serialized = new ConcurrentDictionary<Type, PropertyInfo[]>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Deserialized = new ConcurrentDictionary<Type, PropertyInfo[]>();
        private static readonly ConcurrentDictionary<Type, bool> Serializable = new ConcurrentDictionary<Type, bool>();

        internal static void Install(Harmony harmony)
        {
            var extensions = AccessTools.TypeByName("Timberborn.BlueprintSystem.SerializableTypeExtensions");
            var deserializer = AccessTools.TypeByName("Timberborn.BlueprintSystem.AdvancedDeserializer");
            if (extensions == null || deserializer == null) throw new MissingMethodException("blueprint system types not found");
            var getSerialized = AccessTools.Method(extensions, "GetSerializedProperties", new[] { typeof(Type) });
            var getDeserialized = AccessTools.Method(deserializer, "GetSerializedProperties", new[] { typeof(Type) });
            var isSerializable = AccessTools.Method(extensions, "IsSerializable", new[] { typeof(Type) });
            if (getSerialized == null || getDeserialized == null || isSerializable == null)
                throw new MissingMethodException("blueprint property methods not found");
            if (!typeof(IEnumerable<PropertyInfo>).IsAssignableFrom(getSerialized.ReturnType) ||
                !typeof(IEnumerable<PropertyInfo>).IsAssignableFrom(getDeserialized.ReturnType) ||
                isSerializable.ReturnType != typeof(bool))
                throw new MissingMethodException("blueprint property methods have other return types");
            var failures = new List<string>();
            Patch(harmony, getSerialized, nameof(SerializedPrefix), nameof(SerializedPostfix), failures);
            Patch(harmony, getDeserialized, nameof(DeserializedPrefix), nameof(DeserializedPostfix), failures);
            Patch(harmony, isSerializable, nameof(SerializablePrefix), nameof(SerializablePostfix), failures);
            // Targets that were patched stay patched; the failure is logged by Install.
            if (failures.Count > 0) throw new InvalidOperationException(string.Join("; ", failures));
        }

        private static void Patch(Harmony harmony, MethodInfo target, string prefix, string postfix, List<string> failures)
        {
            var others = PatchOwners.Others(target);
            if (others != null) { failures.Add(target.DeclaringType.Name + "." + target.Name + " patched by " + others); return; }
            harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(BlueprintProperties), prefix),
                postfix: new HarmonyMethod(typeof(BlueprintProperties), postfix));
        }

        private static bool SerializedPrefix(Type __0, ref IEnumerable<PropertyInfo> __result, out PropertyInfo[] __state) =>
            Take(Serialized, __0, ref __result, out __state);

        private static void SerializedPostfix(Type __0, ref IEnumerable<PropertyInfo> __result, PropertyInfo[] __state) =>
            Store(Serialized, __0, ref __result, __state);

        private static bool DeserializedPrefix(Type __0, ref IEnumerable<PropertyInfo> __result, out PropertyInfo[] __state) =>
            Take(Deserialized, __0, ref __result, out __state);

        private static void DeserializedPostfix(Type __0, ref IEnumerable<PropertyInfo> __result, PropertyInfo[] __state) =>
            Store(Deserialized, __0, ref __result, __state);

        // A hit answers at once. With Verify on, the original runs too and its answer is compared in the postfix.
        private static bool Take(ConcurrentDictionary<Type, PropertyInfo[]> cache, Type type, ref IEnumerable<PropertyInfo> result, out PropertyInfo[] state)
        {
            state = null;
            if (!Enabled || type == null) return true;
            if (!cache.TryGetValue(type, out var hit)) { Misses++; return true; }
            Hits++;
            state = hit;
            if (!Verify) { result = hit; return false; }
            return true;
        }

        private static void Store(ConcurrentDictionary<Type, PropertyInfo[]> cache, Type type, ref IEnumerable<PropertyInfo> result, PropertyInfo[] state)
        {
            if (!Enabled || type == null || result == null) return;
            if (state != null && !Verify) return; // answered from the cache; nothing to store
            var list = result.ToArray();
            if (state != null && !SameList(state, list))
            {
                Mismatches++;
                if (logged++ < 5) Debug.Log("[LoadSpeed] blueprint properties differ for " + type.FullName + ": cached " + state.Length + ", stock " + list.Length);
            }
            if (!cache.ContainsKey(type)) cache[type] = list;
            result = list;
        }

        private static bool SameList(PropertyInfo[] a, PropertyInfo[] b)
        {
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++) if (!ReferenceEquals(a[i], b[i])) return false;
            return true;
        }

        private static bool SerializablePrefix(Type __0, ref bool __result, out bool? __state)
        {
            __state = null;
            if (!Enabled || __0 == null) return true;
            if (!Serializable.TryGetValue(__0, out var hit)) { Misses++; return true; }
            Hits++;
            __state = hit;
            if (!Verify) { __result = hit; return false; }
            return true;
        }

        private static void SerializablePostfix(Type __0, ref bool __result, bool? __state)
        {
            if (!Enabled || __0 == null) return;
            if (__state == null) { Serializable.TryAdd(__0, __result); return; }
            if (Verify && __state.Value != __result)
            {
                Mismatches++;
                if (logged++ < 5) Debug.Log("[LoadSpeed] IsSerializable differs for " + __0.FullName);
            }
        }

        internal static string Summary() =>
            "hits " + Hits + ", misses " + Misses + ", mismatches " + Mismatches;
    }
}
