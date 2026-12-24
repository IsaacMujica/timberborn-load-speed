using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Timberborn.AssetSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Mods' .timbermesh files are read whole into BinaryData objects at start and stay in memory for the whole session,
    // though a model's bytes are only needed when it is imported. This keeps the path and drops the bytes after the
    // file is converted, then reads the file again when something asks for the bytes (BinaryData.Bytes getter).
    // BundleModels adds entries whose bytes were parked in the shared temporary file instead of a mod file.
    internal static class ModelFiles
    {
        internal static bool Enabled = true, Verify;
        internal static int Files, Reads, Mismatches;
        internal static long Bytes, ParkedReads;

        private sealed class Entry
        {
            public string Name;
            public string Path; // null for a parked entry
            public long Offset = -1; // parked entries only
            public int Length;
            public byte[] Original; // only filled when Verify, for mod files
        }

        private sealed class ReferenceOnly : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static readonly Dictionary<object, Entry> Entries = new Dictionary<object, Entry>(new ReferenceOnly());
        private static readonly object Gate = new object();
        private static FieldInfo bytesField;
        private static PropertyInfo fileProperty;
        private static bool getterPatched;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            // Every target is resolved before the first patch, so a missing member leaves the whole fix stock.
            var converterType = Types.ByName("Timberborn.ModdingAssets.ModTimbermeshConverter") ?? throw new MissingMethodException("ModTimbermeshConverter");
            var convert = AccessTools.Method(converterType, "TryConvert") ?? throw new MissingMethodException("ModTimbermeshConverter.TryConvert");
            var file = AccessTools.Property(convert.GetParameters()[0].ParameterType, "File") ?? throw new MissingMemberException("OrderedFile.File");
            if (file.PropertyType != typeof(FileInfo)) throw new MissingMemberException("OrderedFile.File is not FileInfo");
            // The getter is patched first, so bytes are never dropped while the getter is still stock.
            if (!EnsureGetter(harmony)) throw new MissingMemberException("BinaryData.Bytes getter or _bytes field");
            fileProperty = file;
            harmony.Patch(convert, postfix: new HarmonyMethod(typeof(ModelFiles), nameof(AfterConvert)));
        }

        // The BinaryData.Bytes getter is patched once, for ModelFiles or BundleModels, whichever is on. False when a member is missing.
        internal static bool EnsureGetter(Harmony harmony)
        {
            if (getterPatched) return true;
            var field = AccessTools.Field(typeof(BinaryData), "_bytes");
            if (field == null || field.FieldType != typeof(byte[])) return false;
            var getter = AccessTools.PropertyGetter(typeof(BinaryData), "Bytes");
            if (getter == null || getter.ReturnType != typeof(byte[])) return false;
            bytesField = field;
            harmony.Patch(getter, prefix: new HarmonyMethod(typeof(ModelFiles), nameof(ReadBytes)));
            getterPatched = true;
            return true;
        }

        // TryConvert(OrderedFile, String, SerializedObject, out BinaryData)
        private static void AfterConvert(object __0, ref BinaryData __3, bool __result)
        {
            if (!__result || __3 == null) return;
            var bytes = (byte[])bytesField.GetValue(__3);
            if (bytes == null || bytes.Length < 1024) return;
            var info = (FileInfo)fileProperty.GetValue(__0);
            if (info == null) return;
            var entry = new Entry { Name = __3.name, Path = info.FullName, Length = bytes.Length, Original = Verify ? bytes : null };
            lock (Gate) Entries[__3] = entry;
            bytesField.SetValue(__3, null);
            ++Files;
            Bytes += bytes.Length;
        }

        // True when the object already has an entry (a loose mod file or a parked copy).
        internal static bool Has(object data)
        {
            lock (Gate) return Entries.ContainsKey(data);
        }

        // BundleModels: the entry is added and _bytes is cleared inside one lock, so a getter sees either the stock field or the entry.
        internal static void AddParked(object data, string name, int length, long offset)
        {
            lock (Gate)
            {
                Entries[data] = new Entry { Name = name, Length = length, Offset = offset };
                bytesField.SetValue(data, null);
            }
        }

        // Entries of destroyed objects go. Called at the start of each pass of BundleTextures and BundleModels.
        internal static void Purge()
        {
            lock (Gate)
            {
                var dead = new List<object>();
                foreach (var key in Entries.Keys) if (key is UnityEngine.Object unity && unity == null) dead.Add(key);
                foreach (var key in dead) Entries.Remove(key);
            }
        }

        private static bool ReadBytes(object __instance, ref byte[] __result)
        {
            Entry entry;
            lock (Gate)
            {
                if (!Entries.TryGetValue(__instance, out entry)) return true;
            }
            byte[] bytes;
            try
            {
                bytes = entry.Path != null ? File.ReadAllBytes(entry.Path) : ParkFile.Read(entry.Offset, entry.Length);
            }
            catch (Exception)
            {
                Debug.LogError("[LoadSpeed] model bytes could not be read: " + entry.Name + " from " + (entry.Path ?? "the parked file"));
                throw;
            }
            ++Reads;
            if (entry.Path == null) ++ParkedReads;
            if (Verify && entry.Path != null && (entry.Original == null || !entry.Original.SequenceEqual(bytes))) ++Mismatches;
            if (entry.Path != null && bytes.Length != entry.Length) Debug.LogWarning("[LoadSpeed] model file changed since the game started: " + entry.Path);
            __result = bytes;
            return false;
        }

        internal static string Summary() => $"modelFiles={(Enabled ? "on" : "off")} modelFilesDropped={Files} modelFilesMB={Bytes >> 20} modelFileReads={Reads} modelFileMismatches={(Verify ? Mismatches.ToString() : "unchecked")}";
    }
}
