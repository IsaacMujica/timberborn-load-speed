using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Timberborn.Persistence;
using Timberborn.SerializationSystem;
using Timberborn.WorldSerialization;
using UnityEngine;

namespace LoadSpeed
{
    // A save of a large city left 406 to 646 MB of throwaway data (0.23.2, 2026-12-29), so in one save of three the game
    // had to collect and froze 4 to 5 s. Three things the game makes for each of the 82,000 objects are not needed in a background
    // save:
    // - two more property lists around the parts of an object (WorldSerializer.SerializeSave): the worker writes from the collected
    //   world itself, in the same order;
    // - six boxed numbers for a position: shared ones (DirectSaveJson.Box);
    // - a delegate for each part of an object (SerializedEntity.GetOrAddComponent).
    // Everything in the collected world keeps the game's own types: mods read and change it during the save, such as our
    // SafeRemoval. 0.24.0 stored a position as a Vector3Int, and SafeRemoval could not read it (2026-12-30).
    // When another mod patches one of these methods, the save is collected as before. -loadSpeedVerify compares every byte.
    internal static class LeanSave
    {
        internal static bool Enabled = true;
        private static readonly List<MethodBase> Targets = new List<MethodBase>(); // empty: not installed
        // Asked at every save, because a mod that starts later may patch one of them.
        internal static bool On => Targets.Count > 0 && Targets.TrueForAll(m => PatchOwners.Others(m) == null);
        internal static MethodInfo SerializeSave; // set by AsyncSave.Install; null when background saves are off
        [ThreadStatic] private static bool collecting; // only while the world is collected: other entries go through the game's writer
        private static AccessTools.FieldRef<ObjectSaver, SerializedObject> saverTarget;
        private static AccessTools.FieldRef<SerializedEntity, Dictionary<string, SerializedComponent>> parts;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled || SerializeSave == null) return;
            var targets = new List<MethodBase> { SerializeSave };
            foreach (var m in new[] { "SerializedSingletons", "SerializedEntities", "SerializeEntity", "SerializedComponents" })
                targets.Add(AccessTools.Method(SerializeSave.DeclaringType, m) ?? throw new MissingMethodException(m));
            saverTarget = AccessTools.FieldRefAccess<ObjectSaver, SerializedObject>("_serializedObject");
            parts = AccessTools.FieldRefAccess<SerializedEntity, Dictionary<string, SerializedComponent>>("_components");
            var position = AccessTools.Method(typeof(ObjectSaver), "Set", new[] { typeof(PropertyKey<Vector3Int>), typeof(Vector3Int) }) ?? throw new MissingMethodException("ObjectSaver.Set(Vector3Int)");
            var part = AccessTools.Method(typeof(SerializedEntity), "GetOrAddComponent") ?? throw new MissingMethodException("SerializedEntity.GetOrAddComponent");
            harmony.Patch(position, prefix: new HarmonyMethod(typeof(LeanSave), nameof(PositionPrefix)));
            harmony.Patch(part, prefix: new HarmonyMethod(typeof(LeanSave), nameof(PartPrefix)));
            targets.Add(position);
            targets.Add(part);
            Targets.AddRange(targets);
        }

        internal static World Collect(Func<object> create)
        {
            collecting = true;
            try { return new World((SerializedWorld)create()); }
            finally { collecting = false; }
        }

        private static bool PositionPrefix(ObjectSaver __instance, PropertyKey<Vector3Int> __0, Vector3Int __1)
        {
            if (!collecting) return true;
            DirectSaveJson.Properties(saverTarget(__instance))[__0.Name] = Position(__1);
            return false;
        }

        // What the game's PrimitiveTypeSerialization makes of a Vector3Int.
        private static SerializedObject Position(Vector3Int v) => new SerializedObject(new Dictionary<string, object>(3)
            { { "X", DirectSaveJson.Box(v.x) }, { "Y", DirectSaveJson.Box(v.y) }, { "Z", DirectSaveJson.Box(v.z) } });

        private static bool PartPrefix(SerializedEntity __instance, string __0, ref SerializedComponent __result)
        {
            if (!collecting) return true;
            var all = parts(__instance);
            if (!all.TryGetValue(__0, out __result)) all.Add(__0, __result = new SerializedComponent(__0));
            return false;
        }

        // The same members in the same order as WorldSerializer.SerializeSave makes them.
        internal sealed class World
        {
            private readonly SerializedWorld world;
            private readonly string time = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

            internal World(SerializedWorld world) => this.world = world;

            internal void Write(JsonWriter w)
            {
                w.WriteStartObject();
                w.WritePropertyName("GameVersion"); w.WriteValue(world.Version.Full);
                w.WritePropertyName("Timestamp"); w.WriteValue(time);
                w.WritePropertyName("Singletons");
                w.WriteStartObject();
                foreach (var s in world.Singletons()) { w.WritePropertyName(s.Name); DirectSaveJson.Write(s.Value, w); }
                w.WriteEndObject();
                w.WritePropertyName("Entities");
                w.WriteStartArray();
                foreach (var e in world.Entities())
                {
                    w.WriteStartObject();
                    w.WritePropertyName("Id"); w.WriteValue(e.Id.ToString());
                    w.WritePropertyName("Template"); w.WriteValue(e.TemplateName);
                    w.WritePropertyName("Components");
                    w.WriteStartObject();
                    foreach (var c in parts(e)) { w.WritePropertyName(c.Key); DirectSaveJson.Write(c.Value.Value, w); }
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
    }
}
