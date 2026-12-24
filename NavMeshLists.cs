using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work, generic (every building with paths). A NavMeshObject keeps two lists with the same edges: one
    // to add them to the navigation mesh and one to remove them, which differs only in the change type (AddEdge 1 becomes
    // RemoveEdge 3, BlockEdge 2 becomes UnblockEdge 4). Both stay in memory for as long as the building exists: 1.2 GB on
    // a very large test save. The second list is only read when the building goes away, and NavMeshUpdater reads it at once
    // without keeping it. Here only the first list is filled; the second is made from it when it is needed. The first
    // list also loses its spare capacity once its edges are queued for the mesh.
    // T3MP reuses navigation shapes during a load, but only while no mod has patched NavMeshObject. So with T3MP these
    // patches wait for the first load and go in only if T3MP has already switched that part off because of another mod.
    //
    // Packing (switch "NavMeshPack"): once a building's edges are in the mesh, its remaining list is kept as 11 bytes per
    // edge instead of 40 and turned back into the same list the moment anything reads it. Every read of the field, in the
    // game and in other mods, is redirected through Open. A mod that reads it in a way that cannot be redirected (by name,
    // or by address) switches packing off, and an edge that does not fit the packed form leaves that list as it was.
    internal static class NavMeshLists
    {
        internal static bool Enabled = true;
        internal static bool Verify;
        internal static bool Pack = true;
        internal static long PackedLists, PackedEdges, Unpacked, PackSkipped;
        private static string packState = "off";
        internal static long Derived, DerivedEdges, TrimmedLists, TrimmedSlots, Mismatches;
        private static string state = "off";
        private static Harmony harmony;
        private static Type target;
        private static FieldInfo adding, removing, t3mpCompatible;
        private static MethodInfo derive, trim, open, pack, clear;

        internal static void Install(Harmony h)
        {
            if (!Enabled) return;
            harmony = h;
            target = AccessTools.TypeByName("Timberborn.Navigation.NavMeshObject") ?? throw new TypeLoadException("NavMeshObject");
            adding = AccessTools.Field(target, "_addingChanges") ?? throw new MissingFieldException("_addingChanges");
            removing = AccessTools.Field(target, "_removingChanges") ?? throw new MissingFieldException("_removingChanges");
            if (removing.FieldType != adding.FieldType) throw new InvalidOperationException("change lists differ in type");
            var item = adding.FieldType.GetGenericArguments()[0];
            var lists = typeof(Lists<>).MakeGenericType(item);
            AccessTools.Method(lists, "Init").Invoke(null, new object[] { adding, removing, ReverseOf(item) });
            derive = AccessTools.Method(lists, "Derive");
            trim = AccessTools.Method(lists, "Trim");
            open = AccessTools.Method(lists, "Open");
            pack = AccessTools.Method(lists, "PackList");
            clear = AccessTools.Method(lists, "Clear");
            var plans = Types.ByName("T3MP.Loading.NavigationShapePlans");
            if (plans == null) { Patch(); return; }
            t3mpCompatible = AccessTools.Field(plans, "_compatible") ?? throw new MissingFieldException("NavigationShapePlans._compatible");
            state = "waiting";
            harmony.Patch(AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll"),
                prefix: new HarmonyMethod(typeof(NavMeshLists), nameof(BeforeLoad)) { priority = Priority.Last });
        }

        // T3MP decides in its own LoadAll prefix, which runs before this one.
        private static void BeforeLoad()
        {
            if (state != "waiting" || (bool)t3mpCompatible.GetValue(null)) return;
            try { Patch(); Debug.Log("[LoadSpeed] navigation change lists halved: T3MP's shape reuse is off in this setup"); }
            catch (Exception e) { state = "failed"; Debug.LogError("[LoadSpeed] navigation change lists stay stock: " + e); }
        }

        // Readers first: they are right with or without a filled removing list, so a failure half way changes nothing.
        private static void Patch()
        {
            var read = new HarmonyMethod(typeof(NavMeshLists), nameof(ReadDerived));
            foreach (var name in new[] { "EnqueueRemoveFromRegularNavMesh", "EnqueueRemoveFromPreviewNavMesh", "RemoveFromPreviewNavMesh" })
                harmony.Patch(AccessTools.Method(target, name), transpiler: read);
            harmony.Patch(AccessTools.Method(target, "EnqueueAddToRegularNavMesh"), transpiler: new HarmonyMethod(typeof(NavMeshLists), nameof(TrimAdded)));
            // -loadSpeedVerify keeps filling the stock list, and Derive compares against it.
            if (!Verify)
                foreach (var name in new[] { "AddEdge", "BlockEdge" })
                    harmony.Patch(AccessTools.Method(target, name), transpiler: new HarmonyMethod(typeof(NavMeshLists), nameof(SkipRemoving)));
            state = "on";
            if (!Pack) return;
            try { PatchPacking(); }
            catch (Exception e) { packState = "failed"; Debug.LogError("[LoadSpeed] navigation lists stay unpacked: " + e); }
        }

        // Redirects every reader first; only the last patch starts packing.
        private static void PatchPacking()
        {
            var readers = new List<MethodBase>();
            var why = (string)AccessTools.Method(open.DeclaringType, "CheckLayout").Invoke(null, null) ?? FindReaders(readers);
            if (why != null) { packState = "off"; Debug.Log("[LoadSpeed] navigation lists stay unpacked: " + why); return; }
            var redirect = new HarmonyMethod(typeof(NavMeshLists), nameof(OpenReads)) { priority = Priority.Last };
            foreach (var reader in readers) harmony.Patch(reader, transpiler: redirect);
            foreach (var name in new[] { "EnqueueAddToRegularNavMesh", "EnqueueAddToPreviewNavMesh", "AddToPreviewNavMesh" })
                harmony.Patch(AccessTools.Method(target, name), postfix: new HarmonyMethod(typeof(NavMeshLists), nameof(AfterAdded)));
            packState = "on";
            Debug.Log($"[LoadSpeed] navigation lists packed; redirected readers: {string.Join(", ", readers.Select(r => r.DeclaringType?.Name + "." + r.Name))}");
        }

        private static void AfterAdded(object __instance) { if (packState == "on") pack.Invoke(null, new[] { __instance }); }

        // Every method that loads the field, in the game's navigation library and in any assembly that names it.
        private static string FindReaders(List<MethodBase> readers)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            byte[] name = System.Text.Encoding.UTF8.GetBytes(adding.Name), literal = System.Text.Encoding.Unicode.GetBytes(adding.Name);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic || assembly == typeof(NavMeshLists).Assembly) continue;
                var file = "";
                try { file = assembly.Location; } catch (NotSupportedException) { }
                var own = assembly == target.Assembly;
                if (!own)
                {
                    var simple = assembly.GetName().Name;
                    if (simple == "mscorlib" || simple == "netstandard" || simple.StartsWith("System") || simple.StartsWith("Unity") || simple.StartsWith("Timberborn.")) continue;
                    // Mods can be loaded from bytes, without a file: those are searched method by method.
                    if (!string.IsNullOrEmpty(file) && System.IO.File.Exists(file))
                    {
                        var bytes = System.IO.File.ReadAllBytes(file);
                        if (Contains(bytes, literal)) return simple + " looks the list up by name";
                        if (!Contains(bytes, name)) continue;
                    }
                }
                Type[] types;
                try { types = assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var type in types)
                    foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
                    {
                        byte[] il;
                        try { il = method.GetMethodBody()?.GetILAsByteArray(); } catch { continue; }
                        if (il == null) continue;
                        for (var i = 0; i + 4 < il.Length; ++i)
                        {
                            if (il[i] < 0x7B || il[i] > 0x7D) continue; // ldfld, ldflda, stfld
                            var token = BitConverter.ToInt32(il, i + 1);
                            if (token >> 24 != 0x04 && token >> 24 != 0x0A) continue;
                            FieldInfo field;
                            try { field = method.Module.ResolveField(token, type.IsGenericType ? type.GetGenericArguments() : null, method.IsGenericMethod ? method.GetGenericArguments() : null); }
                            catch { continue; } // not an instruction, or a method reference
                            if (field == null || field.Name != adding.Name || field.DeclaringType != target) continue;
                            if (method.IsConstructor && own) break; // creates the list
                            if (il[i] != 0x7B || method.ContainsGenericParameters) return $"{type.FullName}.{method.Name} uses the list in a way that cannot be redirected";
                            readers.Add(method);
                            break;
                        }
                    }
            }
            return null;
        }

        private static bool Contains(byte[] bytes, byte[] part)
        {
            for (var i = Array.IndexOf(bytes, part[0]); i >= 0 && i <= bytes.Length - part.Length; i = Array.IndexOf(bytes, part[0], i + 1))
            {
                var j = 1;
                while (j < part.Length && bytes[i + j] == part[j]) ++j;
                if (j == part.Length) return true;
            }
            return false;
        }

        // Reads of navMeshObject._addingChanges become Lists<T>.Open(navMeshObject).
        private static IEnumerable<CodeInstruction> OpenReads(IEnumerable<CodeInstruction> code)
        {
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Ldfld && c.LoadsField(adding)) { c.opcode = OpCodes.Call; c.operand = open; }
                yield return c;
            }
        }

        internal static void ClearScene()
        {
            // The counters run on: Test-NavRemoval reads the removals of one world after the next has loaded.
            clear?.Invoke(null, null);
        }

        // Reads of navMeshObject._removingChanges become Lists<T>.Derive(navMeshObject).
        private static IEnumerable<CodeInstruction> ReadDerived(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            var c = list.Single(x => x.LoadsField(removing));
            c.opcode = OpCodes.Call;
            c.operand = derive;
            return list;
        }

        // EnqueueAddToRegularNavMesh hands over Lists<T>.Trim(_addingChanges), which returns the same list.
        private static IEnumerable<CodeInstruction> TrimAdded(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            list.Insert(list.FindIndex(x => x.LoadsField(adding)) + 1, new CodeInstruction(OpCodes.Call, trim));
            return list;
        }

        // Drops "this._removingChanges.Add(new NavMeshChangeSpecification(edge, type))".
        private static IEnumerable<CodeInstruction> SkipRemoving(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            int field = list.FindIndex(x => x.LoadsField(removing));
            int add = list.FindIndex(Math.Max(field, 0), x => x.opcode == OpCodes.Callvirt);
            if (field < 1 || add < 0 || !list[field - 1].IsLdarg(0) || list.GetRange(field - 1, add - field + 2).Any(HasLabels))
                throw new InvalidOperationException("unexpected code around _removingChanges");
            list.RemoveRange(field - 1, add - field + 2);
            return list;
        }

        // By reflection: List<Label> in Harmony's signature is mscorlib's, which netstandard projects cannot name.
        private static readonly FieldInfo Labels = AccessTools.Field(typeof(CodeInstruction), "labels");
        private static bool HasLabels(CodeInstruction x) => ((System.Collections.ICollection)Labels.GetValue(x)).Count > 0;

        // change => new NavMeshChangeSpecification(change.NavMeshEdge, change.NavMeshChangeType + 2). The type is internal
        // to the game, so this is emitted instead of written in C#.
        private static Delegate ReverseOf(Type item)
        {
            var edge = AccessTools.PropertyGetter(item, "NavMeshEdge") ?? throw new MissingMethodException("NavMeshEdge");
            var type = AccessTools.PropertyGetter(item, "NavMeshChangeType") ?? throw new MissingMethodException("NavMeshChangeType");
            var make = AccessTools.Constructor(item, new[] { edge.ReturnType, type.ReturnType }) ?? throw new MissingMethodException("NavMeshChangeSpecification constructor");
            foreach (var (name, value) in new[] { ("AddEdge", 1), ("BlockEdge", 2), ("RemoveEdge", 3), ("UnblockEdge", 4) })
                if (Convert.ToInt32(Enum.Parse(type.ReturnType, name)) != value) throw new InvalidOperationException("change types were renumbered");
            var method = new DynamicMethod("ReverseNavMeshChange", item, new[] { item }, item.Module, true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarga_S, (byte)0);
            il.Emit(OpCodes.Call, edge);
            il.Emit(OpCodes.Ldarga_S, (byte)0);
            il.Emit(OpCodes.Call, type);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Newobj, make);
            il.Emit(OpCodes.Ret);
            return method.CreateDelegate(typeof(Func<,>).MakeGenericType(item, item));
        }

        internal static string Summary() =>
            $"navLists={state} navTrimmed={TrimmedLists} navTrimmedSlots={TrimmedSlots} navDerived={Derived} navDerivedEdges={DerivedEdges} navMismatches={(Verify ? Mismatches.ToString() : "unchecked")} navPack={packState} navPacked={PackedLists} navPackedEdges={PackedEdges} navUnpacked={Unpacked} navPackSkipped={PackSkipped}";

        private static unsafe class Lists<T> where T : unmanaged
        {
            private const int EdgeBytes = 11, Ints = 10; // stock: start 3, end 3, group, road, cost, type
            private static readonly Dictionary<object, byte[]> Packed = new Dictionary<object, byte[]>(SlimVariants.ByReference.Instance);
            private static readonly Dictionary<(int group, int road, int cost, int type), ushort> KindIndex = new Dictionary<(int, int, int, int), ushort>();
            private static readonly List<(int group, int road, int cost, int type)> Kinds = new List<(int, int, int, int)>();
            private static T[] buffer = new T[256];

            private static AccessTools.FieldRef<object, List<T>> added, removed;
            private static Func<T, T> reverse;

            private static void Init(FieldInfo adding, FieldInfo removing, Delegate reverseChange)
            {
                added = AccessTools.FieldRefAccess<object, List<T>>(adding);
                removed = AccessTools.FieldRefAccess<object, List<T>>(removing);
                reverse = (Func<T, T>)reverseChange;
            }

            // A new list each time: a building is removed rarely, and nothing keeps the list afterwards.
            private static List<T> Derive(object navMeshObject)
            {
                var source = Open(navMeshObject);
                var result = new List<T>(source.Count);
                foreach (var change in source) result.Add(reverse(change));
                ++Derived;
                DerivedEdges += result.Count;
                if (Verify && !result.SequenceEqual(removed(navMeshObject)))
                {
                    if (++Mismatches <= 5) Debug.LogWarning($"[LoadSpeed] navigation removal list differs: made {result.Count}, stock {removed(navMeshObject).Count}");
                }
                return result;
            }

            private static void Clear() { Packed.Clear(); KindIndex.Clear(); Kinds.Clear(); }

            // The packed form reads the struct as ten integers; null when the game's struct really looks like that.
            private static string CheckLayout()
            {
                var edgeType = AccessTools.PropertyGetter(typeof(T), "NavMeshEdge").ReturnType;
                var expected = new[] { "Start", "End", "GroupId", "IsRoad", "Cost" };
                var fields = edgeType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (sizeof(T) != Ints * sizeof(int) || fields.Length != expected.Length) return "a path link has a new layout";
                object edge = Activator.CreateInstance(edgeType);
                var values = new object[] { new Vector3Int(1, 2, 3), new Vector3Int(4, 5, 6), 7, true, 8.5f };
                for (var i = 0; i < expected.Length; ++i)
                {
                    var field = AccessTools.Field(edgeType, "<" + expected[i] + ">k__BackingField");
                    if (field == null || field.FieldType != values[i].GetType()) return "a path link has a new field layout";
                    field.SetValue(edge, values[i]);
                }
                object change = default(T);
                var type = AccessTools.PropertyGetter(typeof(T), "NavMeshChangeType").ReturnType;
                AccessTools.Field(typeof(T), "<NavMeshEdge>k__BackingField").SetValue(change, edge);
                AccessTools.Field(typeof(T), "<NavMeshChangeType>k__BackingField").SetValue(change, Enum.ToObject(type, 2));
                buffer[0] = (T)change;
                fixed (T* first = buffer)
                {
                    var ints = (int*)first;
                    for (var i = 0; i < 7; ++i) if (ints[i] != i + 1) return "a path link is ordered differently";
                    return (ints[7] & 255) == 1 && *(float*)(ints + 8) == 8.5f && ints[9] == 2 ? null : "a path link is ordered differently";
                }
            }

            // The list as the game expects it. Only an empty list can be a packed one, so the usual read costs one check.
            private static List<T> Open(object navMeshObject)
            {
                var list = added(navMeshObject);
                if (list.Count > 0 || Packed.Count == 0 || !Packed.TryGetValue(navMeshObject, out var bytes)) return list;
                Packed.Remove(navMeshObject);
                ++Unpacked;
                var count = Decode(bytes);
                list.Capacity = count;
                for (var i = 0; i < count; ++i) list.Add(buffer[i]);
                return list;
            }

            private static int Decode(byte[] bytes)
            {
                var count = bytes.Length / EdgeBytes;
                if (buffer.Length < count) buffer = new T[count * 2];
                fixed (T* first = buffer)
                for (int i = 0, b = 0, o = 0; i < count; ++i, b += EdgeBytes, o += Ints)
                {
                    var ints = (int*)first;
                    for (var k = 0; k < 3; ++k)
                    {
                        ints[o + k] = bytes[b + 2 * k] | bytes[b + 2 * k + 1] << 8;
                        ints[o + 3 + k] = ints[o + k] + (sbyte)bytes[b + 6 + k];
                    }
                    var kind = Kinds[bytes[b + 9] | bytes[b + 10] << 8];
                    ints[o + 6] = kind.group; ints[o + 7] = kind.road; ints[o + 8] = kind.cost; ints[o + 9] = kind.type;
                }
                return count;
            }

            private static void PackList(object navMeshObject)
            {
                var list = added(navMeshObject);
                var count = list.Count;
                if (count == 0 || Packed.ContainsKey(navMeshObject)) return;
                if (buffer.Length < count) buffer = new T[count * 2];
                list.CopyTo(buffer);
                var bytes = new byte[count * EdgeBytes];
                fixed (T* first = buffer)
                for (int i = 0, b = 0, o = 0; i < count; ++i, b += EdgeBytes, o += Ints)
                {
                    var ints = (int*)first;
                    for (var k = 0; k < 3; ++k)
                    {
                        int start = ints[o + k], step = ints[o + 3 + k] - start;
                        if (start < 0 || start > ushort.MaxValue || step < sbyte.MinValue || step > sbyte.MaxValue) { ++PackSkipped; return; }
                        bytes[b + 2 * k] = (byte)start;
                        bytes[b + 2 * k + 1] = (byte)(start >> 8);
                        bytes[b + 6 + k] = (byte)(sbyte)step;
                    }
                    var kind = (ints[o + 6], ints[o + 7] & 255, ints[o + 8], ints[o + 9]);
                    if (!KindIndex.TryGetValue(kind, out var index))
                    {
                        if (Kinds.Count > ushort.MaxValue) { ++PackSkipped; return; }
                        KindIndex[kind] = index = (ushort)Kinds.Count;
                        Kinds.Add(kind);
                    }
                    bytes[b + 9] = (byte)index;
                    bytes[b + 10] = (byte)(index >> 8);
                }
                if (Verify)
                {
                    Decode(bytes);
                    for (var i = 0; i < count; ++i)
                        if (!buffer[i].Equals(list[i])) { if (++Mismatches <= 5) Debug.LogWarning("[LoadSpeed] a packed navigation list differs from the original"); return; }
                }
                Packed[navMeshObject] = bytes;
                list.Clear();
                list.Capacity = 0;
                ++PackedLists;
                PackedEdges += count;
            }

            private static List<T> Trim(List<T> list)
            {
                int spare = list.Capacity - list.Count;
                if (spare > 0)
                {
                    list.Capacity = list.Count;
                    ++TrimmedLists;
                    TrimmedSlots += spare;
                }
                return list;
            }
        }
    }
}
