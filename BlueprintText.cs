using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using Timberborn.BlueprintSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (blueprints). After a load the JSON text of every blueprint stays in memory (about 183 MB): the
    // bundles hold it in Jsons, and the assets hold it in _content, often as the very same string object. Here the long
    // texts are compressed on a background task, then swapped for packed entries on the main thread. Every reader in the
    // game and in other mods goes through the getters get_Jsons and get_Content, which unpack a text each time it is asked
    // for; the unpacked text is not kept.
    internal static class BlueprintText
    {
        internal static bool Enabled = true;
        internal static long TextsPacked, TextReads, TextMismatches, TextFailures, TextCallers;
        internal static double TextMB, PackedMB;
        private const int MinLength = 512;
        private const double MB = 1024.0 * 1024.0;
        // One strict encoding for both directions: text that is not valid UTF-16 fails here and is kept as it is.
        private static readonly Encoding Strict = new UTF8Encoding(false, true);
        private static readonly string[] CallerAssemblies = { "Timberborn.BlueprintSystem", "Timberborn.GameFactionSystem", "Timberborn.BlueprintUISystem" };
        private static bool installed;
        private static AccessTools.FieldRef<BlueprintFileBundle, ImmutableArray<string>> jsonsRef;
        private static AccessTools.FieldRef<BlueprintAsset, string> contentRef;
        // Bundles seen by BlueprintSourceService.Add since the last scene clear; packed at the end of the next LoadAll.
        private static readonly HashSet<BlueprintFileBundle> Noted = new HashSet<BlueprintFileBundle>(SlimVariants.ByReference.Instance);
        // Packed bundles (per entry; null where the entry is packed) and packed assets. Weak keys: no entry outlives its object.
        private static readonly ConditionalWeakTable<object, Packed[]> Bundles = new ConditionalWeakTable<object, Packed[]>();
        // Kept across scene clears: an asset's text stays packed for as long as the asset lives.
        private static readonly ConditionalWeakTable<object, Packed> Assets = new ConditionalWeakTable<object, Packed>();
        // The batch in progress; null when idle or after ClearScene, whose result is then ignored when it arrives.
        private static Task<Batch> running;
        private static List<(BlueprintFileBundle bundle, string[] texts)> pendingBundles;
        private static List<(BlueprintAsset asset, string text)> pendingAssets;

        private sealed class Packed
        {
            public readonly byte[] Data;
            public readonly int Length;
            public Packed(byte[] data, int length) { Data = data; Length = length; }
        }

        private sealed class Batch
        {
            public Dictionary<string, Packed> Items;
            public long Mismatches, Failures;
        }

        // Every member is resolved before the first patch, so a changed game leaves this switch stock.
        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var jsonsGet = Need(AccessTools.PropertyGetter(typeof(BlueprintFileBundle), "Jsons"), "BlueprintFileBundle.Jsons");
            var contentGet = Need(AccessTools.PropertyGetter(typeof(BlueprintAsset), "Content"), "BlueprintAsset.Content");
            var setContent = Need(AccessTools.Method(typeof(BlueprintAsset), "SetContent"), "BlueprintAsset.SetContent");
            var add = Need(AccessTools.Method(typeof(BlueprintSourceService), "Add"), "BlueprintSourceService.Add");
            var loadAll = Need(AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll"), "SingletonLifecycleService.LoadAll");
            jsonsRef = Need(AccessTools.FieldRefAccess<BlueprintFileBundle, ImmutableArray<string>>("<Jsons>k__BackingField"), "BlueprintFileBundle.<Jsons>k__BackingField");
            contentRef = Need(AccessTools.FieldRefAccess<BlueprintAsset, string>("_content"), "BlueprintAsset._content");
            // Found before anything is patched: fewer than 5 callers means the game is not the one this was written for.
            var callers = FindCallers(jsonsGet, contentGet);
            if (callers.Count < 5) throw new InvalidOperationException("only " + callers.Count + " callers of the blueprint text getters found, expected at least 5");
            harmony.Patch(add, postfix: new HarmonyMethod(typeof(BlueprintText), nameof(AddPostfix)));
            harmony.Patch(jsonsGet, postfix: new HarmonyMethod(typeof(BlueprintText), nameof(JsonsPostfix)));
            harmony.Patch(contentGet, postfix: new HarmonyMethod(typeof(BlueprintText), nameof(ContentPostfix)));
            // A caller compiled with the getter inlined reads the emptied field; an identity transpiler makes Mono compile it again.
            foreach (var caller in callers) harmony.Patch(caller, transpiler: new HarmonyMethod(typeof(BlueprintText), nameof(Identity)));
            TextCallers = callers.Count;
            harmony.Patch(setContent, prefix: new HarmonyMethod(typeof(BlueprintText), nameof(SetContentPrefix)));
            // Last: the other finalizers of LoadAll run first, so the texts packed are the ones that stay.
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(BlueprintText), nameof(EndLoad)) { priority = Priority.Last });
            installed = true;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        // True while a packing batch runs; the frame-time pass in HeapGiveBack waits for it.
        internal static bool Busy => running != null;

        private static IEnumerable<CodeInstruction> Identity(IEnumerable<CodeInstruction> code) => code;

        // Methods with a body in the three assemblies (nested types included) whose IL calls one of the two getters.
        private static List<MethodBase> FindCallers(MethodInfo jsonsGet, MethodInfo contentGet)
        {
            var types = new HashSet<Type>();
            foreach (var name in CallerAssemblies)
            {
                var assembly = LoadedAssembly(name);
                if (assembly == null) continue;
                Type[] top;
                try { top = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { top = Array.FindAll(e.Types, t => t != null); }
                foreach (var type in top) AddWithNested(type, types);
            }
            var found = new List<MethodBase>();
            foreach (var type in types)
                foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (method.IsAbstract || method.GetMethodBody() == null) continue;
                    if (CallsGetter(method, jsonsGet, contentGet)) found.Add(method);
                }
            return found;
        }

        // Token cache for non-generic callers: (module, token) -> the token is one of the two getters. Generic callers are not cached.
        private static readonly Dictionary<(Module, int), bool> TokenCache = new Dictionary<(Module, int), bool>();

        // Raw IL scan, not PatchProcessor.ReadMethodBody: that throws NotSupportedException on generic methods and on methods of
        // generic types. A call (0x28) or callvirt (0x6F) is followed by a 4-byte token; only method tokens (table 0x06 or 0x0A)
        // are resolved. Bytes that only look like a call do not resolve and are skipped.
        private static bool CallsGetter(MethodBase method, MethodInfo jsonsGet, MethodInfo contentGet)
        {
            var il = method.GetMethodBody().GetILAsByteArray();
            for (var i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28 && il[i] != 0x6F) continue;
                var token = BitConverter.ToInt32(il, i + 1);
                var table = (uint)token >> 24;
                if (table != 0x06 && table != 0x0A) continue;
                if (IsGetterToken(method, token, jsonsGet, contentGet)) return true;
            }
            return false;
        }

        private static bool IsGetterToken(MethodBase method, int token, MethodInfo jsonsGet, MethodInfo contentGet)
        {
            var generic = method.IsGenericMethod || (method.DeclaringType != null && method.DeclaringType.IsGenericType);
            var key = (method.Module, token);
            if (!generic && TokenCache.TryGetValue(key, out var cached)) return cached;
            var target = ResolveCall(method, token);
            var hit = target != null && (SameMethod(target, jsonsGet) || SameMethod(target, contentGet));
            // A patch cannot recompile an open generic method, so the switch stays stock.
            if (hit && method.ContainsGenericParameters) throw new InvalidOperationException("blueprint text caller has generic parameters and cannot be patched: " + target);
            if (!generic) TokenCache[key] = hit;
            return hit;
        }

        // Null for bytes that only look like a call.
        private static MethodBase ResolveCall(MethodBase method, int token)
        {
            try
            {
                var typeArgs = method.DeclaringType != null && method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
                var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
                return method.Module.ResolveMethod(token, typeArgs, methodArgs);
            }
            catch (Exception e) when (e is ArgumentException || e is BadImageFormatException || e is TypeLoadException || e is MissingMethodException || e is FileNotFoundException)
            {
                return null;
            }
        }

        private static bool SameMethod(MethodBase a, MethodBase b) => a.MetadataToken == b.MetadataToken && a.Module == b.Module;

        private static void AddWithNested(Type type, HashSet<Type> into)
        {
            if (!into.Add(type)) return;
            foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) AddWithNested(nested, into);
        }

        private static Assembly LoadedAssembly(string name)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) if (a.GetName().Name == name) return a;
            try { return Assembly.Load(name); }
            catch (Exception) { return null; }
        }

        private static void AddPostfix(BlueprintFileBundle __1)
        {
            if (__1 != null) Noted.Add(__1);
        }

        // Unpacks the whole array: entries that are packed are read from the table, the others are returned as they are.
        private static void JsonsPostfix(BlueprintFileBundle __instance, ref ImmutableArray<string> __result)
        {
            if (!Bundles.TryGetValue(__instance, out var packed)) return;
            try
            {
                var entries = new string[__result.Length];
                for (var i = 0; i < entries.Length; i++) entries[i] = packed[i] != null ? Unpack(packed[i]) : __result[i];
                __result = ImmutableArray.Create(entries);
                ++TextReads;
            }
            catch (Exception e)
            {
                ++TextFailures;
                Debug.LogError("[LoadSpeed] blueprint text could not be unpacked: " + e);
                throw;
            }
        }

        private static void ContentPostfix(BlueprintAsset __instance, ref string __result)
        {
            if (!Assets.TryGetValue(__instance, out var packed)) return;
            try
            {
                __result = Unpack(packed);
                ++TextReads;
            }
            catch (Exception e)
            {
                ++TextFailures;
                Debug.LogError("[LoadSpeed] blueprint text could not be unpacked: " + e);
                throw;
            }
        }

        private static void SetContentPrefix(BlueprintAsset __instance) => Assets.Remove(__instance);

        // Runs after the load; an exception from the load is returned unchanged and nothing is packed then.
        private static Exception EndLoad(Exception __exception)
        {
            if (__exception != null || !Enabled) return __exception;
            try { Collect(); }
            catch (Exception e) { ++TextFailures; Debug.LogError("[LoadSpeed] blueprint text not packed, stock kept: " + e); }
            return __exception;
        }

        // Reads the texts on the main thread, so the task gets plain strings only. Bundles noted while a batch is still running
        // stay noted for the next load.
        private static void Collect()
        {
            if (running != null) return;
            var distinct = new HashSet<string>(SlimVariants.ByReference.Instance);
            var bundleList = new List<(BlueprintFileBundle, string[])>();
            foreach (var bundle in Noted)
            {
                if (Bundles.TryGetValue(bundle, out _)) continue;
                var raw = jsonsRef(bundle);
                if (raw.IsDefault) continue;
                var texts = new string[raw.Length];
                raw.CopyTo(texts);
                foreach (var text in texts)
                    if (text != null && text.Length >= MinLength) distinct.Add(text);
                bundleList.Add((bundle, texts));
            }
            var assetList = new List<(BlueprintAsset, string)>();
            foreach (var found in Resources.FindObjectsOfTypeAll(typeof(BlueprintAsset)))
            {
                var asset = (BlueprintAsset)found;
                if (asset == null || Assets.TryGetValue(asset, out _)) continue;
                var text = contentRef(asset);
                if (text == null || text.Length < MinLength) continue;
                distinct.Add(text);
                assetList.Add((asset, text));
            }
            Noted.Clear();
            if (distinct.Count == 0) return;
            var batchTexts = new List<string>(distinct);
            pendingBundles = bundleList;
            pendingAssets = assetList;
            running = Task.Run(() => Compress(batchTexts));
        }

        // Called every frame from GraphCheck. Swaps the texts in once the batch is done.
        internal static void Tick()
        {
            if (running == null || !running.IsCompleted) return;
            var task = running;
            var bundleList = pendingBundles;
            var assetList = pendingAssets;
            running = null;
            pendingBundles = null;
            pendingAssets = null;
            try
            {
                if (task.IsFaulted) { ++TextFailures; Debug.LogError("[LoadSpeed] blueprint text packing failed: " + task.Exception); return; }
                Swap(task.Result, bundleList, assetList);
            }
            catch (Exception e)
            {
                ++TextFailures;
                Debug.LogError("[LoadSpeed] blueprint text swap failed, stock kept: " + e);
            }
        }

        // Background task: plain strings in, packed texts out. No Unity objects here.
        private static Batch Compress(List<string> texts)
        {
            var batch = new Batch { Items = new Dictionary<string, Packed>(SlimVariants.ByReference.Instance) };
            foreach (var text in texts)
            {
                try
                {
                    var data = Deflate(text);
                    if (Inflate(data) != text) { ++batch.Mismatches; continue; }
                    batch.Items[text] = new Packed(data, text.Length);
                }
                catch (Exception)
                {
                    ++batch.Failures;
                }
            }
            return batch;
        }

        // Main thread. A bundle or asset is swapped only if it still holds the same string objects that were compressed.
        private static void Swap(Batch batch, List<(BlueprintFileBundle bundle, string[] texts)> bundleList, List<(BlueprintAsset asset, string text)> assetList)
        {
            TextMismatches += batch.Mismatches;
            TextFailures += batch.Failures;
            foreach (var pair in batch.Items)
            {
                ++TextsPacked;
                TextMB += pair.Key.Length * 2.0 / MB;
                PackedMB += pair.Value.Data.Length / MB;
            }
            foreach (var (bundle, texts) in bundleList)
            {
                var raw = jsonsRef(bundle);
                if (raw.IsDefault || raw.Length != texts.Length || !SameStrings(raw, texts)) continue;
                var entries = new string[texts.Length];
                var packed = new Packed[texts.Length];
                var any = false;
                for (var i = 0; i < texts.Length; i++)
                {
                    if (texts[i] != null && batch.Items.TryGetValue(texts[i], out var p)) { packed[i] = p; any = true; }
                    else entries[i] = texts[i];
                }
                if (!any) continue;
                Bundles.AddOrUpdate(bundle, packed);
                jsonsRef(bundle) = ImmutableArray.Create(entries);
            }
            foreach (var (asset, text) in assetList)
            {
                if (!ReferenceEquals(contentRef(asset), text) || !batch.Items.TryGetValue(text, out var p)) continue;
                Assets.AddOrUpdate(asset, p);
                contentRef(asset) = null;
            }
            Debug.Log("[LoadSpeed] saved: " + Summary());
        }

        private static bool SameStrings(ImmutableArray<string> raw, string[] texts)
        {
            for (var i = 0; i < texts.Length; i++)
                if (!ReferenceEquals(raw[i], texts[i])) return false;
            return true;
        }

        private static string Unpack(Packed packed)
        {
            var text = Inflate(packed.Data);
            if (text.Length != packed.Length) throw new InvalidDataException($"unpacked blueprint text has {text.Length} characters, expected {packed.Length}");
            return text;
        }

        private static byte[] Deflate(string text)
        {
            var raw = Strict.GetBytes(text);
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, System.IO.Compression.CompressionLevel.Fastest, true)) deflate.Write(raw, 0, raw.Length);
                return output.ToArray();
            }
        }

        private static string Inflate(byte[] data)
        {
            using (var input = new MemoryStream(data))
            using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                inflate.CopyTo(output);
                return Strict.GetString(output.GetBuffer(), 0, (int)output.Length);
            }
        }

        internal static void ClearScene()
        {
            // Stops waiting for a running batch: its result is dropped when it arrives. Packed bundles stay in the weak table
            // (they survive as long as the bundle object lives); the assets table is kept.
            running = null;
            pendingBundles = null;
            pendingAssets = null;
            Noted.Clear();
            TextsPacked = TextReads = TextMismatches = TextFailures = 0;
            TextMB = PackedMB = 0;
        }

        internal static string Summary() => installed
            ? $"blueprintText=packed texts={TextsPacked} textMB={TextMB.ToString("F1", CultureInfo.InvariantCulture)} packedMB={PackedMB.ToString("F1", CultureInfo.InvariantCulture)} textReads={TextReads} textMismatches={TextMismatches} textFailures={TextFailures} textCallers={TextCallers}"
            : "blueprintText=stock";
    }
}
