using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Generic search (diagnostic only, -loadSpeedEventCensus). Per-entity EventBus subscribers that hear every
    // entity event are what made tube trackers and Japanese Buttress slow; this lists, after the load, each event type's
    // subscriber count and the subscriber types behind the busiest ones, for the game and every mod alike, so the next
    // generic fix can be picked from data. Read-only.
    internal static class EventCensus
    {
        internal static bool Enabled;
        private static EventBus bus;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            harmony.Patch(AccessTools.Method(typeof(EventBus), nameof(EventBus.Register)), postfix: new HarmonyMethod(typeof(EventCensus), nameof(Capture)));
        }

        private static void Capture(EventBus __instance) => bus = __instance;

        internal static void Report()
        {
            if (!Enabled || bus == null) return;
            var registry = AccessTools.Field(typeof(EventBus), "_subscriptions").GetValue(bus);
            var map = (IDictionary)AccessTools.Field(registry.GetType(), "_subscriptions").GetValue(registry);
            var rows = map.Keys.Cast<Type>().Select(t => (t, subs: (IDictionary)map[t])).OrderByDescending(r => r.subs.Count).Take(12).ToList();
            foreach (var (t, subs) in rows)
            {
                var byType = subs.Keys.Cast<object>().GroupBy(o => o.GetType().FullName).OrderByDescending(g => g.Count()).Take(6)
                    .Select(g => g.Key + "=" + g.Count());
                Debug.Log($"[LoadSpeed] event census {t.Name}: subscribers={subs.Count} top: {string.Join(", ", byType)}");
            }
        }
    }
}
