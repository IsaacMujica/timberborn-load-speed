using System;
using System.Reflection;
using HarmonyLib;
using Timberborn.BlockSystem;
using Timberborn.Common;
using UnityEngine;

namespace LoadSpeed
{
    // The game keeps two arrays with one 80-byte WorldBlock per map cell (256 x 256 x 48 cells = 240 MB each):
    // BlockService._blocks for placed objects and PreviewBlockService._blocks for placement previews. Array3D<T> answers
    // a coordinate outside its size with the default value, which is exactly what an empty cell holds. So the preview
    // array starts with size zero and gets its full size at the first preview, and the main array starts with 8 height
    // layers (z is height) and grows by 8 layers when something is placed higher. Map size and Contains stay the full map.
    internal static class MapArrays
    {
        internal static bool Preview = true, Trim = true, Verify;
        internal static int PreviewFull, Grown, Layers, FullLayers;

        private static AccessTools.FieldRef<Array3D<WorldBlock>, WorldBlock[,,]> valuesRef;
        private static AccessTools.FieldRef<Array3D<WorldBlock>, Vector3Int> sizeRef;
        private static FieldInfo previewBlocks, previewService;
        private static FieldInfo blockBlocks, mapSizeField;
        private static MethodInfo blockSizeSet, totalSize;
        private static AccessTools.FieldRef<object, Array3D<WorldBlock>> blockBlocksRef;
        private static AccessTools.FieldRef<PreviewBlockService, Array3D<WorldBlock>> previewBlocksRef;

        // Array3D keeps its data in _values and its size in _size; Resize sets both on the same instance.
        private static void ResolveArrayFields()
        {
            if (valuesRef != null) return;
            var values = AccessTools.FieldRefAccess<Array3D<WorldBlock>, WorldBlock[,,]>("_values");
            var size = AccessTools.FieldRefAccess<Array3D<WorldBlock>, Vector3Int>("_size");
            valuesRef = values;
            sizeRef = size;
        }

        // Copies every old cell that fits in the new size; the rest of the new array keeps the default value.
        internal static void Resize(Array3D<WorldBlock> map, Vector3Int size)
        {
            var oldValues = valuesRef(map);
            var oldSize = sizeRef(map);
            var values = new WorldBlock[size.x, size.y, size.z];
            var before = Verify ? CountObjects(oldValues) : 0;
            if (oldValues != null)
                for (var x = 0; x < oldSize.x; x++)
                    for (var y = 0; y < oldSize.y; y++)
                        for (var z = 0; z < oldSize.z; z++)
                            if (x < size.x && y < size.y && z < size.z) values[x, y, z] = oldValues[x, y, z];
            valuesRef(map) = values; // values first, then size, on the same instance
            sizeRef(map) = size;
            if (Verify)
            {
                var after = CountObjects(values);
                if (after != before) Debug.LogError($"[LoadSpeed] map array copy lost cells: {before} -> {after}");
            }
        }

        private static int CountObjects(WorldBlock[,,] values)
        {
            if (values == null) return 0;
            var count = 0;
            for (var x = 0; x < values.GetLength(0); x++)
                for (var y = 0; y < values.GetLength(1); y++)
                    for (var z = 0; z < values.GetLength(2); z++)
                        if (values[x, y, z].HasAnyObject) ++count;
            return count;
        }

        internal static void InstallPreview(Harmony harmony)
        {
            if (!Preview) return;
            // Every target is resolved before the first patch, so a missing member leaves this switch stock.
            ResolveArrayFields();
            var type = typeof(PreviewBlockService);
            var load = AccessTools.Method(type, "Load") ?? throw new MissingMethodException("PreviewBlockService.Load");
            var setPreview = AccessTools.Method(type, "SetPreview", new[] { typeof(BlockObject) }) ?? throw new MissingMethodException("PreviewBlockService.SetPreview(BlockObject)");
            var blocks = AccessTools.Field(type, "_blocks") ?? throw new MissingFieldException("PreviewBlockService._blocks");
            var service = AccessTools.Field(type, "_blockService") ?? throw new MissingFieldException("PreviewBlockService._blockService");
            previewBlocks = blocks;
            previewService = service;
            previewBlocksRef = AccessTools.FieldRefAccess<PreviewBlockService, Array3D<WorldBlock>>("_blocks");
            harmony.Patch(load, prefix: new HarmonyMethod(typeof(MapArrays), nameof(LoadPrefix)));
            harmony.Patch(setPreview, prefix: new HarmonyMethod(typeof(MapArrays), nameof(SetPreviewPrefix)));
        }

        private static bool LoadPrefix(object __instance)
        {
            previewBlocks.SetValue(__instance, new Array3D<WorldBlock>(Vector3Int.zero, () => default));
            return false;
        }

        private static void SetPreviewPrefix(object __instance)
        {
            var blocks = previewBlocksRef((PreviewBlockService)__instance);
            var service = (IBlockService)previewService.GetValue(__instance);
            if (sizeRef(blocks) != Vector3Int.zero || service.Size == Vector3Int.zero) return;
            Resize(blocks, service.Size);
            ++PreviewFull;
        }

        internal static void InstallTrim(Harmony harmony)
        {
            if (!Trim) return;
            // Every target is resolved before the first patch, so a missing member leaves this switch stock.
            ResolveArrayFields();
            var type = Types.ByName("Timberborn.BlockSystem.BlockService") ?? throw new TypeLoadException("Timberborn.BlockSystem.BlockService");
            var init = AccessTools.Method(type, "InitializeArrays", Type.EmptyTypes) ?? throw new MissingMethodException("BlockService.InitializeArrays()");
            var contains = AccessTools.Method(type, "Contains", new[] { typeof(Vector3Int) }) ?? throw new MissingMethodException("BlockService.Contains(Vector3Int)");
            var setObject = AccessTools.Method(type, "SetObject", new[] { typeof(BlockObject) }) ?? throw new MissingMethodException("BlockService.SetObject(BlockObject)");
            var blocks = AccessTools.Field(type, "_blocks") ?? throw new MissingFieldException("BlockService._blocks");
            var mapSize = AccessTools.Field(type, "_mapSize") ?? throw new MissingFieldException("BlockService._mapSize");
            if (!typeof(IBlockService).IsAssignableFrom(type)) throw new InvalidCastException("BlockService does not implement IBlockService");
            var sizeSet = AccessTools.PropertySetter(type, "Size") ?? throw new MissingMethodException("BlockService.Size setter");
            var total = AccessTools.PropertyGetter(mapSize.FieldType, "TotalSize") ?? throw new MissingMethodException("MapSize.TotalSize getter");
            blockBlocks = blocks;
            blockBlocksRef = AccessTools.FieldRefAccess<object, Array3D<WorldBlock>>(blocks);
            mapSizeField = mapSize;
            blockSizeSet = sizeSet;
            totalSize = total;
            harmony.Patch(init, prefix: new HarmonyMethod(typeof(MapArrays), nameof(InitializeArraysPrefix)));
            harmony.Patch(contains, prefix: new HarmonyMethod(typeof(MapArrays), nameof(ContainsPrefix)));
            // Highest priority so the layer check runs before any other prefix; the original is never skipped.
            harmony.Patch(setObject, prefix: new HarmonyMethod(typeof(MapArrays), nameof(SetObjectPrefix)) { priority = Priority.First });
        }

        private static bool InitializeArraysPrefix(object __instance)
        {
            var total = (Vector3Int)totalSize.Invoke(mapSizeField.GetValue(__instance), null);
            var layers = Mathf.Min(8, total.z);
            blockSizeSet.Invoke(__instance, new object[] { total });
            blockBlocks.SetValue(__instance, new Array3D<WorldBlock>(new Vector3Int(total.x, total.y, layers), () => default));
            FullLayers = total.z;
            Layers = layers;
            return false;
        }

        // Uses Size, not the array size: the game asks this to decide what fits on the map.
        private static bool ContainsPrefix(object __instance, Vector3Int __0, ref bool __result)
        {
            var size = ((IBlockService)__instance).Size;
            __result = __0.x >= 0 && __0.y >= 0 && __0.z >= 0 && __0.x < size.x && __0.y < size.y && __0.z < size.z;
            return false;
        }

        // Grows the array to a multiple of 8 layers above the highest cell this object reaches (ignoring cells above Size).
        private static void SetObjectPrefix(object __instance, BlockObject __0)
        {
            var size = ((IBlockService)__instance).Size;
            var top = -1;
            foreach (var block in __0.PositionedBlocks.GetAllBlocks()) top = Highest(top, block.Coordinates.z, size.z);
            if (__0.HasEntrance) top = Highest(top, __0.PositionedEntrance.Coordinates.z, size.z);
            var blocks = blockBlocksRef(__instance);
            var current = sizeRef(blocks);
            if (top < 0 || top < current.z) return;
            var z = Mathf.Min(size.z, (top / 8 + 1) * 8);
            Resize(blocks, new Vector3Int(current.x, current.y, z));
            ++Grown;
            Layers = z;
        }

        private static int Highest(int top, int z, int limit) => z >= 0 && z < limit && z > top ? z : top;

        internal static string Summary() => $"previewMap={(Preview ? "lazy" : "stock")} previewMapFull={PreviewFull} mapLayers={(Trim ? Layers + "/" + FullLayers : "stock")} mapGrown={Grown}";
    }
}
