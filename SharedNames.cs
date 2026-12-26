using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // Two mods can have blueprints with the same file name in different folders. SlimVariants finds a
    // building's plan by that short name, so with a shared name the second building could get the first one's parts. The
    // names used at more than one path are collected once the game has listed all blueprints; those templates stay stock.
    internal static class SharedNames
    {
        private static HashSet<string> shared = new HashSet<string>();
        private static FieldInfo byPath;

        internal static void Install(Harmony harmony)
        {
            var service = AccessTools.TypeByName("Timberborn.BlueprintSystem.SpecService");
            var load = service == null ? null : AccessTools.Method(service, "Load", Type.EmptyTypes);
            byPath = service == null ? null : AccessTools.Field(service, "_cachedBlueprintsByPath");
            if (load == null || byPath == null || !typeof(IDictionary).IsAssignableFrom(byPath.FieldType)) throw new MissingMethodException("SpecService.Load or _cachedBlueprintsByPath not found");
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(SharedNames), nameof(LoadPostfix)));
        }

        internal static bool Contains(string name) => shared.Contains(name);

        private static void LoadPostfix(object __instance)
        {
            try
            {
                shared = Find(((IDictionary)byPath.GetValue(__instance)).Keys.Cast<string>());
                if (shared.Count > 0) Debug.Log("[LoadSpeed] blueprint file names used at more than one path (left as the game makes them): " + shared.Count + ", such as " + string.Join(", ", shared.Take(5)));
            }
            catch (Exception e) { Debug.LogError("[LoadSpeed] shared blueprint names not collected: " + e); }
        }

        // Paths may be given with or without the .blueprint and .json endings, and in lower case.
        internal static HashSet<string> Find(IEnumerable<string> paths)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var twice = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                var name = path.Substring(path.LastIndexOfAny(new[] { '/', '\\' }) + 1);
                foreach (var ending in new[] { ".json", ".blueprint" })
                    if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - ending.Length);
                if (!seen.Add(name)) twice.Add(name);
            }
            return twice;
        }
    }
}