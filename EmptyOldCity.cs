using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;

namespace LoadSpeed
{
    // Experiment (-loadSpeedEmptyOldCity, off by default). After a reload the previous city can still be alive through
    // whatever holds it. Each scene's SingletonLifecycleUnityAdapter calls SingletonLifecycleService.UnloadAll in OnDestroy. The
    // postfix below records the singletons of a city scene with weak references; the give-back then, when the city is still
    // alive, clears the fields of its Timberborn singletons so that only small shells remain. Nothing of the current city is cleared.
    // Test mode -loadSpeedEmptyOldCityOnFile skips the run at the give-back and runs it when Documents\Timberborn\LoadProfiler\
    // empty-old-city.txt appears, then gives memory back once more.
    internal static class EmptyOldCity
    {
        internal static bool Enabled, OnFile;
        private static string state = "stock";
        private static FieldInfo repositoryField;          // SingletonLifecycleService._singletonRepository
        private static MethodInfo getSingletons;            // ISingletonRepository.GetSingletons<object>
        private static MethodInfo getContainer;             // ProjectConfigurator.get_ProjectContainer (an instance property)
        private static MethodInfo boundInstances;           // IContainer.GetBoundInstances
        private static Type blockType, registryType, configuratorType;
        private static WeakReference currentLifecycle;      // the live service of the current scene, captured in LoadAll's prefix
        // The old city: weak references only. ClearScene does not touch them: sceneUnloaded can run after OnDestroy, so the
        // postfix has already recorded the city by then.
        private static List<WeakReference> old;
        private static WeakReference oldCity, oldRegistry;
        private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new Dictionary<Type, FieldInfo[]>();
        private static int runs, emptied, fieldsCleared, failures;
        private static float nextTick;
        private const double MB = 1024.0 * 1024.0;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var service = Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService");
            blockType = Types.ByName("Timberborn.BlockSystem.BlockService");
            registryType = Types.ByName("Timberborn.EntitySystem.EntityRegistry");
            configuratorType = Types.ByName("Bindito.Unity.ProjectConfigurator");
            var container = Types.ByName("Bindito.Core.IContainer");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            repositoryField = service?.GetField("_singletonRepository", any);
            var repositoryMethod = repositoryField?.FieldType.GetMethod("GetSingletons");
            getSingletons = repositoryMethod?.IsGenericMethodDefinition == true ? repositoryMethod.MakeGenericMethod(typeof(object)) : null;
            var unload = service?.GetMethod("UnloadAll", any);
            var loadAll = service?.GetMethod("LoadAll", any);
            getContainer = configuratorType?.GetProperty("ProjectContainer", any)?.GetGetMethod(true);
            boundInstances = container?.GetMethod("GetBoundInstances");
            if (blockType == null || registryType == null || repositoryField == null || getSingletons == null || unload == null || loadAll == null
                || getContainer == null || boundInstances == null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] old city emptying: unsupported, a game member is missing; nothing patched");
                return;
            }
            harmony.Patch(unload, postfix: new HarmonyMethod(typeof(EmptyOldCity), nameof(UnloadAllPostfix)) { priority = Priority.Last });
            harmony.Patch(loadAll, prefix: new HarmonyMethod(typeof(EmptyOldCity), nameof(LoadAllPrefix)));
            state = "on";
        }

        // The service of the scene that loads. Only a weak reference, so nothing is kept alive by it.
        private static void LoadAllPrefix(object __instance)
        {
            try { currentLifecycle = new WeakReference(__instance); }
            catch (Exception) { currentLifecycle = null; }
        }

        // Runs after UnloadAll of a scene. It must never throw: an exception here would break the scene unload.
        private static void UnloadAllPostfix(object __instance)
        {
            try
            {
                var repository = repositoryField.GetValue(__instance);
                var items = repository == null ? null : (IEnumerable)getSingletons.Invoke(repository, null);
                var list = new List<WeakReference>();
                WeakReference city = null, registry = null;
                if (items != null)
                    foreach (var item in items)
                    {
                        if (item == null) continue;
                        list.Add(new WeakReference(item));
                        if (city == null && blockType.IsInstanceOfType(item)) city = new WeakReference(item);
                        if (registry == null && registryType.IsInstanceOfType(item)) registry = new WeakReference(item);
                    }
                old = city != null ? list : null; // replaced at every unload; a scene without a block service is not a city
                oldCity = city;
                oldRegistry = registry;
                Debug.Log("[LoadSpeed] old city: scene unloaded with " + list.Count + " singletons, city=" + (city != null));
            }
            catch (Exception e)
            {
                old = null; oldCity = null; oldRegistry = null;
                Debug.LogWarning("[LoadSpeed] old city: not recorded: " + e.Message);
            }
        }

        // Called from HeapGiveBack.Run after its collection (not in the test mode, where Tick runs it).
        internal static void Run()
        {
            if (state != "on") return;
            if (old == null || oldCity == null) { Debug.Log("[LoadSpeed] old city: no previous city recorded, nothing emptied"); return; }
            if (!oldCity.IsAlive) { Debug.Log("[LoadSpeed] previous city freed"); Forget(); return; }
            var keep = KeepSet();
            if (keep == null) return; // the reason is logged
            ++runs;
            emptied = fieldsCleared = failures = 0;
            var before = Profiler.GetMonoUsedSizeLong();
            EmptyAll(keep);
            keep.Clear();
            keep = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var after = Profiler.GetMonoUsedSizeLong();
            var blockAlive = oldCity.IsAlive;
            var registryAlive = oldRegistry != null && oldRegistry.IsAlive;
            Debug.Log($"[LoadSpeed] old city emptied: services={emptied} fields={fieldsCleared} failures={failures} managedMB={before / MB:F0}->{after / MB:F0} oldBlockServiceAlive={blockAlive} oldRegistryAlive={registryAlive}");
            Forget();
        }

        // Everything the current city can reach: its own repository's singletons and its service, plus the project's bound instances.
        // Null (nothing emptied) when either part cannot be read.
        private static HashSet<object> KeepSet()
        {
            var keep = new HashSet<object>(new ByReference());
            var lifecycle = currentLifecycle?.Target;
            if (lifecycle == null) { Debug.LogWarning("[LoadSpeed] old city: current service not readable, nothing emptied"); return null; }
            keep.Add(lifecycle);
            try
            {
                var repository = repositoryField.GetValue(lifecycle);
                foreach (var item in (IEnumerable)getSingletons.Invoke(repository, null)) if (item != null) keep.Add(item);
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city: current repository not readable, nothing emptied: " + e.Message); return null; }
            try
            {
                var configurators = Resources.FindObjectsOfTypeAll(configuratorType);
                if (configurators.Length == 0) { Debug.LogWarning("[LoadSpeed] old city: no project configurator found, nothing emptied"); return null; }
                foreach (var configurator in configurators)
                {
                    var container = getContainer.Invoke(configurator, null);
                    if (container == null) continue;
                    foreach (var item in (IEnumerable)boundInstances.Invoke(container, null)) if (item != null) keep.Add(item);
                }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city: bound instances not readable, nothing emptied: " + e.Message); return null; }
            return keep;
        }

        // Its own method, so the references it makes are gone when it returns.
        private static void EmptyAll(HashSet<object> keep)
        {
            foreach (var weak in old)
            {
                var singleton = weak.Target;
                if (singleton == null || singleton is UnityEngine.Object || keep.Contains(singleton) || !IsTimberborn(singleton.GetType())) continue;
                ++emptied;
                ClearFields(singleton);
            }
        }

        private static void ClearFields(object singleton)
        {
            foreach (var field in FieldsOf(singleton.GetType()))
            {
                try
                {
                    var type = field.FieldType;
                    if (type.IsPrimitive || type.IsEnum || type == typeof(string) || typeof(Delegate).IsAssignableFrom(type)) continue;
                    if (type.IsValueType)
                    {
                        if (!HoldsReference(type, 0)) continue; // plain structs stay
                        field.SetValue(singleton, Activator.CreateInstance(type));
                    }
                    else field.SetValue(singleton, null);
                    ++fieldsCleared;
                }
                catch (Exception) { ++failures; }
            }
        }

        // Instance fields of the type and its base classes, only those of Timberborn types; cached per type.
        private static FieldInfo[] FieldsOf(Type type)
        {
            if (FieldCache.TryGetValue(type, out var fields)) return fields;
            var list = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                if (IsTimberborn(t)) list.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            FieldCache[type] = fields = list.ToArray();
            return fields;
        }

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

        private static bool IsTimberborn(Type type) => type.Assembly.GetName().Name.StartsWith("Timberborn.", StringComparison.Ordinal);

        private static void Forget() { old = null; oldCity = null; oldRegistry = null; }

        // Test mode: the run happens here, when the file appears. Checked at most once a second.
        internal static void Tick()
        {
            if (!OnFile || state != "on" || Time.realtimeSinceStartup < nextTick) return;
            nextTick = Time.realtimeSinceStartup + 1f;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Timberborn", "LoadProfiler", "empty-old-city.txt");
            if (!File.Exists(path)) return;
            try { File.Delete(path); }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city: trigger file not deleted: " + e.Message); return; }
            Run();
            HeapGiveBack.Rearm();
            UnityGiveBack.Rearm();
        }

        internal static string Summary() => Enabled
            ? $"emptyOldCity={state}{(OnFile ? " onFile" : "")} runs={runs} emptied={emptied} fieldsCleared={fieldsCleared} emptyFailures={failures}"
            : "emptyOldCity=off";

        private sealed class ByReference : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
