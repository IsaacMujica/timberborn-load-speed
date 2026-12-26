using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // After a reload one leftover reference to any old object keeps the whole old city in memory, because
    // the old components point at each other. After the old city's GameObjects are destroyed, the reference fields of its
    // components are set to null, so a leftover reference holds only one small object. Only components whose Unity object
    // is already destroyed are touched, and only when a scene unloads, never when a building is removed in play.
    internal static class OldCityLinks
    {
        internal static bool Enabled = true;
        // stock (not installed), unsupported, on
        private static string state = "stock";
        private static int components, types, failures;
        private static double ms;
        // Component lists of objects destroyed by a scene unload; held only until the next LoadAll.
        private static readonly List<IEnumerable> lists = new List<IEnumerable>();
        private static readonly Dictionary<Type, Action<object>> Clearers = new Dictionary<Type, Action<object>>();
        private static Type baseComponentType;
        private static FieldInfo componentsField, componentCacheField;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var cache = Types.ByName("Timberborn.BaseComponentSystem.ComponentCache");
            baseComponentType = Types.ByName("Timberborn.BaseComponentSystem.BaseComponent");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            componentsField = cache?.GetField("_components", any);
            componentCacheField = baseComponentType?.GetField("_componentCache", any);
            var onDestroy = cache?.GetMethod("OnDestroy", any);
            if (cache == null || baseComponentType == null || componentsField == null || componentCacheField == null || onDestroy == null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] old city links: unsupported, a game member is missing; nothing patched");
                return;
            }
            harmony.Patch(onDestroy, prefix: new HarmonyMethod(typeof(OldCityLinks), nameof(OnDestroyPrefix)));
            state = "on";
        }

        // Runs while a component cache is destroyed. Typed object: the cache is read as a MonoBehaviour only inside the try.
        private static void OnDestroyPrefix(object __instance)
        {
            try
            {
                var component = __instance as MonoBehaviour;
                if (component.gameObject.scene.isLoaded) return; // an object removed in play
                if (componentsField.GetValue(__instance) is IEnumerable items) lists.Add(items);
            }
            catch (Exception) { ++failures; }
        }

        internal static void Cut()
        {
            if (state != "on" || lists.Count == 0) return;
            components = types = 0;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { CutLists(); }
            finally
            {
                lists.Clear();
                lists.TrimExcess();
            }
            ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            foreach (var clear in Clearers.Values) if (clear != null) ++types;
            Debug.Log("[LoadSpeed] old city links cut: " + Summary());
        }

        // Its own method, so the references it makes are gone when it returns.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CutLists()
        {
            foreach (var list in lists)
                foreach (var item in list)
                {
                    if (item == null || !baseComponentType.IsInstanceOfType(item)) continue;
                    try
                    {
                        var cache = componentCacheField.GetValue(item);
                        if (cache is UnityEngine.Object alive && alive != null) continue; // still alive: not an old part
                        var type = item.GetType();
                        if (!Clearers.TryGetValue(type, out var clear))
                        {
                            clear = Build(type);
                            Clearers[type] = clear;
                        }
                        clear?.Invoke(item);
                        ++components;
                    }
                    catch (Exception) { ++failures; }
                }
        }

        // The reference fields of the type and its base classes, below BaseComponent, set to null (value types: reset). Null when none.
        private static Action<object> Build(Type type)
        {
            try
            {
                var fields = new List<FieldInfo>();
                for (var t = type; t != null && t != baseComponentType && t != typeof(object); t = t.BaseType)
                    foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        var fieldType = field.FieldType;
                        if (fieldType.IsPrimitive || fieldType.IsEnum || fieldType.IsPointer || fieldType == typeof(string)) continue;
                        if (fieldType.IsValueType && !HoldsReference(fieldType, 0)) continue;
                        fields.Add(field);
                    }
                if (fields.Count == 0) return null;
                var method = new DynamicMethod("LoadSpeedCut", typeof(void), new[] { typeof(object) }, typeof(OldCityLinks).Module, true);
                var il = method.GetILGenerator();
                foreach (var field in fields)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, field.DeclaringType);
                    if (field.FieldType.IsValueType)
                    {
                        il.Emit(OpCodes.Ldflda, field);
                        il.Emit(OpCodes.Initobj, field.FieldType);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Stfld, field);
                    }
                }
                il.Emit(OpCodes.Ret);
                return (Action<object>)method.CreateDelegate(typeof(Action<object>));
            }
            catch (Exception) { ++failures; return null; }
        }

        // Same test as EmptyOldCity.HoldsReference: a struct holds a reference if one of its fields can.
        private static bool HoldsReference(Type type, int depth)
        {
            if (depth > 8) return true; // very deep structs: treated as holding references
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var fieldType = field.FieldType;
                if (fieldType.IsPrimitive || fieldType.IsEnum) continue;
                if (!fieldType.IsValueType || HoldsReference(fieldType, depth + 1)) return true;
            }
            return false;
        }

        internal static string Summary() => Enabled
            ? $"oldCityLinks={state} components={components} types={types} linkFailures={failures} linkMs={ms.ToString("F0", CultureInfo.InvariantCulture)}"
            : "oldCityLinks=off";
    }
}
