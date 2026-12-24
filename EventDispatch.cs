using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace LoadSpeed
{
    // EventBus.PostNow looks up each event's subscriptions in the registry's dictionary and walks them
    // through a Subscription struct on every post. Load posts thousands of events. This keeps one Action<object>[] per
    // event type and runs the same steps as the stock body (posting flag, pending actions, finally order).
    internal static class EventDispatch
    {
        internal static bool Enabled, Verify;
        internal static long Events, Calls, Rebuilds, Mismatches, Broken;
        private static int logged;
        private static bool failed;

        private static object registry; // SubscriptionRegistry is internal; it is reached through reflection
        private static readonly Dictionary<Type, Action<object>[]> ready = new Dictionary<Type, Action<object>[]>();
        private static AccessTools.FieldRef<EventBus, bool> posting;
        private static FieldInfo busRegistry, subscriptions;
        private static Action<EventBus> invokePending;

        internal static void Install(Harmony harmony)
        {
            var post = AccessTools.Method(typeof(EventBus), "PostNow", new[] { typeof(object) });
            var registryType = AccessTools.TypeByName("Timberborn.SingletonSystem.SubscriptionRegistry");
            if (registryType == null) throw new MissingMethodException("SubscriptionRegistry not found");
            var add = AccessTools.Method(registryType, "Add", new[] { typeof(Type), typeof(object), typeof(Action<object>) });
            var removeAll = AccessTools.Method(registryType, "RemoveAll", new[] { typeof(object) });
            var pending = AccessTools.Method(typeof(EventBus), "InvokePendingActions");
            if (post == null || add == null || removeAll == null || pending == null)
                throw new MissingMethodException("EventBus or SubscriptionRegistry member not found");
            // Another owner's transpiler or bool prefix could change what PostNow does; stay stock then.
            var blocked = PatchOwners.Blocking(post);
            if (blocked != null) throw new InvalidOperationException("PostNow patched by " + blocked);
            posting = AccessTools.FieldRefAccess<EventBus, bool>("_posting");
            busRegistry = AccessTools.Field(typeof(EventBus), "_subscriptions");
            subscriptions = AccessTools.Field(registryType, "_subscriptions");
            if (busRegistry == null || subscriptions == null) throw new MissingFieldException("EventBus or SubscriptionRegistry _subscriptions not found");
            invokePending = AccessTools.MethodDelegate<Action<EventBus>>(pending);
            harmony.Patch(post, prefix: new HarmonyMethod(typeof(EventDispatch), nameof(PostNowPrefix)));
            harmony.Patch(add, postfix: new HarmonyMethod(typeof(EventDispatch), nameof(AddPostfix)));
            harmony.Patch(removeAll, postfix: new HarmonyMethod(typeof(EventDispatch), nameof(RemoveAllPostfix)));
        }

        // Same steps as PostNow. Returns false (original skipped) when the cached path ran; true lets the stock body run.
        private static bool PostNowPrefix(EventBus __instance, object __0)
        {
            if (!Enabled || failed) return true;
            Action<object>[] list;
            try
            {
                var reg = busRegistry.GetValue(__instance);
                if (!ReferenceEquals(reg, registry)) { registry = reg; ready.Clear(); }
                // Lookup before any state changes, so a stock fallback leaves nothing behind.
                if (!Listeners(__0.GetType(), out list)) return true;
            }
            catch (Exception e)
            {
                failed = true; Broken++;
                Debug.LogError("[LoadSpeed] event dispatch cache off, stock kept: " + e);
                return true;
            }
            Events++;
            ref var was = ref posting(__instance);
            var before = was;
            was = true;
            try
            {
                if (list != null)
                    for (var i = 0; i < list.Length; i++) { Calls++; list[i](__0); }
            }
            finally
            {
                if (!before) invokePending(__instance);
                was = before;
            }
            return false;
        }

        // The listener array for the event type. False when Verify found the cache differs from the live dictionary.
        private static bool Listeners(Type type, out Action<object>[] list)
        {
            var subs = (Dictionary<Type, Dictionary<object, Action<object>>>)subscriptions.GetValue(registry);
            if (!subs.TryGetValue(type, out var inner)) { list = null; return true; }
            if (ready.TryGetValue(type, out var cached))
            {
                list = cached;
                if (Verify && !SameAsLive(cached, inner)) { list = null; return false; }
                return true;
            }
            var arr = new Action<object>[inner.Count];
            var k = 0;
            foreach (var value in inner.Values) arr[k++] = value;
            ready[type] = arr;
            Rebuilds++;
            list = arr;
            return true;
        }

        private static bool SameAsLive(Action<object>[] cached, Dictionary<object, Action<object>> inner)
        {
            var k = 0;
            foreach (var value in inner.Values)
            {
                if (k >= cached.Length || !ReferenceEquals(cached[k], value)) return Mismatch(k, cached.Length, inner.Count);
                k++;
            }
            return k == cached.Length || Mismatch(k, cached.Length, inner.Count);
        }

        private static bool Mismatch(int at, int cachedLength, int liveLength)
        {
            Mismatches++;
            if (logged++ < 5) Debug.Log("[LoadSpeed] event listeners differ at " + at + ": cached " + cachedLength + ", live " + liveLength);
            return false;
        }

        // A new subscriber changes only its own event type. Other types keep their arrays.
        private static void AddPostfix(object __instance, Type __0)
        {
            if (!ReferenceEquals(__instance, registry)) return;
            ready.Remove(__0);
        }

        // Removing a subscriber can change any event type, so every array is dropped.
        private static void RemoveAllPostfix(object __instance)
        {
            if (ReferenceEquals(__instance, registry)) ready.Clear();
        }

        internal static void ClearScene()
        {
            registry = null;
            ready.Clear();
        }

        internal static string Summary() =>
            "events " + Events + ", calls " + Calls + ", rebuilds " + Rebuilds + ", mismatches " + Mismatches + (Broken > 0 ? ", broken " + Broken : "");
    }
}
