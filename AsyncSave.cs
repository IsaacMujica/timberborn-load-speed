using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using Timberborn.SerializationSystem;
using UnityEngine;

namespace LoadSpeed
{
    // A queued save (the save box, and autosaves queued by the game) freezes the game while
    // GameSaver.Save collects the world, writes it as JSON, compresses it and stores the file. Here only the collecting
    // stays in that frame, on the main thread: the game tick is finished, the world is collected into the game's own
    // SerializedObject tree (plain strings, numbers and arrays), and the small entries (metadata, thumbnail, settings)
    // are written to memory. A worker then writes the world JSON and builds the zip in memory, with the same entries,
    // order and compression as the game's SaveWriter. The file itself is created and written on the main thread when
    // the worker is done, so no half-written save ever exists; then the game's "save completed" callback runs.
    // Saves the game makes instantly (save-and-exit, autosave before a risky step) stay stock. A save still being
    // written is finished first, on the main thread, before any other save, before a scene change and before quitting.
    // -loadSpeedVerify: every background save is also written the game's way to memory in the same frame, and every
    // entry is compared uncompressed (zip timestamps aside).
    internal static class AsyncSave
    {
        internal static bool Enabled = true, Verify;
        internal static long Saves, Compared, Mismatches, Failures;
        private static FieldInfo queuedField;
        private static FieldInfo tickerField, writerField, repositoryField, stopwatchField, entryWritersField, factoryField, worldSerializerField;
        private static MethodInfo finishTick, entryName, writeEntry, shouldWrite, createWorld, serializeSave, createSave, createSaveSkipping, saveToMemory;
        private static Type worldEntryWriterType, optionalType;

        private sealed class Pending
        {
            internal object Repository, SaveReference;
            internal bool SkipNameValidation;
            internal Action OnCompleted;
            internal Task<byte[]> Work;
            internal System.Diagnostics.Stopwatch Watch;
            internal long FreezeMs;
            internal int Collections;
            internal long UsedBefore, UsedTick, UsedCollected;
            internal string Name;
            internal bool Lean;
        }

        private static Pending pending;
        [ThreadStatic] private static bool collecting;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            var saver = Types.ByName("Timberborn.GameSaveRuntimeSystem.GameSaver") ?? throw new MissingMemberException("GameSaver");
            tickerField = Need(AccessTools.Field(saver, "_ticker"), "_ticker");
            writerField = Need(AccessTools.Field(saver, "_saveWriter"), "_saveWriter");
            repositoryField = Need(AccessTools.Field(saver, "_gameSaveRepository"), "_gameSaveRepository");
            stopwatchField = AccessTools.Field(saver, "_stopwatch");
            finishTick = Need(AccessTools.Method(tickerField.FieldType, "FinishFullTick"), "FinishFullTick");
            entryWritersField = Need(AccessTools.Field(writerField.FieldType, "_saveEntryWriters"), "_saveEntryWriters");
            var entryInterface = Types.ByName("Timberborn.SaveSystem.ISaveEntryWriter") ?? throw new MissingMemberException("ISaveEntryWriter");
            entryName = Need(AccessTools.PropertyGetter(entryInterface, "EntryName"), "EntryName");
            writeEntry = Need(AccessTools.Method(entryInterface, "WriteToSaveEntryStream"), "WriteToSaveEntryStream");
            optionalType = Types.ByName("Timberborn.SaveSystem.IOptionalSaveEntryWriter");
            shouldWrite = optionalType == null ? null : AccessTools.PropertyGetter(optionalType, "ShouldWrite");
            worldEntryWriterType = Types.ByName("Timberborn.WorldPersistence.WorldEntryWriter") ?? throw new MissingMemberException("WorldEntryWriter");
            factoryField = Need(AccessTools.Field(worldEntryWriterType, "_serializedWorldFactory"), "_serializedWorldFactory");
            worldSerializerField = Need(AccessTools.Field(worldEntryWriterType, "_worldSerializer"), "_worldSerializer");
            createWorld = Need(AccessTools.Method(factoryField.FieldType, "Create", Type.EmptyTypes), "SerializedWorldFactory.Create");
            serializeSave = Need(AccessTools.Method(worldSerializerField.FieldType, "SerializeSave"), "SerializeSave");
            var saveReference = Types.ByName("Timberborn.GameSaveRepositorySystem.SaveReference") ?? throw new MissingMemberException("SaveReference");
            createSave = Need(AccessTools.Method(repositoryField.FieldType, "CreateSave", new[] { saveReference }), "CreateSave");
            createSaveSkipping = Need(AccessTools.Method(repositoryField.FieldType, "CreateSaveSkippingNameValidation", new[] { saveReference }), "CreateSaveSkippingNameValidation");
            saveToMemory = Need(AccessTools.Method(saver, "SaveWithoutFinishingTick", new[] { typeof(Stream) }), "SaveWithoutFinishingTick");
            LeanSave.SerializeSave = serializeSave;
            if (!DirectSaveJson.Ready) throw new InvalidOperationException("needs the direct save JSON writer");

            // Only SaveQueued is patched: GameSaver.Save has an exception filter that Harmony cannot rebuild on this Mono
            // ("Incorrect code generation for exception block"), and the failed attempt broke the game. Instant saves
            // (save and exit, risky steps) never pass through SaveQueued, so they stay stock.
            queuedField = Need(AccessTools.Field(saver, "_queuedSave"), "_queuedSave");
            harmony.Patch(Need(AccessTools.Method(saver, "SaveQueued"), "SaveQueued"), prefix: new HarmonyMethod(typeof(AsyncSave), nameof(QueuedPrefix)));
            foreach (var m in new[] { "SaveInstantlySkippingNameValidation", "QueueSave", "QueueSaveSkippingNameValidation" })
                harmony.Patch(Need(AccessTools.Method(saver, m), m), prefix: new HarmonyMethod(typeof(AsyncSave), nameof(FinishFirst)));
            harmony.Patch(saveToMemory, prefix: new HarmonyMethod(typeof(AsyncSave), nameof(FinishFirst)));
            harmony.Patch(Need(AccessTools.Method(typeof(SerializedObject), "SetArray", new[] { typeof(string), typeof(Array) }), "SetArray"), prefix: new HarmonyMethod(typeof(AsyncSave), nameof(SetArrayPrefix)));
            var sceneLoader = Types.ByName("Timberborn.SceneLoading.SceneLoader");
            var loadInternal = sceneLoader == null ? null : AccessTools.Method(sceneLoader, "LoadSceneInternal");
            if (loadInternal != null) harmony.Patch(loadInternal, prefix: new HarmonyMethod(typeof(AsyncSave), nameof(FinishFirst)));
            else Debug.LogWarning("[LoadSpeed] background saves: scene loader not found; a pending save is still finished before the next save and on quit");
            Application.quitting += () => Finish(true);
            var go = new GameObject("LoadSpeed background save");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Pump>();
        }

        private static T Need<T>(T value, string what) where T : class => value ?? throw new MissingMemberException(what);

        internal static string Summary() => $"backgroundSaves={Saves} backgroundSaveFailures={Failures} backgroundSaveMismatches={(Verify ? $"{Mismatches}/{Compared}" : "unchecked")}";

        private static void FinishFirst() => Finish(true);

        // The game makes two objects for every number in a list. In a large city the goods history alone holds 2 million
        // numbers. The list keeps the game's own type, because other mods read the collected world during the save.
        // Exact type: "is int[]" is also true for lists of enums, which the game saves by name.
        private static bool SetArrayPrefix(SerializedObject __instance, string __0, Array __1)
        {
            if (!collecting || __1?.GetType() != typeof(int[])) return true;
            var numbers = (int[])__1;
            var items = new object[numbers.Length];
            for (var i = 0; i < items.Length; ++i) items[i] = DirectSaveJson.Box(numbers[i]);
            DirectSaveJson.Properties(__instance)[__0] = items;
            return false;
        }

        private static bool QueuedPrefix(object __instance)
        {
            var queued = queuedField.GetValue(__instance); // a boxed Nullable<QueuedSave>: null when nothing is queued
            // The game calls this every frame. Waiting for the worker with nothing queued froze the frame after every save
            // of a large city a second time (0.13.5 to 0.23.0); Pump stores that save once the worker is done.
            if (queued == null) return true;
            Finish(true);
            if (!Enabled) return true;
            var t = Traverse.Create(queued);
            var p = new Pending
            {
                Repository = repositoryField.GetValue(__instance),
                SaveReference = t.Property("SaveReference").GetValue(),
                SkipNameValidation = t.Property("SkipNameValidation").GetValue<bool>(),
                OnCompleted = t.Property("OnSaveCompleted").GetValue<Action>(),
                Watch = System.Diagnostics.Stopwatch.StartNew(),
                Collections = GC.CollectionCount(0),
                UsedBefore = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong(),
            };
            p.Name = p.SaveReference?.ToString();
            Debug.Log($"[LoadSpeed] saving {p.Name} in the background, collected at {DateTime.Now}");
            finishTick.Invoke(tickerField.GetValue(__instance), null);
            p.UsedTick = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();

            // Collect every entry in the game's order, on the main thread. If that fails, the game's own save runs
            // instead, so its error handling (GameSaverException, autosave cleanup) stays exactly the same.
            var time = DateTimeOffset.Now;
            var entries = new List<(string name, byte[] bytes, object world)>();
            collecting = true;
            try
            {
            foreach (var writer in (IEnumerable)entryWritersField.GetValue(writerField.GetValue(__instance)))
            {
                if (optionalType != null && optionalType.IsInstanceOfType(writer) && !(bool)shouldWrite.Invoke(writer, null)) continue;
                var name = (string)entryName.Invoke(writer, null);
                if (worldEntryWriterType.IsInstanceOfType(writer))
                {
                    var serializer = worldSerializerField.GetValue(writer);
                    p.Lean = LeanSave.On;
                    entries.Add((name, null, p.Lean
                        ? LeanSave.Collect(() => createWorld.Invoke(factoryField.GetValue(writer), null))
                        : serializeSave.Invoke(serializer, new[] { createWorld.Invoke(factoryField.GetValue(writer), null) })));
                }
                else
                {
                    var ms = new MemoryStream();
                    writeEntry.Invoke(writer, new object[] { ms });
                    entries.Add((name, ms.ToArray(), null));
                }
            }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LoadSpeed] background save of {p.Name} could not collect the world, using the game's own save: {(e as TargetInvocationException)?.InnerException ?? e}");
                return true;
            }
            finally { collecting = false; }
            p.UsedCollected = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            byte[] stock = null, stockAgain = null;
            if (Verify)
            {
                var ms = new MemoryStream();
                DirectSaveJson.Active = false; // the game's own JSON path, as the reference
                var again = new MemoryStream();
                try { saveToMemory.Invoke(__instance, new object[] { ms }); saveToMemory.Invoke(__instance, new object[] { again }); } finally { DirectSaveJson.Active = true; }
                stock = ms.ToArray(); stockAgain = again.ToArray();
            }
            p.Work = Task.Run(() =>
            {
                var bytes = Zip(entries, time);
                if (stock != null) { Compare(stock, bytes, "background save differs from the game's", true); Compare(stock, stockAgain, "control: two game saves in the same frame differ", false); }
                return bytes;
            });
            p.FreezeMs = p.Watch.ElapsedMilliseconds;
            pending = p;
            ++Saves;
            queuedField.SetValue(__instance, null);
            return false;
        }

        // DateSalter draws these two numbers anew for every save, so two saves of the game in one frame differ in them too.
        private static readonly Regex Salts = new Regex("(\"DateSaltService\":\\{\"DateSaltedId\":)-?\\d+(,\"TimeSaltedId\":)-?\\d+(?=\\})");
        private static string WithoutSalts(byte[] world) => Salts.Replace(System.Text.Encoding.UTF8.GetString(world), "$1$2", 1);

        private static byte[] Zip(List<(string name, byte[] bytes, object world)> entries, DateTimeOffset time)
        {
            var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                foreach (var e in entries)
                {
                    var entry = zip.CreateEntry(e.name, System.IO.Compression.CompressionLevel.Fastest);
                    entry.LastWriteTime = time;
                    using (var s = entry.Open())
                    {
                        if (e.world == null) s.Write(e.bytes, 0, e.bytes.Length);
                        else using (var sw = new StreamWriter(s)) using (var jw = new JsonTextWriter(sw)) DirectSaveJson.Write(e.world, jw);
                    }
                }
            return output.ToArray();
        }

        private static void Compare(byte[] stock, byte[] mine, string what, bool count)
        {
            Dictionary<string, byte[]> Read(byte[] b)
            {
                var d = new Dictionary<string, byte[]>();
                using (var z = new ZipArchive(new MemoryStream(b), ZipArchiveMode.Read))
                    foreach (var e in z.Entries) using (var s = e.Open()) { var m = new MemoryStream(); s.CopyTo(m); d[e.FullName] = m.ToArray(); }
                return d;
            }
            var a = Read(stock); var c = Read(mine);
            if (count) ++Compared;
            bool Same(string k) => a[k].SequenceEqual(c[k]) || (k == "world.json" && WithoutSalts(a[k]) == WithoutSalts(c[k]));
            var same = a.Count == c.Count && a.Keys.SequenceEqual(c.Keys) && a.Keys.All(Same);
            if (!same)
            {
                if (count) ++Mismatches;
                var keys = a.Keys.Union(c.Keys).Where(k => !a.ContainsKey(k) || !c.ContainsKey(k) || !Same(k)).ToList();
                // Both sides of each differing entry go to Documents\Timberborn\LoadProfiler\save-diff-*, for an offline diff.
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Timberborn", "LoadProfiler", "save-diff-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + (count ? "-mine" : "-control"));
                foreach (var k in keys)
                {
                    Directory.CreateDirectory(Path.Combine(dir, "a")); Directory.CreateDirectory(Path.Combine(dir, "b"));
                    if (a.ContainsKey(k)) File.WriteAllBytes(Path.Combine(dir, "a", k), a[k]);
                    if (c.ContainsKey(k)) File.WriteAllBytes(Path.Combine(dir, "b", k), c[k]);
                }
                Debug.LogWarning($"[LoadSpeed] {what} in: {string.Join(", ", keys.Select(k => $"{k} ({(a.ContainsKey(k) ? a[k].Length : -1)} vs {(c.ContainsKey(k) ? c[k].Length : -1)} bytes)"))}; written to {dir}");
            }
        }

        // Writes the finished save to its file and runs the game's callback; wait=true blocks until the worker is done.
        internal static void Finish(bool wait)
        {
            var p = pending;
            if (p == null || (!wait && !p.Work.IsCompleted)) return;
            pending = null;
            byte[] bytes;
            var before = p.Watch.ElapsedMilliseconds;
            try { bytes = p.Work.Result; }
            catch (Exception e)
            {
                ++Failures;
                Debug.LogError($"[LoadSpeed] background save of {p.Name} failed while writing it, nothing was stored: {e}");
                throw new IOException("Background save failed: " + (e.InnerException ?? e).Message, e);
            }
            var waited = p.Watch.ElapsedMilliseconds - before;
            try
            {
                using (var file = (Stream)(p.SkipNameValidation ? createSaveSkipping : createSave).Invoke(p.Repository, new[] { p.SaveReference }))
                    file.Write(bytes, 0, bytes.Length);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ++Failures;
                Debug.LogError($"[LoadSpeed] background save of {p.Name} could not be stored: {e.InnerException}");
                throw new IOException(e.InnerException.Message, e.InnerException);
            }
            p.OnCompleted?.Invoke();
            Debug.Log($"[LoadSpeed] saved {p.Name}: game frozen {p.FreezeMs} ms, stored after {p.Watch.ElapsedMilliseconds} ms, {bytes.Length} bytes, game waited {waited} ms for the worker, {GC.CollectionCount(0) - p.Collections} collections, heap use {(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() - p.UsedBefore) >> 20:+0;-0} MB (tick {(p.UsedTick - p.UsedBefore) >> 20:+0;-0}, collecting {(p.UsedCollected - p.UsedTick) >> 20:+0;-0}) lean={p.Lean}");
        }

        internal static void ClearScene() { Saves = Compared = Mismatches = Failures = 0; settlements = null; }

        // -loadSpeedSaveBench: one real queued save, "LoadSpeed background save check", in the loaded settlement, then
        // the stored file is opened again through the game's repository and every entry is read to its end.
        private static object settlements;
        private static void SettlementsMade(object __instance) => settlements = __instance;

        internal static void InstallCheck(Harmony harmony)
        {
            var t = Types.ByName("Timberborn.SettlementNameSystem.SettlementReferenceService");
            if (t != null) foreach (var c in AccessTools.GetDeclaredConstructors(t)) harmony.Patch(c, postfix: new HarmonyMethod(typeof(AsyncSave), nameof(SettlementsMade)));
        }

        internal static void RunCheck(object gameSaver)
        {
            if (!Enabled || settlements == null) { Debug.Log($"[LoadSpeed] background save check skipped: enabled={Enabled} settlement={(settlements != null)}"); return; }
            var settlement = Traverse.Create(settlements).Property("SettlementReference").GetValue();
            var reference = Activator.CreateInstance(createSave.GetParameters()[0].ParameterType, "LoadSpeed background save check", settlement);
            var repository = repositoryField.GetValue(gameSaver);
            AccessTools.Method(gameSaver.GetType(), "QueueSave").Invoke(gameSaver, new object[] { reference, (Action)(() =>
            {
                try
                {
                    using (var file = (Stream)AccessTools.Method(repository.GetType(), "OpenSave").Invoke(repository, new[] { reference }))
                    using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
                    {
                        long total = 0;
                        foreach (var e in zip.Entries) using (var s = e.Open()) { var buffer = new byte[81920]; int n; while ((n = s.Read(buffer, 0, buffer.Length)) > 0) total += n; }
                        Debug.Log($"[LoadSpeed] background save check: read back {zip.Entries.Count} entries ({string.Join(",", zip.Entries.Select(e => e.FullName))}), {total} bytes uncompressed");
                    }
                }
                catch (Exception e) { Debug.LogError("[LoadSpeed] background save check: could not read the save back: " + e); }
            }) });
            Debug.Log("[LoadSpeed] background save check queued");
        }

        private sealed class Pump : MonoBehaviour
        {
            private void Update() => Finish(false);
        }
    }
}
