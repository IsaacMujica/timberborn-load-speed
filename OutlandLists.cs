using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (TimberShine landscape, mod TimberShine). IslandBuilder.FinishBuild keeps the finished build in
    // _lastBuild: per mesh item, the vertex lists, the triangle lists (List<int>[]) and the submesh dictionary of Land,
    // Mountains, Grass and Blocks. Only CreateObjects reads those after the landscape is generated, so after FinishBuild
    // the lists of every item are cleared and given capacity 0. The items, the outer lists, Region and the water are kept.
    // Field types are read from the build's own List fields at install; the item types are the List element types.
    internal static class OutlandLists
    {
        internal static bool Enabled = true;
        internal static long Builds, Items, Lists;
        private static readonly string[] ItemListNames = { "Land", "Mountains", "Grass", "Blocks" };
        private static string state = "stock";
        private static bool installed;
        private static FieldInfo lastBuild;
        private static FieldInfo[] itemFields;
        private static Plan meshPlan, blockPlan;
        private static readonly Dictionary<Type, PropertyInfo> Capacities = new Dictionary<Type, PropertyInfo>();
        private static object cleared; // the last build cleared, so a FinishBuild that changed nothing costs nothing

        // The fields of one item type that hold data: List<T>, List<T>[] and Dictionary<,>.
        private sealed class Plan
        {
            public readonly List<FieldInfo> Lists = new List<FieldInfo>();
            public readonly List<FieldInfo> ListArrays = new List<FieldInfo>();
            public readonly List<FieldInfo> Dictionaries = new List<FieldInfo>();
        }

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var builder = Types.ByName("TimberShine.IslandBuilder");
            if (builder == null)
            {
                state = "absent";
                Debug.Log("[LoadSpeed] outland lists: TimberShine not installed");
                return;
            }
            // Every member is resolved before the first patch, so a changed game leaves the landscape stock.
            var finish = Need(AccessTools.Method(builder, "FinishBuild", Type.EmptyTypes), "IslandBuilder.FinishBuild");
            lastBuild = Need(AccessTools.Field(builder, "_lastBuild"), "IslandBuilder._lastBuild");
            var buildType = lastBuild.FieldType;
            itemFields = new FieldInfo[ItemListNames.Length];
            for (var i = 0; i < itemFields.Length; i++) itemFields[i] = Need(AccessTools.Field(buildType, ItemListNames[i]), ItemListNames[i]);
            var meshType = ListElement(itemFields[0]);
            for (var i = 1; i < 3; i++) if (ListElement(itemFields[i]) != meshType) throw new MissingMemberException("Land, Mountains and Grass hold different types");
            var blockType = ListElement(itemFields[3]);
            meshPlan = PlanOf(meshType);
            blockPlan = PlanOf(blockType);
            harmony.Patch(finish, postfix: new HarmonyMethod(typeof(OutlandLists), nameof(AfterFinish)));
            installed = true;
            state = "on";
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        // True until the first landscape of this scene is cleared; HeapGiveBack waits for it (at most 20 s).
        internal static bool Busy => installed && Builds == 0;

        private static Type ListElement(FieldInfo field)
        {
            if (!IsGeneric(field.FieldType, typeof(List<>))) throw new MissingMemberException(field.Name + " is not a List");
            return field.FieldType.GetGenericArguments()[0];
        }

        private static bool IsGeneric(Type type, Type definition) => type.IsGenericType && type.GetGenericTypeDefinition() == definition;

        private static Plan PlanOf(Type item)
        {
            if (item.IsValueType) throw new MissingMemberException(item.Name + " is a struct; its lists cannot be cleared in place");
            var plan = new Plan();
            for (var t = item; t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var ft = f.FieldType;
                    if (IsGeneric(ft, typeof(List<>))) { plan.Lists.Add(f); Capacity(ft); }
                    else if (ft.IsArray && IsGeneric(ft.GetElementType(), typeof(List<>))) { plan.ListArrays.Add(f); Capacity(ft.GetElementType()); }
                    else if (IsGeneric(ft, typeof(Dictionary<,>))) plan.Dictionaries.Add(f);
                }
            return plan;
        }

        private static PropertyInfo Capacity(Type listType)
        {
            if (!Capacities.TryGetValue(listType, out var p)) Capacities[listType] = p = Need(listType.GetProperty("Capacity"), "List.Capacity");
            return p;
        }

        // FinishBuild has run: its build is complete and CreateObjects has read the lists already.
        private static void AfterFinish(object __instance)
        {
            var build = lastBuild.GetValue(__instance);
            if (build == null || ReferenceEquals(build, cleared)) return;
            cleared = build;
            ++Builds;
            for (var i = 0; i < itemFields.Length; i++)
            {
                var items = (IList)itemFields[i].GetValue(build);
                if (items == null) continue;
                var plan = i < 3 ? meshPlan : blockPlan;
                foreach (var item in items)
                {
                    if (item == null) continue;
                    ++Items;
                    ClearItem(item, plan);
                }
            }
            Debug.Log("[LoadSpeed] saved: " + Summary());
        }

        private static void ClearItem(object item, Plan plan)
        {
            foreach (var f in plan.Lists) ClearList(f.GetValue(item));
            foreach (var f in plan.ListArrays)
            {
                var entries = (Array)f.GetValue(item);
                if (entries == null) continue;
                foreach (var entry in entries) ClearList(entry);
            }
            foreach (var f in plan.Dictionaries)
            {
                var dictionary = (IDictionary)f.GetValue(item);
                dictionary?.Clear();
            }
        }

        private static void ClearList(object list)
        {
            if (list == null) return;
            ((IList)list).Clear();
            Capacity(list.GetType()).SetValue(list, 0, null);
            ++Lists;
        }

        internal static void ClearScene()
        {
            cleared = null;
            Builds = Items = Lists = 0;
        }

        internal static string Summary() => installed
            ? $"outlandLists=on builds={Builds} items={Items} lists={Lists}"
            : "outlandLists=" + state;
    }
}
