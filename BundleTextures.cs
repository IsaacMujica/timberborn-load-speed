using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Profiling;

namespace LoadSpeed
{
    // Memory work (bundle textures). Compressed pictures from asset bundles (BC7, DXT1, DXT5, BC4, BC5, BC6H) keep
    // a normal-memory copy of their data for the whole session (304 MB in a very large test city). After a load, each such
    // texture's raw data is written to one temporary file and then freed through TextureReplicas. Readers get a replica made
    // from the bytes read back from that file. Before the first free of a session, and of each format and mip count, the
    // parked bytes are read back, a replica is made, and its raw bytes must equal the texture's raw bytes; otherwise that
    // texture is kept. Sprite textures are left out, because the game's SpriteResizer reads them.
    // shortcut: the bytes of a destroyed texture stay in the file and their space is not reused, upgrade if the file gets large
    internal static class BundleTextures
    {
        internal static bool Enabled = true;
        internal static long Seen, Freed, Checks, Kept, Changed, loggedFreed;
        internal static double FreedMB;
        private const double MB = 1024.0 * 1024.0, BudgetMs = 3.0;
        private const int FullChecks = 20, MaxKept = 3;
        private const long MinBytes = 64 * 1024;
        private static readonly HashSet<TextureFormat> Formats = new HashSet<TextureFormat> { TextureFormat.BC7, TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC4, TextureFormat.BC5, TextureFormat.BC6H };

        private sealed class Entry
        {
            public string Name;
            public FilterMode Filter;
            public TextureWrapMode Wrap;
            public int Aniso, Mips, Width, Height, Length;
            public TextureFormat Format;
            public bool Linear;
            public long Offset;
        }

        private static readonly Dictionary<Texture2D, Entry> Entries = new Dictionary<Texture2D, Entry>(SlimVariants.ByReference.Instance);
        // Textures to free, in the order they were collected.
        private static readonly Queue<Texture2D> Waiting = new Queue<Texture2D>();
        private static readonly HashSet<string> Layouts = new HashSet<string>();
        private static MethodInfo srgbOf;
        // Bytes this pass parked in the shared ParkFile (fileMB).
        private static long ownBytes;
        // stock (not installed), on, unsupported (a check failed, a kept limit was hit, or the file could not be written)
        private static string state = "stock";
        private static bool installed, afterLoad, passStarted, passOpen, passDone;
        private static MemoryReading.Snapshot passBefore, passAfter;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every member is resolved before the first patch, so a changed game leaves this switch stock.
            var lifecycle = Need(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "SingletonLifecycleService");
            var loadAll = Need(AccessTools.Method(lifecycle, "LoadAll"), "SingletonLifecycleService.LoadAll");
            var formatUtility = Types.ByName("UnityEngine.Experimental.Rendering.GraphicsFormatUtility") ?? Types.ByName("UnityEngine.Rendering.GraphicsFormatUtility");
            var srgb = formatUtility == null ? null : formatUtility.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "IsSRGBFormat" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "GraphicsFormat");
            Need(srgb, "GraphicsFormatUtility.IsSRGBFormat(GraphicsFormat)");

            if (!TextureReplicas.Install(harmony))
            {
                Debug.Log("[LoadSpeed] bundle textures: texture replicas not available, textures stay as they are");
                return;
            }
            srgbOf = srgb;
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(BundleTextures), nameof(EndLoad)));
            installed = true;
            state = "on";
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) { afterLoad = true; passStarted = false; }
            return __exception;
        }

        // Called every frame from GraphCheck. Collects the textures once per load, then frees the waiting ones for up to 3 ms per frame.
        internal static void Tick()
        {
            if (!afterLoad) return;
            if (!passStarted) { passStarted = true; Collect(); }
            if (state == "on")
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                while (Waiting.Count > 0 && state == "on")
                {
                    var texture = Waiting.Dequeue();
                    if (!Entries.TryGetValue(texture, out var entry)) continue;
                    if (texture == null) { Entries.Remove(texture); continue; }
                    if (TextureReplicas.IsWritten(texture)) { ++Changed; Drop(texture); }
                    else if (!texture.isReadable) Drop(texture);
                    else FreeOne(texture, entry);
                    if (Spent(start) > BudgetMs) break;
                }
            }
            if (state != "on") Waiting.Clear();
            if (Waiting.Count == 0 && passOpen) { passOpen = false; passDone = true; passAfter = MemoryReading.Take(); }
            if (Waiting.Count == 0 && Freed > loggedFreed) { loggedFreed = Freed; Debug.Log("[LoadSpeed] saved: " + Summary()); }
        }

        private static void Drop(Texture2D texture)
        {
            Entries.Remove(texture);
            TextureReplicas.Forget(texture);
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // Once per load: destroyed textures go first, then every readable compressed texture of at least 64 KB that is not a sprite
        // and not tracked by TextureCopies is queued.
        private static void Collect()
        {
            Purge();
            ModelFiles.Purge();
            TextureReplicas.Purge();
            var sprites = new HashSet<Texture2D>(SlimVariants.ByReference.Instance);
            foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>()) if (sprite.texture != null) sprites.Add(sprite.texture);
            foreach (var texture in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (texture == null || Entries.ContainsKey(texture) || TextureCopies.Tracks(texture) || sprites.Contains(texture)) continue;
                if (!texture.isReadable || !Formats.Contains(texture.format)) continue;
                var size = texture.GetRawTextureData<byte>().Length;
                if (size < MinBytes) continue;
                Entries[texture] = new Entry
                {
                    Name = texture.name, Filter = texture.filterMode, Wrap = texture.wrapMode, Aniso = texture.anisoLevel,
                    Mips = texture.mipmapCount, Width = texture.width, Height = texture.height, Format = texture.format,
                    Linear = !IsSrgb(texture), Length = size, Offset = -1,
                };
                TextureReplicas.Track(texture);
                Waiting.Enqueue(texture);
                ++Seen;
            }
            if (Waiting.Count > 0) { passOpen = true; passBefore = MemoryReading.Take(); }
        }

        // Entries of textures destroyed since the last collection go.
        // shortcut: their bytes stay in the file, space not reused
        private static void Purge()
        {
            var dead = new List<Texture2D>();
            foreach (var pair in Entries) if (pair.Key == null) dead.Add(pair.Key);
            foreach (var texture in dead) Entries.Remove(texture);
        }

        private static bool IsSrgb(Texture2D texture) => (bool)srgbOf.Invoke(null, new object[] { texture.graphicsFormat });

        private static void FreeOne(Texture2D texture, Entry entry)
        {
            var raw = texture.GetRawTextureData<byte>();
            try { entry.Offset = ParkFile.Park(raw); ownBytes += raw.Length; }
            catch (Exception e) { Fail("write to the temporary file", texture, e); return; }
            var layout = entry.Format + "|" + entry.Mips;
            var newLayout = !Layouts.Contains(layout);
            if ((Checks < FullChecks || newLayout) && !Check(texture, raw, entry)) return;
            if (newLayout) Layouts.Add(layout);
            var bytes = Profiler.GetRuntimeMemorySizeLong(texture);
            TextureReplicas.Free(texture, Maker(entry));
            ++Freed;
            FreedMB += (bytes - Profiler.GetRuntimeMemorySizeLong(texture)) / MB;
        }

        private static byte[] ReadParked(Entry entry) => ParkFile.Read(entry.Offset, entry.Length);

        // A replica from the parked bytes. A file that cannot be read is logged with its path and thrown on.
        private static Func<Texture2D> Maker(Entry entry) => () =>
        {
            try { return MakeReplica(entry, ReadParked(entry)); }
            catch (Exception e)
            {
                Debug.LogError("[LoadSpeed] bundle textures: " + entry.Name + " could not be read back from " + ParkFile.Describe() + ": " + e);
                throw;
            }
        };

        // Before the free: the parked bytes, read back, must give a replica whose raw bytes equal the texture's raw bytes.
        // A different result keeps the texture. A failure stops freeing for the session and is logged; nothing is thrown into the game's Update.
        private static bool Check(Texture2D texture, NativeArray<byte> raw, Entry entry)
        {
            ++Checks;
            Texture2D replica = null;
            try
            {
                replica = Maker(entry)();
                if (TextureReplicas.SameRaw(raw, replica.GetRawTextureData<byte>())) return true;
                ++Kept;
                if (Kept >= MaxKept) state = "unsupported";
                Debug.LogWarning("[LoadSpeed] bundle textures: " + texture.name + " kept, replica bytes differ (kept=" + Kept + ")");
                return false;
            }
            catch (Exception e)
            {
                state = "unsupported";
                Debug.LogError("[LoadSpeed] bundle textures: check failed for " + texture.name + ", no more textures freed this session: " + e);
                return false;
            }
            finally
            {
                if (replica != null) UnityEngine.Object.Destroy(replica);
            }
        }

        private static Texture2D MakeReplica(Entry entry, byte[] bytes)
        {
            var replica = new Texture2D(entry.Width, entry.Height, entry.Format, entry.Mips, entry.Linear);
            try
            {
                replica.LoadRawTextureData(bytes);
                replica.name = entry.Name;
                replica.filterMode = entry.Filter;
                replica.wrapMode = entry.Wrap;
                replica.anisoLevel = entry.Aniso;
                return replica;
            }
            catch (Exception)
            {
                UnityEngine.Object.Destroy(replica);
                throw;
            }
        }

        private static void Fail(string step, Texture2D texture, Exception error)
        {
            state = "unsupported";
            Debug.LogError("[LoadSpeed] bundle textures failed (" + step + ", " + texture.name + "): no more textures freed this session. " + (error == null ? "" : error.ToString()));
        }

        // True while a pass is queued or running; UnityGiveBack waits for it.
        internal static bool Busy => state == "on" && (passOpen || Waiting.Count > 0);

        internal static void ClearScene()
        {
            // Entries, the queue and the file stay: a freed texture must still be readable after the scene unloads.
            // Checks and Kept are session counts and stay too.
            afterLoad = false;
            passStarted = false;
            Seen = Freed = Changed = loggedFreed = 0;
            FreedMB = 0;
            passOpen = passDone = false;
        }

        private static string PassText() => passDone ? MemoryReading.Format(passBefore, passAfter) : "pass=" + (passOpen ? "open" : "none");

        internal static string Summary() => installed
            ? $"bundleTextures={state} seen={Seen} freed={Freed} freedMB={FreedMB.ToString("F1", CultureInfo.InvariantCulture)} checks={Checks} kept={Kept} changed={Changed} fileMB={(ownBytes / MB).ToString("F1", CultureInfo.InvariantCulture)} {PassText()}"
            : "bundleTextures=stock";
    }
}
