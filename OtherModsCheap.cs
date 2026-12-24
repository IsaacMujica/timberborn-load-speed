using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // From a profile of a very large test save (self time folded into the nearest game or mod method).

    // More Mod Logs times every event handler and component call with two DateTime.Now reads; DateTime.Now looks up
    // the time-zone offset each time (5.6 s of the load). Its ErrorReporter methods read a clock built from
    // DateTime.UtcNow plus the local offset, refreshed every 10 s, so the times it logs and compares are the same.
    internal static class MoreModLogsClock
    {
        internal static bool Enabled = true;
        internal static int Patched;
        private static long offsetTicks, nextRefresh;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "MoreModLogs");
            if (assembly == null) { Debug.Log("[LoadSpeed] More Mod Logs not installed; clock stays stock"); return; }
            var now = AccessTools.PropertyGetter(typeof(DateTime), nameof(DateTime.Now));
            var targets = AccessTools.GetTypesFromAssembly(assembly)
                .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("ErrorReporter", StringComparison.Ordinal) && m.GetMethodBody() != null && !m.IsGenericMethodDefinition)
                .Where(m => PatchProcessor.ReadMethodBody(m).Any(i => Equals(i.Value, now))).ToList();
            foreach (var m in targets) { harmony.Patch(m, transpiler: new HarmonyMethod(typeof(MoreModLogsClock), nameof(Transpiler))); ++Patched; }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var now = AccessTools.PropertyGetter(typeof(DateTime), nameof(DateTime.Now));
            var fast = AccessTools.Method(typeof(MoreModLogsClock), nameof(Now));
            foreach (var i in code) { if (i.Calls(now)) i.operand = fast; yield return i; }
        }

        internal static DateTime Now()
        {
            var utc = DateTime.UtcNow.Ticks;
            if (utc >= nextRefresh)
            {
                offsetTicks = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).Ticks;
                nextRefresh = utc + TimeSpan.TicksPerSecond * 10;
            }
            return new DateTime(utc + offsetTicks, DateTimeKind.Local);
        }
    }

    // T3MP's EventBusFastDelegates.PreferTyped runs MakeGenericMethod and reflection Invoke for every subscription
    // made during the load (5.7 s). Same steps, with the generic wrapper factory built once per event type and called
    // through a delegate; it still passes the result to T3MP's own RememberHandler.
    internal static class T3mpWrapperCache
    {
        internal static bool Enabled = true;
        internal static long Calls;
        private static MethodInfo factory, remember;
        private static readonly Dictionary<MethodInfo, Type> EventTypes = new Dictionary<MethodInfo, Type>();
        private static readonly Dictionary<Type, Func<object, MethodInfo, Action<object>>> Factories = new Dictionary<Type, Func<object, MethodInfo, Action<object>>>();

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var type = Types.ByName("T3MP.Runtime.EventBusFastDelegates");
            if (type == null) { Debug.Log("[LoadSpeed] T3MP not installed; its event wrappers stay stock"); return; }
            var prefer = AccessTools.Method(type, "PreferTyped");
            factory = (MethodInfo)AccessTools.Field(type, "WrapperFactory").GetValue(null);
            remember = PatchProcessor.ReadMethodBody(prefer).Select(i => i.Value as MethodInfo).FirstOrDefault(m => m != null && m.Name == "RememberHandler");
            if (factory == null || remember == null) throw new MissingMethodException("T3MP WrapperFactory or RememberHandler not found");
            harmony.Patch(prefer, prefix: new HarmonyMethod(typeof(T3mpWrapperCache), nameof(Prefix)));
        }

        private static bool Prefix(object __1, MethodInfo __2, ref Action<object> __result)
        {
            if (!EventTypes.TryGetValue(__2, out var eventType)) EventTypes[__2] = eventType = __2.GetParameters()[0].ParameterType;
            if (!Factories.TryGetValue(eventType, out var make))
                Factories[eventType] = make = (Func<object, MethodInfo, Action<object>>)Delegate.CreateDelegate(typeof(Func<object, MethodInfo, Action<object>>), factory.MakeGenericMethod(eventType));
            var wrapper = make(__1, __2);
            remember.Invoke(null, new object[] { wrapper, __1, __2 });
            __result = wrapper;
            ++Calls;
            return false;
        }
    }

    // The game's mod asset providers (ModSystemFileProvider<T>.LoadAll, ModAssetBundleProvider.LoadAll) test every
    // cached asset key with key.StartsWith(path), a culture-aware comparison (6.3 s). Asset keys and paths are file
    // paths, so the test is made ordinal. With -loadSpeedVerify the culture-aware answer is computed too and any
    // difference is counted (and the culture-aware answer kept).
    internal static class OrdinalAssetPaths
    {
        internal static bool Enabled = true, Verify;
        internal static long Tests, Mismatches;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var any = 0;
            foreach (var name in new[] { "Timberborn.ModdingAssets.ModSystemFileProvider`1", "Timberborn.ModdingAssets.ModAssetBundleProvider" })
            {
                var provider = Types.ByName(name);
                foreach (var nested in provider?.GetNestedTypes(BindingFlags.NonPublic) ?? Type.EmptyTypes)
                {
                    if (!nested.Name.StartsWith("<LoadAll>", StringComparison.Ordinal)) continue;
                    // Harmony cannot patch an open generic type, so the iterator is closed over reference types that meet
                    // its constraints; Mono shares one body for all reference-type instances, so that patch covers them.
                    // The Tests count in the summary shows whether it took effect.
                    var closed = nested.IsGenericTypeDefinition ? nested.MakeGenericType(nested.GetGenericArguments().Select(Close).ToArray()) : nested;
                    var moveNext = AccessTools.Method(closed, "MoveNext");
                    harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(OrdinalAssetPaths), nameof(Transpiler)));
                    ++any;
                }
            }
            if (any == 0) throw new MissingMethodException("mod asset provider LoadAll iterators not found");
        }

        private static Type Close(Type parameter) =>
            parameter.GetGenericParameterConstraints().FirstOrDefault(c => c.IsClass && !c.ContainsGenericParameters) ?? typeof(object);

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var startsWith = AccessTools.Method(typeof(string), nameof(string.StartsWith), new[] { typeof(string) });
            var ordinal = AccessTools.Method(typeof(OrdinalAssetPaths), nameof(StartsWith));
            foreach (var i in code) { if (i.Calls(startsWith)) { i.opcode = OpCodes.Call; i.operand = ordinal; } yield return i; }
        }

        internal static bool StartsWith(string key, string path)
        {
            ++Tests;
            var fast = key.StartsWith(path, StringComparison.Ordinal);
            if (!Verify) return fast;
            var stock = key.StartsWith(path);
            if (stock != fast) ++Mismatches;
            return stock;
        }

        internal static string Summary() => $"assetPathTests={Tests} assetPathMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";
    }
}
