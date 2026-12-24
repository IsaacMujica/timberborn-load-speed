using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace LoadSpeed
{
    // The model reader pulls every vertex number out of the file with BitConverter.ToSingle(byte[], int),
    // which checks the arguments on each call. Vertex data is read in bulk, so a plain read is enough. The reader keeps
    // BitConverter's exceptions for bad indexes: any read outside the array falls back to BitConverter itself.
    internal static class ModelNumbers
    {
        internal static bool Enabled;
        internal static long Methods, Replaced;

        internal static void Install(Harmony harmony)
        {
            var type = AccessTools.TypeByName("Timberborn.Timbermesh.TimbermeshExtensions");
            if (type == null) throw new MissingMethodException("Timberborn.Timbermesh.TimbermeshExtensions not found");
            var names = new[] { "ReadFloat2", "ReadFloat3", "ReadFloat4" };
            foreach (var name in names)
            {
                var method = AccessTools.Method(type, name);
                if (method == null) throw new MissingMethodException(name + " not found");
                var blocked = PatchOwners.Others(method);
                if (blocked != null) throw new InvalidOperationException(name + " patched by " + blocked);
                harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ModelNumbers), nameof(Transpiler)));
            }
        }

        // Replaces each call to BitConverter.ToSingle(byte[], int) with ReadSingle. A method with no such call is an error.
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var target = typeof(BitConverter).GetMethod(nameof(BitConverter.ToSingle), new[] { typeof(byte[]), typeof(int) });
            var replacement = AccessTools.Method(typeof(ModelNumbers), nameof(ReadSingle));
            if (target == null || replacement == null) throw new MissingMethodException("BitConverter.ToSingle or ReadSingle not found");
            var list = new List<CodeInstruction>(instructions);
            var count = 0;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(target))
                {
                    list[i] = new CodeInstruction(OpCodes.Call, replacement);
                    count++;
                }
            }
            if (count == 0) throw new InvalidOperationException(original.Name + ": no BitConverter.ToSingle call to replace");
            Methods++;
            Replaced += count;
            return list;
        }

        // Plain read for an index inside the array; anything else is left to BitConverter, which throws as before.
        internal static unsafe float ReadSingle(byte[] bytes, int index)
        {
            if (bytes == null || index < 0 || index > bytes.Length - 4) return BitConverter.ToSingle(bytes, index);
            fixed (byte* p = &bytes[index]) return *(float*)p;
        }

        internal static string Summary() =>
            "methods " + Methods + ", reads replaced at " + Replaced + " call sites";
    }
}
