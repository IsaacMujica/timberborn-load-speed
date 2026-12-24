using System;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // string.StartsWith(string) uses the current culture, which costs a language-aware comparison for every check made
    // while a save loads. For plain ASCII text in the usual languages the answer is the same as an ordinal walk of the
    // characters, so that walk answers instead. Anything else (other characters, other cultures, null or empty input)
    // keeps the stock call.
    internal static class TextPrefix
    {
        internal static bool Enabled, Verify;
        internal static long Fast, Stock, Mismatches;
        private static int logged;
        private static CultureInfo lastAllowed;

        // 0 = false, 1 = true, 2 = stock call needed.
        internal const int No = 0, Yes = 1, NeedStock = 2;

        internal static void Install(Harmony harmony)
        {
            var method = AccessTools.Method(typeof(string), nameof(string.StartsWith), new[] { typeof(string) });
            if (method == null) throw new MissingMethodException("string.StartsWith(string) not found");
            var blocked = PatchOwners.Blocking(method);
            if (blocked != null) throw new InvalidOperationException("StartsWith patched by " + blocked);
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(TextPrefix), nameof(Prefix)));
        }

        // Returns false (stock skipped, __result set) when the fast walk answered.
        private static bool Prefix(string __instance, string __0, ref bool __result)
        {
            if (!Enabled) return true;
            if (__0 == null || __0.Length == 0 || __instance == null) { Stock++; return true; }
            if (ReferenceEquals(__instance, __0)) { __result = true; Fast++; return false; }
            if (!Allowed()) { Stock++; return true; }
            var answer = Decide(__instance, __0);
            if (answer == NeedStock) { Stock++; return true; }
            var expected = answer == Yes;
            if (Verify)
            {
                var real = __instance.StartsWith(__0, StringComparison.CurrentCulture);
                if (real != expected)
                {
                    Mismatches++;
                    if (logged++ < 5) Debug.Log("[LoadSpeed] StartsWith differs: text " + __instance.Length + " chars, fast " + expected + ", stock " + real);
                    Stock++;
                    return true;
                }
            }
            Fast++;
            __result = expected;
            return false;
        }

        // Languages without letter pairs that sort as one letter (such as Czech ch); traditional Spanish sorting has them. The last allowed culture is remembered by reference.
        private static bool Allowed()
        {
            var culture = CultureInfo.CurrentCulture;
            if (ReferenceEquals(culture, lastAllowed)) return true;
            switch (culture.TwoLetterISOLanguageName)
            {
                case "iv": case "en": case "es": case "de": case "fr": case "pt": case "it":
                case "ru": case "ja": case "zh": case "ko": case "pl": case "uk": case "nl":
                    break;
                default:
                    return false;
            }
            if (culture.Name == "es-ES_tradnl") return false;
            lastAllowed = culture;
            return true;
        }

        private static bool Plain(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
            c == '/' || c == '\\' || c == '.' || c == '_' || c == ':' || c == ' ';

        // Walks the prefix. Any character outside the plain set means the stock call decides.
        internal static int Decide(string text, string prefix)
        {
            for (var i = 0; i < prefix.Length; i++)
            {
                var p = prefix[i];
                if (!Plain(p)) return NeedStock;
                if (i >= text.Length) return No;
                var t = text[i];
                if (!Plain(t)) return NeedStock;
                if (t != p) return No;
            }
            if (text.Length == prefix.Length) return Yes;
            return Plain(text[prefix.Length]) ? Yes : NeedStock;
        }

        internal static string Summary() =>
            "fast " + Fast + ", stock " + Stock + ", mismatches " + Mismatches;
    }
}
