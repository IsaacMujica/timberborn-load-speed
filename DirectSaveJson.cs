using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Timberborn.SerializationSystem;
using UnityEngine;

namespace LoadSpeed
{
    // When the game saves, SerializedObjectReaderWriter.WriteJson(SerializedObject, Stream)
    // first copies the whole collected world into a second tree of JSON objects (JObject/JArray), then writes that tree.
    // Here the collected world is written straight to the same JSON writer, in the same order. Each plain value still goes
    // to the call of the JSON writer that the game's own JValue.WriteTo makes for its type. 0.23.2: whole numbers, texts and
    // yes/no go there directly. Before, each made a JSON object first, hundreds of MB per save in a large city (3.4 million
    // values), so a save often had to wait for a collection. Decimal numbers and anything unknown still go the game's way.
    // With -loadSpeedVerify every save is also written the game's way to memory and the bytes are compared.
    // -loadSpeedSaveBench times the game's in-memory save benchmark with this fix off and on, once after a load.
    internal static class DirectSaveJson
    {
        internal static bool Enabled = true, Verify, Bench;
        internal static long Saves, Compared, Mismatches;
        private static Func<object, JToken> basicType;
        internal static AccessTools.FieldRef<SerializedObject, Dictionary<string, object>> Properties;
        private static Func<SerializedObjectReaderWriter, SerializedObject, JObject> serializeObject;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled && !Bench) return;
            var t = typeof(SerializedObjectReaderWriter);
            basicType = AccessTools.MethodDelegate<Func<object, JToken>>(AccessTools.Method(t, "SerializaBasicType") ?? throw new MissingMethodException("SerializaBasicType"));
            serializeObject = AccessTools.MethodDelegate<Func<SerializedObjectReaderWriter, SerializedObject, JObject>>(AccessTools.Method(t, "SerializeObject") ?? throw new MissingMethodException("SerializeObject"));
            Properties = AccessTools.FieldRefAccess<SerializedObject, Dictionary<string, object>>("_properties");
            var write = AccessTools.Method(t, "WriteJson", new[] { typeof(SerializedObject), typeof(Stream) }) ?? throw new MissingMethodException("WriteJson(SerializedObject, Stream)");
            harmony.Patch(write, prefix: new HarmonyMethod(typeof(DirectSaveJson), nameof(WritePrefix)));
            if (Bench)
            {
                // Time the two halves of the world entry: collecting the world, and writing it as JSON.
                var create = AccessTools.Method(Types.ByName("Timberborn.WorldPersistence.SerializedWorldFactory"), "Create", Type.EmptyTypes);
                if (create != null) harmony.Patch(create, prefix: new HarmonyMethod(typeof(DirectSaveJson), nameof(StartCollect)), postfix: new HarmonyMethod(typeof(DirectSaveJson), nameof(EndCollect)));
                harmony.Patch(write, prefix: new HarmonyMethod(typeof(DirectSaveJson), nameof(StartWrite)) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(DirectSaveJson), nameof(EndWrite)));
            }
            if (Bench) foreach (var ctor in AccessTools.GetDeclaredConstructors(Types.ByName("Timberborn.GameSaveRuntimeSystem.GameSaver")))
                harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(DirectSaveJson), nameof(SaverMade)));
        }

        internal static object Saver;
        private static readonly System.Diagnostics.Stopwatch CollectWatch = new System.Diagnostics.Stopwatch(), WriteWatch = new System.Diagnostics.Stopwatch();
        private static void StartCollect() => CollectWatch.Start();
        private static void EndCollect() => CollectWatch.Stop();
        private static void StartWrite() => WriteWatch.Start();
        private static void EndWrite() => WriteWatch.Stop();
        private static void SaverMade(object __instance) => Saver = __instance;

        internal static void ClearScene() { Saves = Compared = Mismatches = 0; Saver = null; }

        internal static string Summary() => $"directSaves={Saves} directSaveMismatches={(Verify ? $"{Mismatches}/{Compared}" : "unchecked")}";

        internal static bool Active = true;

        private static bool WritePrefix(SerializedObjectReaderWriter __instance, SerializedObject __0, Stream __1)
        {
            if (!Enabled || !Active) return true;
            ++Saves;
            try
            {
                if (Verify)
                {
                    var stock = new MemoryStream();
                    using (var sw = new StreamWriter(stock)) using (var jw = new JsonTextWriter(sw)) serializeObject(__instance, __0).WriteTo(jw);
                    var mine = new MemoryStream();
                    using (var sw = new StreamWriter(mine)) using (var jw = new JsonTextWriter(sw)) Write(__0, jw);
                    ++Compared;
                    if (!stock.ToArray().SequenceEqual(mine.ToArray())) { ++Mismatches; Debug.LogWarning($"[LoadSpeed] direct save JSON differs from the game's ({mine.Length} vs {stock.Length} bytes); the game's bytes were written"); WriteBytes(stock.ToArray(), __1); return false; }
                }
                using (var sw = new StreamWriter(__1)) using (var jw = new JsonTextWriter(sw)) Write(__0, jw);
            }
            catch (Exception e) { throw new IOException(e.Message, e); }
            return false;
        }

        private static void WriteBytes(byte[] bytes, Stream to) { using (to) to.Write(bytes, 0, bytes.Length); }

        // One object per whole number, made once and used again. The game makes two new ones each time it stores a number.
        // Only the main thread collects a save.
        private static readonly object[] Boxes = new object[65536];
        internal static object Box(int n) => (uint)n < (uint)Boxes.Length ? Boxes[n] ?? (Boxes[n] = n) : n;

        internal static bool Ready => Enabled && basicType != null;

        internal static void Write(object value, JsonWriter w)
        {
            switch (value)
            {
                case SerializedObject o:
                    w.WriteStartObject();
                    foreach (var p in Properties(o)) { w.WritePropertyName(p.Key); Write(p.Value, w); }
                    w.WriteEndObject();
                    break;
                case string s: w.WriteValue(s); break;
                case int i: w.WriteValue(i); break;
                case bool b: w.WriteValue(b); break;
                case object[] items:
                    w.WriteStartArray();
                    foreach (var item in items) Write(item, w);
                    w.WriteEndArray();
                    break;
                case LeanSave.World world: world.Write(w); break;
                case Array a:
                    w.WriteStartArray();
                    foreach (var item in a) Write(item, w);
                    w.WriteEndArray();
                    break;
                default:
                    var token = basicType(value);
                    if (token == null) w.WriteNull(); else token.WriteTo(w);
                    break;
            }
        }

        // -loadSpeedSaveBench: the game's own in-memory save benchmark (no file is written), 3 saves stock then 3 with the fix.
        internal static void RunBench(object gameSaver)
        {
            var bench = AccessTools.Method(gameSaver.GetType(), "BenchmarkSavingToMemory");
            if (bench == null) { Debug.Log("[LoadSpeed] save bench: BenchmarkSavingToMemory not found"); return; }
            foreach (var on in new[] { false, true, false, true })
            {
                Active = on;
                CollectWatch.Reset(); WriteWatch.Reset();
                var times = ((IEnumerable<TimeSpan>)bench.Invoke(gameSaver, new object[] { 3 })).Select(x => x.TotalMilliseconds.ToString("F0"));
                Debug.Log($"[LoadSpeed] save bench directJson={on} ms={string.Join(",", times)} collectMs={CollectWatch.ElapsedMilliseconds} worldJsonMs={WriteWatch.ElapsedMilliseconds} (3 saves)");
            }
            Active = true;
        }
    }
}
