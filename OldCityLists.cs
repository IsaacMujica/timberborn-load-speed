using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // After a reload, static HashSet and Dictionary fields of other mods can still hold objects of the
    // previous city (measured: 6 such collections), and that keeps the whole city in memory. When a city scene unloads,
    // its singletons (except the project-wide ones) are recorded with weak references. At the start of the next load,
    // every entry of those static collections whose key belongs to the previous city is removed. The keys decide, not
    // the values: a dictionary entry is removed only when its key is old, and its value is never read. Nothing here
    // keeps the old city alive; the records are weak, and the static collections are read only through reflection.
    // 0.17.3: the deep pass (Deep, CleanDeep, OldCityWalk) also reaches other mods' own objects, their value collections and
    // event handlers, because an old city can be held there too. Its keys, values and handlers are removed the same way.
    internal static class OldCityLists
    {
        internal static bool Enabled = true;
        internal static bool Deep = true;
        internal static bool Statics = true; // 0.17.5: other mods' static fields that point at the old city are set to null
        // stock (not installed), unsupported (a game member is missing), on
        private static string state = "stock";
        private static FieldInfo repositoryField;           // SingletonLifecycleService._singletonRepository
        private static MethodInfo getSingletons;            // ISingletonRepository.GetSingletons<object>
        private static MethodInfo getContainer;             // ProjectConfigurator.get_ProjectContainer (an instance property)
        private static MethodInfo boundInstances;           // IContainer.GetBoundInstances
        private static FieldInfo componentCache;            // BaseComponent._componentCache, a Unity component
        private static Type blockType, configuratorType, baseComponentType;
        // The previous city: weak references only. oldCity is the city's BlockService.
        private static List<WeakReference> old;
        private static WeakReference oldCity;
        // The old objects seen by the current Clean. Set only while Clean runs and cleared in its finally.
        private static HashSet<object> oldSet;
        private static List<FieldInfo> candidates;
        private static int assemblyCount = -1;
        private static readonly Dictionary<Type, FieldInfo[]> ObjectFields = new Dictionary<Type, FieldInfo[]>();
        private static int listsRead, listsChanged, entriesRemoved, failures; // of the last Clean
        private static int deepObjects, deepChanged, deepRemoved, deepHandlers, deepLeftReferences, deepLeftLists; // of the last deep pass
        private static List<List<FieldInfo>> deepGroups;     // static reference fields of the other mods, one list per declaring type
        private static int deepAssemblyCount = -1;
        private static readonly Dictionary<Assembly, bool> modAssemblies = new Dictionary<Assembly, bool>();
        private static readonly string[] SkippedAssemblies = { "System", "mscorlib", "netstandard", "Mono.", "Unity", "Bindito", "Timberborn.", "Newtonsoft", "0Harmony", "LoadSpeed" };

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var service = Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService");
            blockType = Types.ByName("Timberborn.BlockSystem.BlockService");
            configuratorType = Types.ByName("Bindito.Unity.ProjectConfigurator");
            baseComponentType = Types.ByName("Timberborn.BaseComponentSystem.BaseComponent");
            var container = Types.ByName("Bindito.Core.IContainer");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            repositoryField = service?.GetField("_singletonRepository", any);
            var repositoryMethod = repositoryField?.FieldType.GetMethod("GetSingletons");
            getSingletons = repositoryMethod?.IsGenericMethodDefinition == true ? repositoryMethod.MakeGenericMethod(typeof(object)) : null;
            var unload = service?.GetMethod("UnloadAll", any);
            var loadAll = service?.GetMethod("LoadAll", any);
            getContainer = configuratorType?.GetProperty("ProjectContainer", any)?.GetGetMethod(true);
            boundInstances = container?.GetMethod("GetBoundInstances");
            componentCache = baseComponentType?.GetField("_componentCache", any);
            if (blockType == null || repositoryField == null || getSingletons == null || unload == null || loadAll == null
                || getContainer == null || boundInstances == null || baseComponentType == null || componentCache == null)
            {
                state = "unsupported";
                Debug.Log("[LoadSpeed] old city lists: unsupported, a game member is missing; nothing patched");
                return;
            }
            harmony.Patch(unload, postfix: new HarmonyMethod(typeof(OldCityLists), nameof(UnloadAllPostfix)) { priority = Priority.Last });
            harmony.Patch(loadAll, prefix: new HarmonyMethod(typeof(OldCityLists), nameof(LoadAllPrefix)) { priority = Priority.First });
            state = "on";
        }

        // Runs before LoadAll of a scene. Must never throw: an exception here would break the load.
        private static void LoadAllPrefix()
        {
            try
            {
                if (old == null || old.Count == 0) return;
                Clean();
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city lists: clean failed: " + e.Message); }
        }

        // Runs after UnloadAll of a scene. Must never throw: an exception here would break the scene unload.
        private static void UnloadAllPostfix(object __instance)
        {
            try { Record(__instance); }
            catch (Exception e)
            {
                old = null; oldCity = null;
                Debug.LogWarning("[LoadSpeed] old city lists: not recorded: " + e.Message);
            }
        }

        // Its own method, so the singletons it lists are gone when it returns. A menu scene leaves the record alone.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Record(object service)
        {
            var project = ProjectSet();
            if (project == null) return; // nothing recorded; the reason is logged
            var repository = repositoryField.GetValue(service);
            var items = repository == null ? null : (IEnumerable)getSingletons.Invoke(repository, null);
            var singletons = new List<object>();
            if (items != null)
                foreach (var item in items)
                    if (item != null) singletons.Add(item);
            object block = null;
            foreach (var item in singletons)
                if (blockType.IsInstanceOfType(item)) { block = item; break; }
            if (block == null) return;
            if (old == null) old = new List<WeakReference>();
            old.RemoveAll(weak => !weak.IsAlive);
            foreach (var item in singletons)
                if (!project.Contains(item)) old.Add(new WeakReference(item));
            oldCity = new WeakReference(block);
        }

        // The project-wide instances (bound instances of every project container), by reference. Null when they cannot be read.
        private static HashSet<object> ProjectSet()
        {
            var project = new HashSet<object>(new ByReference());
            try
            {
                var configurators = Resources.FindObjectsOfTypeAll(configuratorType);
                if (configurators.Length == 0) { Debug.LogWarning("[LoadSpeed] old city lists: no project configurator found, nothing recorded"); return null; }
                foreach (var configurator in configurators)
                {
                    var container = getContainer.Invoke(configurator, null);
                    if (container == null) continue;
                    foreach (var item in (IEnumerable)boundInstances.Invoke(container, null)) if (item != null) project.Add(item);
                }
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city lists: bound instances not readable, nothing recorded: " + e.Message); return null; }
            return project;
        }

        // Its own method and locals: the references it makes are gone when it returns. oldSet is cleared in finally.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Clean()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            listsRead = listsChanged = entriesRemoved = failures = 0;
            Func<object, bool> dead = IsOld;
            oldSet = new HashSet<object>(new ByReference());
            try
            {
                foreach (var weak in old)
                {
                    var target = weak.Target;
                    if (target != null) oldSet.Add(target);
                }
                foreach (var field in CandidateFields())
                {
                    try
                    {
                        if (!HasValue(field)) continue;
                        var list = field.GetValue(null);
                        if (list == null) continue;
                        ++listsRead;
                        var count = (int)list.GetType().GetProperty("Count").GetValue(list);
                        var removed = RemoveDead(list, dead);
                        if (removed == 0) continue;
                        ++listsChanged;
                        entriesRemoved += removed;
                        Debug.Log($"[LoadSpeed] old city list: {field.DeclaringType.FullName}.{field.Name} removed {removed} of {count}");
                    }
                    catch (Exception e)
                    {
                        ++failures;
                        Debug.LogWarning($"[LoadSpeed] old city list: {field.Name} not cleaned: {e.Message}");
                    }
                }
                if (Deep)
                {
                    try { CleanDeep(); }
                    catch (Exception e) { Debug.LogWarning("[LoadSpeed] old city deep: failed: " + e.Message); }
                }
            }
            finally { oldSet = null; }
            Debug.Log($"[LoadSpeed] old city lists: read={listsRead} changed={listsChanged} removed={entriesRemoved} failures={failures} ms={watch.Elapsed.TotalMilliseconds:F0}");
        }

        // Deep pass: other mods' objects reached from their static fields and from the project singletons. Runs inside
        // Clean, so oldSet is set. The walk's Done clears its references in finally.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CleanDeep()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var walk = new OldCityWalk(IsOld, IsOldValue, IsModType, text => Debug.Log("[LoadSpeed] old city deep: " + text)) { ReleaseStatics = Statics };
            try
            {
                foreach (var group in DeepFields()) VisitGroup(walk, group);
                VisitProject(walk);
            }
            finally { walk.Done(); }
            deepObjects = walk.Objects;
            deepChanged = walk.Changed;
            deepRemoved = walk.Removed;
            deepHandlers = walk.Handlers;
            deepLeftReferences = walk.LeftReferences;
            deepLeftLists = walk.LeftLists;
            Debug.Log($"[LoadSpeed] old city deep: objects={walk.Objects} collections={walk.Collections} changed={walk.Changed} removed={walk.Removed} handlers={walk.Handlers} released={walk.Released} leftReferences={walk.LeftReferences} leftLists={walk.LeftLists} failures={walk.Failures} stopped={walk.Stopped} ms={watch.Elapsed.TotalMilliseconds:F0}");
        }

        // The static fields of one declaring type. Read only when HasValue, as in CandidateFields, then walked together.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void VisitGroup(OldCityWalk walk, List<FieldInfo> group)
        {
            var values = new List<KeyValuePair<FieldInfo, object>>();
            foreach (var field in group)
            {
                try
                {
                    if (!HasValue(field)) continue;
                    values.Add(new KeyValuePair<FieldInfo, object>(field, field.GetValue(null)));
                }
                catch (Exception e) { Debug.LogWarning($"[LoadSpeed] old city deep: {field.Name} not read: {e.Message}"); }
            }
            walk.VisitStatics(values);
        }

        // The project-wide objects that belong to a mod type. ProjectSet may be null.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void VisitProject(OldCityWalk walk)
        {
            var project = ProjectSet();
            if (project == null) return;
            foreach (var item in project)
                if (item != null && IsModType(item.GetType())) walk.Visit(item, "project " + item.GetType().FullName);
        }

        // Static reference fields of the non-game assemblies. Found once and cached; rescanned when the number of loaded
        // assemblies changes, as in CandidateFields.
        private static List<List<FieldInfo>> DeepFields()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (deepGroups != null && assemblies.Length == deepAssemblyCount) return deepGroups;
            var found = new List<List<FieldInfo>>();
            foreach (var assembly in assemblies)
            {
                try
                {
                    if (assembly.IsDynamic || Excluded(assembly.GetName().Name)) continue;
                    foreach (var type in TypesOf(assembly))
                    {
                        if (type == null || type.ContainsGenericParameters) continue;
                        var group = new List<FieldInfo>();
                        foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                            if (DeepCandidate(field)) group.Add(field);
                        if (group.Count > 0) found.Add(group);
                    }
                }
                catch (Exception) { } // an assembly that cannot be read is skipped
            }
            deepGroups = found;
            deepAssemblyCount = assemblies.Length;
            return found;
        }

        // Literal and ThreadStatic fields are skipped; so are string, Type and arrays of values, which cannot hold a city.
        private static bool DeepCandidate(FieldInfo field)
        {
            if (field.IsLiteral || field.FieldType.IsValueType) return false;
            if (field.IsDefined(typeof(ThreadStaticAttribute), false)) return false;
            var type = field.FieldType;
            if (type == typeof(string) || type == typeof(Type)) return false;
            return !(type.IsArray && type.GetElementType().IsValueType);
        }

        // Mod types: not the game, not the system or the libraries, not dynamic. Cached per assembly.
        private static bool IsModType(Type type)
        {
            try
            {
                var assembly = type.Assembly;
                if (!modAssemblies.TryGetValue(assembly, out var mod))
                {
                    mod = !assembly.IsDynamic && !Excluded(assembly.GetName().Name);
                    modAssemblies[assembly] = mod;
                }
                return mod;
            }
            catch (Exception) { return false; }
        }

        // Old values for the deep pass: as IsOld, but a destroyed texture, material or mesh is not one. A mod can keep those
        // under a name or a position and test them itself. Any exception means "not old".
        private static bool IsOldValue(object o)
        {
            try
            {
                if (o is UnityEngine.Object && !(o is GameObject) && !(o is Component)) return false;
                return IsOld(o);
            }
            catch (Exception) { return false; }
        }

        // Static HashSet<T> and Dictionary<K,V> fields of the non-game assemblies with a class or interface key.
        // Found once and cached; rescanned when the number of loaded assemblies changes.
        private static List<FieldInfo> CandidateFields()
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (candidates != null && assemblies.Length == assemblyCount) return candidates;
            var found = new List<FieldInfo>();
            foreach (var assembly in assemblies)
            {
                try
                {
                    if (assembly.IsDynamic || Excluded(assembly.GetName().Name)) continue;
                    foreach (var type in TypesOf(assembly))
                    {
                        if (type == null || type.ContainsGenericParameters) continue;
                        foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                            if (!field.IsLiteral && !field.IsDefined(typeof(ThreadStaticAttribute), false) && IsCollectionType(field.FieldType))
                                found.Add(field);
                    }
                }
                catch (Exception) { } // an assembly that cannot be read is skipped
            }
            candidates = found;
            assemblyCount = assemblies.Length;
            return found;
        }

        // Reading a static field through reflection runs the type's static constructor. The runtime's raw read does not: it
        // gives null until the constructor has made the collection, and then the normal read runs nothing new.
        private static bool HasValue(FieldInfo field)
        {
            var handle = field.FieldHandle.Value;
            var table = mono_class_vtable(mono_domain_get(), mono_field_get_parent(handle));
            if (table == IntPtr.Zero) return false;
            mono_field_static_get_value(table, handle, out var value);
            return value != IntPtr.Zero;
        }

        private const string Mono = "mono-2.0-bdwgc";
        [DllImport(Mono)] private static extern IntPtr mono_domain_get();
        [DllImport(Mono)] private static extern IntPtr mono_field_get_parent(IntPtr field);
        [DllImport(Mono)] private static extern IntPtr mono_class_vtable(IntPtr domain, IntPtr klass);
        [DllImport(Mono)] private static extern void mono_field_static_get_value(IntPtr vtable, IntPtr field, out IntPtr value);

        private static Type[] TypesOf(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types; }
        }

        private static bool Excluded(string name)
        {
            foreach (var prefix in SkippedAssemblies)
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return true;
            return false;
        }

        // Exactly HashSet<T> or Dictionary<K,V>, with a key that is a class or interface (not string, Type or a delegate).
        private static bool IsCollectionType(Type type)
        {
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            if (definition != typeof(HashSet<>) && definition != typeof(Dictionary<,>)) return false;
            var key = type.GetGenericArguments()[0];
            return (key.IsClass || key.IsInterface) && key != typeof(string) && key != typeof(Type) && !typeof(Delegate).IsAssignableFrom(key);
        }

        // Removes the entries whose key is dead and returns how many were removed. HashSet: its elements are the keys.
        // Dictionary: its Keys; the values are never read. All dead: Clear. Otherwise Remove for each dead key.
        internal static int RemoveDead(object collection, Func<object, bool> dead)
        {
            var type = collection.GetType();
            var generic = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
            var isDictionary = generic == typeof(Dictionary<,>);
            if (!isDictionary && generic != typeof(HashSet<>)) throw new ArgumentException("not a HashSet or Dictionary: " + type.FullName);
            var keys = isDictionary ? (IEnumerable)type.GetProperty("Keys").GetValue(collection) : (IEnumerable)collection;
            var total = (int)type.GetProperty("Count").GetValue(collection);
            var deadKeys = new List<object>();
            foreach (var key in keys)
                if (dead(key)) deadKeys.Add(key);
            if (deadKeys.Count == 0) return 0;
            if (deadKeys.Count == total)
            {
                type.GetMethod("Clear", Type.EmptyTypes).Invoke(collection, null);
                return total;
            }
            MethodInfo remove = null;
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                if (method.Name == "Remove" && method.GetParameters().Length == 1) { remove = method; break; }
            var removed = 0;
            foreach (var key in deadKeys)
                if ((bool)remove.Invoke(collection, new[] { key })) ++removed;
            return removed;
        }

        private static bool Destroyed(object o) =>
            baseComponentType.IsInstanceOfType(o) && componentCache.GetValue(o) is UnityEngine.Object cache && cache == null;

        // True when the object belongs to the previous city. Any exception means "not old".
        private static bool IsOld(object o)
        {
            try
            {
                if (o == null) return false;
                if (o is UnityEngine.Object unity && unity == null) return true;
                // A destroyed component's GameObject reads as null, like one that is not set up yet. Its cache tells them apart:
                // it is a Unity component, destroyed with the body.
                if (Destroyed(o)) return true;
                if (oldSet.Contains(o)) return true;
                // Only game types: a mod's own long-lived object can remember an old service and still be in use.
                if (o is UnityEngine.Object || !o.GetType().Assembly.GetName().Name.StartsWith("Timberborn.", StringComparison.Ordinal)) return false;
                foreach (var field in ObjectFieldsOf(o.GetType()))
                {
                    var value = field.GetValue(o);
                    if (value == null) continue;
                    if (oldSet.Contains(value)) return true;
                    // A district's counter or inventory register is no service and no component; its lists hold only destroyed buildings.
                    if (OldCityWalk.AllEntries(value, Destroyed)) return true;
                }
                return false;
            }
            catch (Exception) { return false; }
        }

        // Instance fields of reference type, of the class and its base classes, private ones too; cached per type.
        private static FieldInfo[] ObjectFieldsOf(Type type)
        {
            if (ObjectFields.TryGetValue(type, out var fields)) return fields;
            var list = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!field.FieldType.IsValueType) list.Add(field);
            ObjectFields[type] = fields = list.ToArray();
            return fields;
        }

        // Called from HeapGiveBack.Run after its collection. Logs whether the recorded previous city is still in memory.
        internal static void Report()
        {
            if (state != "on" || oldCity == null) return;
            Debug.Log("[LoadSpeed] previous city after collection: " + Status);
        }

        // True after a city was unloaded in this game session, so the current load is a reload.
        internal static bool Recorded => state == "on" && oldCity != null;
        internal static string Status => oldCity == null ? "none" : oldCity.IsAlive ? "still in memory" : "freed";

        internal static string Summary() => Enabled
            ? "oldCityLists=" + state + " listsRead=" + listsRead + " listsChanged=" + listsChanged + " entriesRemoved=" + entriesRemoved + " failures=" + failures
                + " deep=" + (Deep ? "on" : "off") + " objects=" + deepObjects + " changed=" + deepChanged + " removed=" + deepRemoved
                + " handlers=" + deepHandlers + " leftReferences=" + deepLeftReferences + " leftLists=" + deepLeftLists
            : "oldCityLists=off";

        private sealed class ByReference : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
