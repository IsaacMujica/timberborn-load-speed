using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Timberborn.AssetSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Memory work (bundle models). About 4,000 BinaryData objects from asset bundles keep their compressed model bytes
    // for the whole session (179 MB in a very large test city). ModelFiles only covers the objects made from loose mod files. After
    // a load, the bytes of each other object of at least 1 KB are written to the shared temporary file (ParkFile), read back,
    // and compared byte for byte with the original. Only then is the entry added to ModelFiles and _bytes set to null, inside
    // the same lock the getter uses. Reads go through the BinaryData.Bytes getter prefix in ModelFiles, which returns a fresh array.
    // Any difference or exception keeps that object, counts a check failure, and stops parking for the session.
    // shortcut: the parked bytes of a destroyed object stay in the file and their space is not reused, upgrade if the file gets large
    internal static class BundleModels
    {
        internal static bool Enabled = true;
        internal static long Seen, Parked, CheckFailures, loggedParked;
        private const double MB = 1024.0 * 1024.0, BudgetMs = 3.0;
        private const int MinBytes = 1024;
        // Objects to park, in the order they were found.
        private static readonly Queue<BinaryData> Waiting = new Queue<BinaryData>();
        private static FieldInfo bytesField;
        private static long parkedBytes;
        // stock (not installed), on, unsupported (a check failed or an exception was thrown; nothing more is parked this session)
        private static string state = "stock";
        private static bool installed, afterLoad, passStarted, passOpen, passDone;
        private static MemoryReading.Snapshot passBefore, passAfter;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every member is resolved before the first patch, so a changed game leaves this switch stock.
            if (!typeof(BinaryData).IsSubclassOf(typeof(UnityEngine.Object))) throw new MissingMemberException("BinaryData does not derive from UnityEngine.Object");
            var field = AccessTools.Field(typeof(BinaryData), "_bytes") ?? throw new MissingFieldException("BinaryData._bytes");
            if (field.FieldType != typeof(byte[])) throw new MissingFieldException("BinaryData._bytes is not byte[]");
            var lifecycle = Need(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "SingletonLifecycleService");
            var loadAll = Need(AccessTools.Method(lifecycle, "LoadAll"), "SingletonLifecycleService.LoadAll");
            // Stays stock when the getter cannot be patched: the bytes are never dropped without the getter prefix.
            if (!ModelFiles.EnsureGetter(harmony)) throw new MissingMemberException("BinaryData.Bytes getter");
            bytesField = field;
            harmony.Patch(loadAll, finalizer: new HarmonyMethod(typeof(BundleModels), nameof(EndLoad)));
            installed = true;
            state = "on";
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        private static Exception EndLoad(Exception __exception)
        {
            if (__exception == null && installed) { afterLoad = true; passStarted = false; }
            return __exception;
        }

        // Called every frame from GraphCheck. Collects the objects once per load, then parks the waiting ones for up to 3 ms per frame.
        internal static void Tick()
        {
            if (!afterLoad) return;
            if (!passStarted) { passStarted = true; Collect(); }
            if (state == "on")
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                while (Waiting.Count > 0 && state == "on")
                {
                    var data = Waiting.Dequeue();
                    if (data == null) continue;
                    ParkOne(data);
                    if (Spent(start) > BudgetMs) break;
                }
            }
            if (state != "on") Waiting.Clear();
            if (Waiting.Count == 0 && passOpen) { passOpen = false; passDone = true; passAfter = MemoryReading.Take(); }
            if (Waiting.Count == 0 && Parked > loggedParked) { loggedParked = Parked; Debug.Log("[LoadSpeed] saved: " + Summary()); }
        }

        private static double Spent(long start) => (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        // Once per load: destroyed entries go first, then every object with at least 1 KB of bytes that ModelFiles has no entry for is queued.
        private static void Collect()
        {
            ModelFiles.Purge();
            foreach (var data in Resources.FindObjectsOfTypeAll<BinaryData>())
            {
                if (data == null) continue;
                ++Seen;
                var bytes = (byte[])bytesField.GetValue(data);
                if (bytes == null || bytes.Length < MinBytes || ModelFiles.Has(data)) continue;
                Waiting.Enqueue(data);
            }
            if (Waiting.Count > 0) { passOpen = true; passBefore = MemoryReading.Take(); }
        }

        // Park, read back, compare. The entry is added and _bytes cleared only after the comparison matched.
        private static void ParkOne(BinaryData data)
        {
            var bytes = (byte[])bytesField.GetValue(data);
            if (bytes == null) return;
            long offset;
            try
            {
                offset = ParkFile.Park(bytes);
                var back = ParkFile.Read(offset, bytes.Length);
                if (!bytes.AsSpan().SequenceEqual(back.AsSpan())) { Fail("read back differs", data, null); return; }
                ModelFiles.AddParked(data, data.name, bytes.Length, offset);
            }
            catch (Exception e) { Fail("park or read back", data, e); return; }
            ++Parked;
            parkedBytes += bytes.Length;
        }

        // The object keeps its bytes. Nothing is thrown into the game's Update.
        private static void Fail(string step, BinaryData data, Exception error)
        {
            ++CheckFailures;
            state = "unsupported";
            Debug.LogError("[LoadSpeed] bundle models failed (" + step + ", " + data.name + "), kept; no more objects parked this session. " + (error == null ? "" : error.ToString()));
        }

        // True while a pass is queued or running; UnityGiveBack and HeapGiveBack wait for it.
        internal static bool Busy => state == "on" && (passOpen || Waiting.Count > 0);

        internal static void ClearScene()
        {
            // Entries and the file stay: a parked object must still be readable after the scene unloads.
            // CheckFailures stays too: it is a session count.
            afterLoad = false;
            passStarted = false;
            Waiting.Clear();
            Seen = Parked = loggedParked = 0;
            parkedBytes = 0;
            passOpen = passDone = false;
        }

        private static string PassText() => passDone ? MemoryReading.Format(passBefore, passAfter) : "pass=" + (passOpen ? "open" : "none");

        internal static string Summary() => installed
            ? $"bundleModels={state} seen={Seen} parked={Parked} parkedMB={(parkedBytes / MB).ToString("F1", CultureInfo.InvariantCulture)} reads={ModelFiles.ParkedReads} checkFailures={CheckFailures} {PassText()}"
            : "bundleModels=stock";
    }
}
