using System;
using HarmonyLib;
using UnityEngine;

namespace LoadSpeed
{
    // DateTime.Now asks the time-zone service on every read. Logging and timing code reads it many
    // times per frame during a load. This keeps the zone offset for one second and builds Now from DateTime.UtcNow.
    // Ambiguous local times (the repeated hour at a clock change) and seconds where the offset changes keep the stock
    // getter. MoreModLogsClock changes the callers in that mod, not this getter, so both can be on.
    internal static class LocalClock
    {
        internal static bool Enabled, Verify;
        internal static long Fast, Stock, Refreshes, Mismatches;
        private static int logged;
        private static bool broken;

        private sealed class Holder
        {
            internal readonly long OffsetTicks;
            internal readonly long ValidUntilUtcTicks;
            internal readonly bool Ambiguous;

            internal Holder(long offsetTicks, long validUntilUtcTicks, bool ambiguous)
            {
                OffsetTicks = offsetTicks;
                ValidUntilUtcTicks = validUntilUtcTicks;
                Ambiguous = ambiguous;
            }
        }

        // Replaced as a whole by reference, never edited, so readers on other threads see one consistent holder.
        private static volatile Holder current;

        internal static void Install(Harmony harmony)
        {
            var getter = AccessTools.PropertyGetter(typeof(DateTime), nameof(DateTime.Now));
            if (getter == null) throw new MissingMethodException("DateTime.Now getter not found");
            var blocked = PatchOwners.Blocking(getter);
            if (blocked != null) throw new InvalidOperationException("DateTime.Now patched by " + blocked);
            harmony.Patch(getter, prefix: new HarmonyMethod(typeof(LocalClock), nameof(Prefix)));
        }

        // Returns false (stock getter skipped, __result set) when the cached offset answered.
        private static bool Prefix(ref DateTime __result)
        {
            if (!Enabled || broken) return true;
            try
            {
                var utc = DateTime.UtcNow.Ticks;
                var holder = current;
                if (holder == null || utc >= holder.ValidUntilUtcTicks)
                {
                    holder = Refresh(utc);
                    current = holder;
                }
                if (holder.Ambiguous) { Stock++; return true; }
                var local = new DateTime(utc + holder.OffsetTicks, DateTimeKind.Local);
                if (Verify)
                {
                    var real = StockNow();
                    if (real.Ticks / TimeSpan.TicksPerSecond != local.Ticks / TimeSpan.TicksPerSecond || real.Kind != DateTimeKind.Local)
                    {
                        Mismatches++;
                        if (logged++ < 5) Debug.Log("[LoadSpeed] local clock differs: fast " + local + ", stock " + real);
                        Stock++;
                        return true;
                    }
                }
                Fast++;
                __result = local;
                return false;
            }
            catch (Exception e)
            {
                broken = true;
                Debug.LogError("[LoadSpeed] local clock off for the rest of the session, stock kept: " + e);
                return true;
            }
        }

        // The zone offset at the start of the second, and whether the second is safe to answer from that offset.
        private static Holder Refresh(long utcTicks)
        {
            Refreshes++;
            var zone = TimeZoneInfo.Local;
            var start = new DateTime(utcTicks, DateTimeKind.Utc);
            var end = new DateTime(utcTicks + TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var offset = zone.GetUtcOffset(start).Ticks;
            var offsetAtEnd = zone.GetUtcOffset(end).Ticks;
            var localStart = new DateTime(utcTicks + offset, DateTimeKind.Unspecified);
            var ambiguous = offset != offsetAtEnd || zone.IsAmbiguousTime(localStart);
            return new Holder(offset, utcTicks + TimeSpan.TicksPerSecond, ambiguous);
        }

        // The stock getter's value, read through the original time-zone path only when Verify asks for it.
        private static DateTime StockNow() => DateTime.UtcNow.ToLocalTime();

        internal static string Summary() =>
            "fast " + Fast + ", stock " + Stock + ", refreshes " + Refreshes + ", mismatches " + Mismatches + (broken ? ", broken" : "");
    }
}
