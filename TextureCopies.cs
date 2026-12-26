using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Timberborn.TextureOperations;
using UnityEngine;
using UnityEngine.Profiling;

namespace LoadSpeed
{
    // Memory work (mod textures). The game reads a mod's picture file into normal memory, uploads it to the graphics
    // card and keeps the normal-memory copy for the whole session. After a load each such picture is freed (through
    // TextureReplicas: its normal-memory copy goes, readers get a replica). A replica is made by the same TextureFactory with
    // the same TextureSettings from the same file. The settings are taken from ModTextureSettingLoader.Load by file path.
    // Before the first free of a session, and of each format and mip count, a replica is made and its raw bytes must equal
    // the picture's raw bytes; otherwise that picture is kept. A picture written to before its free is dropped.
    internal static class TextureCopies
    {
        internal static bool Enabled = true;
        // 0.17.14: pictures queued when InstantiateEntities returns are freed then, not after the load
        internal static bool Early = true;
        internal static long Noted, Unnoted, Freed, Checks, Kept, Changed;
        internal static double FreedMB;
        private const double MB = 1024.0 * 1024.0, BudgetMs = 3.0;
        private const int FullChecks = 20, MaxKept = 3;

        private sealed class Entry
        {
            public string Path;
            public TextureFactory Factory;
            public TextureSettings Options;
            public bool FromSprite;
        }

        private static readonly Dictionary<Texture2D, Entry> Entries = new Dictionary<Texture2D, Entry>(SlimVariants.ByReference.Instance);
        // Settings of the last Load of each file, keyed by the full path.
        private static readonly Dictionary<string, TextureSettings> SettingsByPath = new Dictionary<string, TextureSettings>();
        private static readonly Queue<Texture2D> Waiting = new Queue<Texture2D>();
        private static readonly HashSet<string> Layouts = new HashSet<string>();
        private static FieldInfo textureFactory, spriteFactory;
        private static MethodInfo spriteTextureGetter, readableTexture;
        private static Func<object, FileInfo> textureFile, spriteFile;
        // stock (not installed), on, unsupported (a check failed or kept too many pictures)
        private static string state = "stock";
        private static bool installed, afterLoad, making, passOpen, passDone;
        private static bool earlyRan;
        private static long loggedFreed, earlyFreed;
        private static double earlyMs;
        private static MemoryReading.Snapshot passBefore, passAfter;
        internal static long EarlyFreed => earlyFreed;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every member is resolved before the first patch, so a changed game leaves this switch stock.
            var textureConverter = Need(Types.ByName("Timberborn.ModdingAssets.ModTextureConverter"), "ModTextureConverter");
            var spriteConverter = Need(Types.ByName("Timberborn.ModdingAssets.ModSpriteConverter"), "ModSpriteConverter");
            var loader = Need(Types.ByName("Timberborn.ModdingAssets.ModTextureSettingLoader"), "ModTextureSettingLoader");
            var texTry = Need(AccessTools.Method(textureConverter, "TryConvert"), "ModTextureConverter.TryConvert");
            var spriteTry = Need(AccessTools.Method(spriteConverter, "TryConvert"), "ModSpriteConverter.TryConvert");
            var texReset = Need(AccessTools.Method(textureConverter, "Reset", Type.EmptyTypes), "ModTextureConverter.Reset");
            var spriteReset = Need(AccessTools.Method(spriteConverter, "Reset", Type.EmptyTypes), "ModSpriteConverter.Reset");
            var load = Need(AccessTools.Method(loader, "Load"), "ModTextureSettingLoader.Load");
            var resizer = Need(Types.ByName("Timberborn.SpriteOperations.SpriteResizer"), "SpriteResizer");
            var resize = Need(AccessTools.Method(resizer, "CreateResizedTexture"), "SpriteResizer.CreateResizedTexture");
            var loadAll = Need(AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll"), "SingletonLifecycleService.LoadAll");
            spriteTextureGetter = Need(typeof(Sprite).GetProperty("texture")?.GetGetMethod(), "Sprite.texture getter");
            readableTexture = Need(AccessTools.Method(typeof(TextureReplicas), nameof(TextureReplicas.ReadableTexture)), "TextureReplicas.ReadableTexture");
            // TryConvert(OrderedFile, string, SerializedObject, out Texture2D or Sprite)
            var texParams = texTry.GetParameters();
            var spriteParams = spriteTry.GetParameters();
            if (texParams.Length != 4 || texParams[3].ParameterType != typeof(Texture2D).MakeByRefType()) throw new MissingMethodException("ModTextureConverter.TryConvert signature");
            if (spriteParams.Length != 4 || spriteParams[3].ParameterType != typeof(Sprite).MakeByRefType()) throw new MissingMethodException("ModSpriteConverter.TryConvert signature");
            var loadParams = load.GetParameters();
            if (loadParams.Length < 1 || loadParams[0].ParameterType != typeof(FileInfo) || load.ReturnType != typeof(TextureSettings)) throw new MissingMethodException("ModTextureSettingLoader.Load signature");
            if (spriteTextureGetter.ReturnType != typeof(Texture2D)) throw new MissingMemberException("Sprite.texture type");
            textureFile = FileGetter(texParams[0].ParameterType);
            spriteFile = FileGetter(spriteParams[0].ParameterType);
            textureFactory = FactoryField(textureConverter);
            spriteFactory = FactoryField(spriteConverter);

            if (!TextureReplicas.Install(harmony))
            {
                Debug.LogError("[LoadSpeed] texture copies: texture replicas not available, pictures stay as they are");
                return;
            }
            harmony.Patch(texTry, postfix: new HarmonyMethod(typeof(TextureCopies), nameof(NoteTexture)));
            harmony.Patch(spriteTry, postfix: new HarmonyMethod(typeof(TextureCopies), nameof(NoteSprite)));
            harmony.Patch(texReset, prefix: new HarmonyMethod(typeof(TextureCopies), nameof(ForgetTextures)));
            harmony.Patch(spriteReset, prefix: new HarmonyMethod(typeof(TextureCopies), nameof(ForgetSprites)));
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(TextureCopies), nameof(RememberSettings)));
            harmony.Patch(resize, transpiler: new HarmonyMethod(typeof(TextureCopies), nameof(SpriteSource)));
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(TextureCopies), nameof(EndLoad)));
            installed = true;
            state = "on";
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        private static FieldInfo FactoryField(Type owner)
        {
            var field = Need(AccessTools.Field(owner, "_textureFactory"), owner.Name + "._textureFactory");
            if (field.FieldType != typeof(TextureFactory)) throw new MissingFieldException(owner.Name + "._textureFactory is not TextureFactory");
            return field;
        }

        private static Func<object, FileInfo> FileGetter(Type orderedFile)
        {
            var file = Need(AccessTools.Property(orderedFile, "File"), "OrderedFile.File");
            if (file.PropertyType != typeof(FileInfo)) throw new MissingMemberException("OrderedFile.File is not FileInfo");
            var ordered = Expression.Parameter(typeof(object), "ordered");
            return Expression.Lambda<Func<object, FileInfo>>(Expression.Property(Expression.Convert(ordered, orderedFile), file), ordered).Compile();
        }

        // Settings of a file, from the Load that the converter made just before its TryConvert.
        private static void RememberSettings(FileInfo __0, TextureSettings __result)
        {
            if (__0 != null && __result != null) SettingsByPath[__0.FullName] = __result;
        }

        private static void NoteTexture(object __instance, object __0, ref Texture2D __3, bool __result)
        {
            if (!__result || __3 == null || making) return;
            try { Note(__3, textureFile(__0), (TextureFactory)textureFactory.GetValue(__instance), false); }
            catch (Exception e) { Debug.LogError("[LoadSpeed] texture copies: picture not noted: " + e); }
        }

        private static void NoteSprite(object __instance, object __0, ref Sprite __3, bool __result)
        {
            if (!__result || __3 == null || __3.texture == null || making) return;
            try { Note(__3.texture, spriteFile(__0), (TextureFactory)spriteFactory.GetValue(__instance), true); }
            catch (Exception e) { Debug.LogError("[LoadSpeed] texture copies: sprite picture not noted: " + e); }
        }

        // A picture is noted only with its file, its factory and the settings of its file. Anything else stays stock.
        private static void Note(Texture2D texture, FileInfo file, TextureFactory factory, bool fromSprite)
        {
            if (file == null || factory == null || Entries.ContainsKey(texture)) return;
            if (!SettingsByPath.TryGetValue(file.FullName, out var options)) { ++Unnoted; return; }
            Entries[texture] = new Entry { Path = file.FullName, Factory = factory, Options = options, FromSprite = fromSprite };
            TextureReplicas.Track(texture);
            Waiting.Enqueue(texture);
            ++Noted;
        }

        // The converter destroys its own pictures on Reset: only the entries it noted go. Queued pictures without an entry are skipped in Tick.
        private static void ForgetTextures() => ForgetWhere(false);

        private static void ForgetSprites() => ForgetWhere(true);

        private static void ForgetWhere(bool fromSprite)
        {
            var doomed = new List<Texture2D>();
            foreach (var pair in Entries)
                if (pair.Value.FromSprite == fromSprite) doomed.Add(pair.Key);
            foreach (var texture in doomed)
            {
                TextureReplicas.Forget(texture);
                Entries.Remove(texture);
            }
        }

        // Makes the replica of a picture the way the converter made it: same factory, same settings, same file.
        private static Func<Texture2D> Maker(Entry entry) => () =>
        {
            Texture2D texture = null;
            making = true;
            try
            {
                var bytes = File.ReadAllBytes(entry.Path);
                if (!entry.Factory.TryCreateTexture(entry.Options, bytes, out texture) || texture == null)
                    throw new InvalidDataException("the texture factory did not make a picture from " + entry.Path);
                return texture;
            }
            catch (Exception e)
            {
                Debug.LogError("[LoadSpeed] texture copies: " + entry.Path + " could not be read again: " + e);
                throw;
            }
            finally { making = false; }
        };

        // Sprite.texture is read once in CreateResizedTexture. It goes through TextureReplicas.ReadableTexture, so a freed picture gives its replica.
        // Any other count leaves the method as it is.
        private static IEnumerable<CodeInstruction> SpriteSource(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var reads = list.Where(i => (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && Equals(i.operand, spriteTextureGetter)).ToList();
            if (reads.Count != 1)
            {
                Debug.LogError("[LoadSpeed] texture copies: sprite reads in CreateResizedTexture: " + reads.Count + " (expected 1), left stock");
                return list;
            }
            reads[0].opcode = OpCodes.Call;
            reads[0].operand = readableTexture;
            return list;
        }

        // Used by BundleTextures: a picture tracked here is never handled there.
        internal static bool Tracks(Texture2D texture) => Entries.ContainsKey(texture);

        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) afterLoad = true;
            return __exception;
        }

        // Called every frame from GraphCheck: frees the pictures waiting, for up to 3 ms per frame.
        internal static void Tick()
        {
            if (!afterLoad || Waiting.Count == 0) return;
            if (state != "on") { Waiting.Clear(); return; }
            if (!passOpen && !passDone) { passOpen = true; passBefore = MemoryReading.Take(); }
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (Waiting.Count > 0 && state == "on")
            {
                Handle(Waiting.Dequeue());
                if (Spent(start) > BudgetMs) break;
            }
            if (state != "on") Waiting.Clear();
            if (Waiting.Count == 0 && passOpen) { passOpen = false; passDone = true; passAfter = MemoryReading.Take(); }
            if (Waiting.Count == 0 && Freed > loggedFreed) { loggedFreed = Freed; Debug.Log("[LoadSpeed] saved: " + Summary()); }
        }

        // One queued picture: a picture without an entry is skipped, a written one is dropped, any other is freed.
        private static void Handle(Texture2D texture)
        {
            if (!Entries.TryGetValue(texture, out var entry)) return;
            if (texture == null) { Entries.Remove(texture); return; }
            if (TextureReplicas.IsWritten(texture)) { ++Changed; Drop(texture); }
            else if (!texture.isReadable) Drop(texture);
            else FreeOne(texture, entry);
        }

        // Postfix of WorldEntitiesLoader.InstantiateEntities (through EarlyFree): the pictures queued by then are freed, with no time budget.
        // Once per load. Does not set afterLoad, passOpen or passDone: Tick still runs the normal pass after the load.
        internal static void EarlyPass()
        {
            try
            {
                if (!installed || !Enabled || !Early || state != "on" || earlyRan || Waiting.Count == 0) return;
                earlyRan = true;
                var before = MemoryReading.Take();
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var freedBefore = Freed;
                var count = Waiting.Count;
                for (var i = 0; i < count && Waiting.Count > 0 && state == "on"; i++) Handle(Waiting.Dequeue());
                if (state != "on") Waiting.Clear();
                earlyFreed = Freed - freedBefore;
                earlyMs = Spent(start);
                Debug.Log("[LoadSpeed] texture copies early: freed=" + earlyFreed + " ms=" + earlyMs.ToString("F0", CultureInfo.InvariantCulture) + " " + MemoryReading.Format(before, MemoryReading.Take()));
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] texture copies: early pass stopped: " + e.Message); }
        }

        private static void Drop(Texture2D texture)
        {
            Entries.Remove(texture);
            TextureReplicas.Forget(texture);
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        private static void FreeOne(Texture2D texture, Entry entry)
        {
            var layout = texture.format + "|" + texture.mipmapCount;
            var newLayout = !Layouts.Contains(layout);
            if ((Checks < FullChecks || newLayout) && !Check(texture, entry)) return;
            if (newLayout) Layouts.Add(layout);
            var before = Profiler.GetRuntimeMemorySizeLong(texture);
            TextureReplicas.Free(texture, Maker(entry));
            ++Freed;
            FreedMB += (before - Profiler.GetRuntimeMemorySizeLong(texture)) / MB;
        }

        // A replica made the way the converter makes pictures must have the same raw bytes. Different bytes keep the picture.
        // A failure stops freeing for the session and is logged; nothing is thrown into the game's Update.
        private static bool Check(Texture2D texture, Entry entry)
        {
            ++Checks;
            Texture2D replica = null;
            try
            {
                replica = Maker(entry)();
                if (TextureReplicas.SameRaw(texture.GetRawTextureData<byte>(), replica.GetRawTextureData<byte>())) return true;
                ++Kept;
                if (Kept >= MaxKept) state = "unsupported";
                Debug.LogWarning("[LoadSpeed] texture copies: " + entry.Path + " kept, replica bytes differ (kept=" + Kept + ")");
                return false;
            }
            catch (Exception e)
            {
                state = "unsupported";
                Debug.LogError("[LoadSpeed] texture copies: check failed for " + entry.Path + ", no more pictures freed this session: " + e);
                return false;
            }
            finally
            {
                if (replica != null) UnityEngine.Object.Destroy(replica);
            }
        }

        // True while a pass is queued or running; UnityGiveBack waits for it.
        internal static bool Busy => state == "on" && (passOpen || Waiting.Count > 0);

        internal static void ClearScene()
        {
            // Entries and the queue stay: a freed picture must still be readable after the scene unloads.
            // Checks and Kept are session counts and stay too.
            afterLoad = false;
            Noted = Unnoted = Freed = Changed = 0;
            loggedFreed = 0;
            FreedMB = 0;
            passOpen = passDone = false;
            earlyRan = false;
            earlyFreed = 0;
            earlyMs = 0;
        }

        private static string PassText() => passDone ? MemoryReading.Format(passBefore, passAfter) : "pass=" + (passOpen ? "open" : "none");

        internal static string Summary() => installed
            ? $"textureCopies={state} noted={Noted} unnoted={Unnoted} freed={Freed} freedMB={FreedMB.ToString("F1", CultureInfo.InvariantCulture)} checks={Checks} kept={Kept} changed={Changed} early={(Early ? "on" : "off")} earlyFreed={earlyFreed} earlyMs={earlyMs.ToString("F0", CultureInfo.InvariantCulture)} {PassText()}"
            : "textureCopies=stock";
    }
}
