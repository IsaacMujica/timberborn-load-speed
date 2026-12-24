using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;

namespace LoadSpeed
{
    // Shared engine for pictures whose normal-memory copy is freed after a load (TextureCopies, BundleTextures).
    // A freed picture keeps only its GPU copy. Its readers, writers, encoders and clones are sent to a replica, made by
    // the owner's make function from the file or the parked bytes. A replica that nobody wrote to is destroyed after 1 s.
    // A replica that was written to is kept while its picture lives, and an Apply of the picture uploads it.
    // Patched once: the first feature that calls Install patches everything; if that fails, both features stay stock.
    // shortcut: a patch that fails halfway leaves the earlier patches in place, upgrade by resolving everything first
    internal static class TextureReplicas
    {
        internal static long Made, Reads;
        private const float ReplicaSeconds = 1f;
        private static readonly string[] ReaderNames = { "GetPixel", "GetPixels", "GetPixels32", "GetPixelBilinear", "GetRawTextureData" };
        // Writers: a write to a freed picture goes to its replica. Compress is left stock.
        private static readonly string[] WriterNames = { "SetPixel", "SetPixels", "SetPixels32" };
        // Overloads with typed prefixes: no argument array and no MethodBase per call. Any other overload uses the generic prefix.
        private static readonly (string Name, Type[] Args, string Prefix)[] TypedPrefixes =
        {
            ("GetPixel", new[] { typeof(int), typeof(int) }, nameof(GetPixel2)),
            ("GetPixel", new[] { typeof(int), typeof(int), typeof(int) }, nameof(GetPixel3)),
            ("GetPixelBilinear", new[] { typeof(float), typeof(float) }, nameof(Bilinear2)),
            ("GetPixelBilinear", new[] { typeof(float), typeof(float), typeof(int) }, nameof(Bilinear3)),
            ("SetPixel", new[] { typeof(int), typeof(int), typeof(Color) }, nameof(SetPixel3)),
            ("SetPixel", new[] { typeof(int), typeof(int), typeof(Color), typeof(int) }, nameof(SetPixel4)),
            ("Apply", Type.EmptyTypes, nameof(Apply0)),
            ("Apply", new[] { typeof(bool) }, nameof(Apply1)),
            ("Apply", new[] { typeof(bool), typeof(bool) }, nameof(Apply2)),
        };
        private static bool attempted, ok, freeing;

        private sealed class Record
        {
            public Texture2D Texture;
            public float Made;
            public bool Written;
        }

        // Freed pictures and the function that makes their replica.
        private static readonly Dictionary<Texture2D, Func<Texture2D>> Makers = new Dictionary<Texture2D, Func<Texture2D>>(SlimVariants.ByReference.Instance);
        private static readonly Dictionary<Texture2D, Record> Records = new Dictionary<Texture2D, Record>(SlimVariants.ByReference.Instance);
        // Pictures a feature may free, and those written to before their free.
        private static readonly HashSet<Texture2D> Tracked = new HashSet<Texture2D>(SlimVariants.ByReference.Instance);
        private static readonly HashSet<Texture2D> Written = new HashSet<Texture2D>(SlimVariants.ByReference.Instance);

        internal static bool Install(Harmony harmony)
        {
            if (attempted) return ok;
            attempted = true;
            try
            {
                var imageType = Need(Types.ByName("UnityEngine.ImageConversion"), "UnityEngine.ImageConversion");
                var actions = new List<Action>();

                // Readers: one prefix per return type, typed __result as in FinalMeshes.
                var byType = new Dictionary<Type, HarmonyMethod>
                {
                    { typeof(Color), new HarmonyMethod(typeof(TextureReplicas), nameof(ReadColor)) { priority = int.MaxValue } },
                    { typeof(Color[]), new HarmonyMethod(typeof(TextureReplicas), nameof(ReadColors)) { priority = int.MaxValue } },
                    { typeof(Color32[]), new HarmonyMethod(typeof(TextureReplicas), nameof(ReadColor32s)) { priority = int.MaxValue } },
                    { typeof(byte[]), new HarmonyMethod(typeof(TextureReplicas), nameof(ReadBytes)) { priority = int.MaxValue } },
                };
                var writer = new HarmonyMethod(typeof(TextureReplicas), nameof(WriteFirst)) { priority = int.MaxValue };
                foreach (var m in typeof(Texture2D).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (m.IsGenericMethodDefinition) continue;
                    var typed = TypedPrefixes.FirstOrDefault(t => t.Name == m.Name && SameTypes(m, t.Args)).Prefix;
                    if (typed != null)
                    {
                        var typedMethod = new HarmonyMethod(typeof(TextureReplicas), typed) { priority = int.MaxValue };
                        actions.Add(() => harmony.Patch(m, prefix: typedMethod));
                        continue;
                    }
                    if (Array.IndexOf(WriterNames, m.Name) >= 0 && m.ReturnType == typeof(void)) { actions.Add(() => harmony.Patch(m, prefix: writer)); continue; }
                    if (Array.IndexOf(ReaderNames, m.Name) < 0) continue;
                    HarmonyMethod reader;
                    if (m.GetParameters().Any(p => p.ParameterType.IsByRef) || !byType.TryGetValue(m.ReturnType, out reader)) continue;
                    actions.Add(() => harmony.Patch(m, prefix: reader));
                }

                // Encoders: ImageConversion.EncodeTo*(Texture2D, ...) get the replica as their first argument.
                var encoder = new HarmonyMethod(typeof(TextureReplicas), nameof(EncodeFirst)) { priority = int.MaxValue };
                var encoders = 0;
                foreach (var m in imageType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    var ps = m.GetParameters();
                    if (!m.Name.StartsWith("EncodeTo", StringComparison.Ordinal) || ps.Length == 0 || ps[0].ParameterType != typeof(Texture2D)) continue;
                    ++encoders;
                    actions.Add(() => harmony.Patch(m, prefix: encoder));
                }
                if (encoders == 0) throw new MissingMethodException("ImageConversion.EncodeTo*(Texture2D) not found");

                // Clones: the first argument of each internal clone call is an Object passed by value.
                var clone = new HarmonyMethod(typeof(TextureReplicas), nameof(CloneFirst)) { priority = int.MaxValue };
                foreach (var name in new[] { "Internal_CloneSingle", "Internal_CloneSingleWithScene", "Internal_CloneSingleWithParams", "Internal_CloneSingleWithParent" })
                {
                    var found = typeof(UnityEngine.Object).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(x => x.Name == name).ToArray();
                    if (found.Length != 1) throw new MissingMethodException(name);
                    var first = found[0].GetParameters();
                    if (first.Length == 0 || first[0].ParameterType != typeof(UnityEngine.Object)) throw new MissingMethodException(name + " first parameter is not a by-value Object");
                    var method = found[0];
                    actions.Add(() => harmony.Patch(method, prefix: clone));
                }

                foreach (var action in actions) action();
                ok = true;
            }
            catch (Exception e)
            {
                ok = false;
                Debug.LogError("[LoadSpeed] texture replicas not installed, textures stay as they are: " + e);
            }
            return ok;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        private static bool SameTypes(MethodInfo m, Type[] args) => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(args);

        // Used by the sprite transpiler: the picture a sprite reads, as a readable copy when the picture is freed.
        internal static Texture2D ReadableTexture(Sprite sprite)
        {
            var texture = sprite.texture;
            return texture != null && IsFreed(texture) ? RecordFor(texture).Texture : texture;
        }

        // Frees a picture: its normal-memory copy goes, its GPU copy stays. The stock Apply is not intercepted here.
        internal static void Free(Texture2D texture, Func<Texture2D> make)
        {
            freeing = true;
            try { texture.Apply(false, true); }
            finally { freeing = false; }
            Makers[texture] = make;
        }

        internal static bool IsFreed(Texture2D texture) => texture != null && Makers.Count > 0 && Makers.ContainsKey(texture);

        // A picture a feature may free. A write made to it before its free is noted by IsWritten.
        internal static void Track(Texture2D texture)
        {
            if (texture != null) Tracked.Add(texture);
        }

        internal static bool IsWritten(Texture2D texture) => texture != null && Written.Contains(texture);

        // The picture is no longer ours: no replica, no free, no write note.
        internal static void Forget(Texture2D texture)
        {
            if (texture == null) return;
            Makers.Remove(texture);
            Tracked.Remove(texture);
            Written.Remove(texture);
            DestroyRecord(texture);
        }

        // Destroyed pictures leave every table, and their replicas are destroyed.
        internal static void Purge()
        {
            var dead = Makers.Keys.Where(t => t == null).ToList();
            foreach (var texture in dead) Makers.Remove(texture);
            Tracked.RemoveWhere(t => t == null);
            Written.RemoveWhere(t => t == null);
            foreach (var texture in Records.Keys.Where(t => t == null).ToList()) DestroyRecord(texture);
        }

        // Replicas that nobody wrote to are destroyed after 1 s; replicas of destroyed pictures at once.
        internal static void Tick()
        {
            if (Records.Count == 0) return;
            var now = Time.realtimeSinceStartup;
            var old = new List<Texture2D>();
            foreach (var pair in Records)
                if (pair.Key == null || (!pair.Value.Written && now - pair.Value.Made >= ReplicaSeconds)) old.Add(pair.Key);
            foreach (var texture in old) DestroyRecord(texture);
        }

        // Replicas nobody wrote to go; written ones stay while their pictures live.
        internal static void ClearScene()
        {
            Made = Reads = 0;
            var unwritten = Records.Where(pair => !pair.Value.Written).Select(pair => pair.Key).ToList();
            foreach (var texture in unwritten) DestroyRecord(texture);
        }

        // Equal raw bytes of two pictures. Used by the checks before a free.
        internal static bool SameRaw(NativeArray<byte> a, NativeArray<byte> b) => a.AsReadOnlySpan().SequenceEqual(b.AsReadOnlySpan());

        // The replica of a freed picture, made on first use. A make that throws is not recorded.
        private static Record RecordFor(Texture2D texture)
        {
            if (Records.TryGetValue(texture, out var record)) return record;
            var replica = Makers[texture]();
            record = new Record { Texture = replica, Made = Time.realtimeSinceStartup };
            Records[texture] = record;
            ++Made;
            return record;
        }

        private static void DestroyRecord(Texture2D texture)
        {
            if (!Records.TryGetValue(texture, out var record)) return;
            UnityEngine.Object.Destroy(record.Texture);
            Records.Remove(texture);
        }

        private static bool ReadColor(Texture2D __instance, MethodBase __originalMethod, object[] __args, ref Color __result)
        {
            if (!IsFreed(__instance)) return true;
            __result = (Color)Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadColors(Texture2D __instance, MethodBase __originalMethod, object[] __args, ref Color[] __result)
        {
            if (!IsFreed(__instance)) return true;
            __result = (Color[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadColor32s(Texture2D __instance, MethodBase __originalMethod, object[] __args, ref Color32[] __result)
        {
            if (!IsFreed(__instance)) return true;
            __result = (Color32[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        private static bool ReadBytes(Texture2D __instance, MethodBase __originalMethod, object[] __args, ref byte[] __result)
        {
            if (!IsFreed(__instance)) return true;
            __result = (byte[])Forward(__instance, __originalMethod, __args);
            return false;
        }

        // Calls the same Texture2D method on the replica. The replica is not freed, so this call is not intercepted again.
        private static object Forward(Texture2D texture, MethodBase original, object[] args)
        {
            ++Reads;
            var replica = RecordFor(texture).Texture;
            try { return original.Invoke(replica, args); }
            catch (TargetInvocationException e) { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
        }

        // Typed readers: the same method on the replica, with no argument array.
        private static bool GetPixel2(Texture2D __instance, int __0, int __1, ref Color __result)
        {
            if (!IsFreed(__instance)) return true;
            ++Reads;
            __result = RecordFor(__instance).Texture.GetPixel(__0, __1);
            return false;
        }

        private static bool GetPixel3(Texture2D __instance, int __0, int __1, int __2, ref Color __result)
        {
            if (!IsFreed(__instance)) return true;
            ++Reads;
            __result = RecordFor(__instance).Texture.GetPixel(__0, __1, __2);
            return false;
        }

        private static bool Bilinear2(Texture2D __instance, float __0, float __1, ref Color __result)
        {
            if (!IsFreed(__instance)) return true;
            ++Reads;
            __result = RecordFor(__instance).Texture.GetPixelBilinear(__0, __1);
            return false;
        }

        private static bool Bilinear3(Texture2D __instance, float __0, float __1, int __2, ref Color __result)
        {
            if (!IsFreed(__instance)) return true;
            ++Reads;
            __result = RecordFor(__instance).Texture.GetPixelBilinear(__0, __1, __2);
            return false;
        }

        // A write to a picture: a freed one is written through its replica (returned, and marked written); a tracked one is noted.
        private static Texture2D WriteTarget(Texture2D texture)
        {
            if (texture == null) return null;
            if (!IsFreed(texture))
            {
                if (Tracked.Contains(texture)) Written.Add(texture);
                return null;
            }
            var record = RecordFor(texture);
            record.Written = true;
            return record.Texture;
        }

        // Typed writers.
        private static bool SetPixel3(Texture2D __instance, int __0, int __1, Color __2)
        {
            var target = WriteTarget(__instance);
            if (target == null) return true;
            target.SetPixel(__0, __1, __2);
            return false;
        }

        private static bool SetPixel4(Texture2D __instance, int __0, int __1, Color __2, int __3)
        {
            var target = WriteTarget(__instance);
            if (target == null) return true;
            target.SetPixel(__0, __1, __2, __3);
            return false;
        }

        // Generic writers (SetPixels, SetPixels32): the same method on the replica.
        private static bool WriteFirst(Texture2D __instance, MethodBase __originalMethod, object[] __args)
        {
            var target = WriteTarget(__instance);
            if (target == null) return true;
            try { __originalMethod.Invoke(target, __args); }
            catch (TargetInvocationException e) { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
            return false;
        }

        // Apply of a freed picture: nothing is uploaded unless it was written; then the replica is uploaded and copied over.
        private static bool ApplyFreed(Texture2D texture, bool mipmaps)
        {
            if (freeing || !IsFreed(texture)) return true;
            if (!Records.TryGetValue(texture, out var record) || !record.Written) return false;
            record.Texture.Apply(mipmaps, false);
            Graphics.CopyTexture(record.Texture, texture);
            return false;
        }

        private static bool Apply0(Texture2D __instance) => ApplyFreed(__instance, true);

        private static bool Apply1(Texture2D __instance, bool __0) => ApplyFreed(__instance, __0);

        private static bool Apply2(Texture2D __instance, bool __0, bool __1) => ApplyFreed(__instance, __0);

        // Encoders read the replica instead of the freed picture.
        private static void EncodeFirst(ref Texture2D __0)
        {
            if (IsFreed(__0)) __0 = RecordFor(__0).Texture;
        }

        // Clone of a freed picture: the clone is made from its replica, uploaded so that it can be drawn.
        private static void CloneFirst(ref UnityEngine.Object __0)
        {
            var texture = __0 as Texture2D;
            if (!IsFreed(texture)) return;
            var replica = RecordFor(texture).Texture;
            replica.Apply(false, false);
            __0 = replica;
        }

        internal static string Summary() => ok
            ? $"textureReplicas=on replicas={Made} reads={Reads} freed={Makers.Count}"
            : "textureReplicas=stock";
    }
}
