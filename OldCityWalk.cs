using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace LoadSpeed
{
    // The deep pass of OldCityLists. Walks the objects of other mods, from their static fields and from the
    // project singletons, and removes the old city's keys, values and event handlers that they hold. No Unity or game
    // reference here: the caller gives the tests (old, old value, mod type), so this class is tested offline. The object,
    // entry and time limits stop the walk for good; changes made before that stay.
    internal sealed class OldCityWalk
    {
        private const int MaxDepth = 8; // deeper objects are skipped; the other limits stop the walk
        private const int MaxObjects = 200000;
        private const int MaxEntries = 500000;
        private const long MaxMilliseconds = 1500;
        private const int MaxArrayScan = 5000;
        private const int MaxLogs = 20;
        private const int MaxFailureLogs = 5;

        // Results, public so that the caller can log them.
        public int Objects, Collections, Changed, Removed, Handlers, Released, LeftReferences, LeftLists, Failures;
        // Static fields that point straight at an old object are set to null. Readonly fields and fields inside objects stay.
        public bool ReleaseStatics;
        public bool Stopped;

        // Exact generic definitions only: a subclass of one of these is not touched.
        private static readonly HashSet<Type> CollectionDefinitions = new HashSet<Type>
        {
            typeof(HashSet<>), typeof(SortedSet<>), typeof(Dictionary<,>), typeof(SortedDictionary<,>), typeof(ConcurrentDictionary<,>),
            typeof(List<>), typeof(Queue<>), typeof(Stack<>), typeof(LinkedList<>),
        };

        private readonly Func<object, bool> oldTest;
        private readonly Func<object, bool> oldValueTest;
        private readonly Func<Type, bool> modTest;
        private readonly Action<string> logger;
        private readonly Dictionary<Type, FieldInfo[]> fieldCache = new Dictionary<Type, FieldInfo[]>();
        private HashSet<object> visited;
        private Queue<Item> queue;
        private Stopwatch watch;
        private int entriesExamined, leftReferenceLogs, leftListLogs, failureLogs;

        private struct Item
        {
            public object Value;
            public string Path;
            public int Depth;
            public bool Paired;
        }

        internal OldCityWalk(Func<object, bool> old, Func<object, bool> oldValue, Func<Type, bool> modType, Action<string> log)
        {
            oldTest = old;
            oldValueTest = oldValue;
            modTest = modType;
            logger = log;
        }

        // Walks everything reachable from root. The path is for the log only.
        internal void Visit(object root, string path)
        {
            if (root == null || Stopped) return;
            try
            {
                StartClock();
                Enqueue(root, path, 0, false);
                Drain();
            }
            catch (Exception e) { Fail(path, e); }
        }

        // The static fields of ONE declaring type, already read. The paired flags need all of them together.
        internal void VisitStatics(IEnumerable<KeyValuePair<FieldInfo, object>> fields)
        {
            if (fields == null || Stopped) return;
            try
            {
                StartClock();
                var list = new List<KeyValuePair<FieldInfo, object>>(fields);
                var sizes = new int[list.Count];
                for (var i = 0; i < list.Count; i++) sizes[i] = SizeOf(list[i].Value);
                for (var i = 0; i < list.Count; i++)
                {
                    var field = list[i].Key;
                    var value = list[i].Value;
                    if (value == null) continue;
                    var path = field.DeclaringType.FullName + "." + field.Name;
                    try
                    {
                        if (value is Delegate handlers)
                        {
                            if (!field.IsInitOnly) CleanHandlers(null, field, handlers, path);
                            continue;
                        }
                        if (OldKey(value))
                        {
                            if (!ReleaseStatics || field.IsInitOnly || !OldValue(value)) { SingleLeft(path); continue; }
                            field.SetValue(null, null);
                            ++Released;
                            logger("static reference released: " + path);
                            continue;
                        }
                        var type = value.GetType();
                        if (Worth(type)) Enqueue(value, path, 0, IsListKind(type) && sizes[i] > 0 && HasTwin(sizes, i));
                    }
                    catch (Exception e) { Fail(path, e); }
                }
                Drain();
            }
            catch (Exception e) { Fail("statics", e); }
        }

        // Drops the visited set and the queue. Holding them would keep the old city alive.
        internal void Done()
        {
            if (visited != null) visited.Clear();
            visited = null;
            if (queue != null) queue.Clear();
            queue = null;
        }

        // The watch starts at the first visit.
        private void StartClock()
        {
            if (watch == null) watch = Stopwatch.StartNew();
        }

        private void Enqueue(object value, string path, int depth, bool paired)
        {
            if (queue == null) queue = new Queue<Item>();
            queue.Enqueue(new Item { Value = value, Path = path, Depth = depth, Paired = paired });
        }

        // Handles the queue one item at a time. Items already visited are skipped.
        private void Drain()
        {
            if (visited == null) visited = new HashSet<object>(new ByReference());
            while (queue != null && queue.Count > 0 && !Stopped)
            {
                var item = queue.Dequeue();
                if (item.Depth > MaxDepth || visited.Contains(item.Value)) continue;
                if (Limited()) return;
                visited.Add(item.Value);
                ++Objects;
                try { ProcessItem(item); }
                catch (Exception e) { Fail(item.Path, e); }
            }
        }

        // True when a limit is hit. The walk stops for good then.
        private bool Limited()
        {
            if (Objects >= MaxObjects) return Stop("objects");
            if (watch.ElapsedMilliseconds > MaxMilliseconds) return Stop("time");
            return false;
        }

        private bool Stop(string limit)
        {
            Stopped = true;
            logger("stopped: " + limit + " limit reached");
            return true;
        }

        // Counts the entries to examine. False when that passes the limit: the walk stops and the entries are left alone.
        private bool Budget(int count)
        {
            if (entriesExamined + count <= MaxEntries)
            {
                entriesExamined += count;
                return true;
            }
            Stop("entries");
            return false;
        }

        private void ProcessItem(Item item)
        {
            var value = item.Value;
            if (value is Delegate) return; // handlers are cleaned from their fields, not as objects
            if (value is Array array) { ScanArray(array, item.Path); return; }
            var type = value.GetType();
            if (type.IsValueType) return;
            if (IsCollectionKind(type)) { ProcessCollection(value, type, item); return; }
            if (!modTest(type) || IsSkippedObject(value)) return;
            ProcessObject(value, type, item);
        }

        // Arrays are only reported, never changed: an old element in a reference array is counted once.
        private void ScanArray(Array array, string path)
        {
            var element = array.GetType().GetElementType();
            if (element == null || element.IsValueType) return;
            var count = Math.Min(array.Length, MaxArrayScan);
            if (!Budget(count)) return;
            for (var i = 0; i < count; i++)
            {
                if (OldKey(array.GetValue(i)))
                {
                    SingleLeft(path);
                    return;
                }
            }
        }

        private void ProcessCollection(object collection, Type type, Item item)
        {
            if (AllPlain(type.GetGenericArguments())) return;
            ++Collections;
            var definition = type.GetGenericTypeDefinition();
            var count = (int)type.GetProperty("Count").GetValue(collection);
            if (!Budget(count)) return;
            if (definition == typeof(Dictionary<,>) || definition == typeof(SortedDictionary<,>) || definition == typeof(ConcurrentDictionary<,>))
                ProcessDictionary(collection, type, definition == typeof(ConcurrentDictionary<,>), item);
            else if (definition == typeof(HashSet<>) || definition == typeof(SortedSet<>))
                ProcessSet(collection, type, item);
            else
                ProcessList(collection, type, item);
        }

        // Copies the entries first, then removes. A dictionary entry goes when its key or its value is old.
        private void ProcessDictionary(object collection, Type type, bool concurrent, Item item)
        {
            var pairs = new List<KeyValuePair<object, object>>();
            foreach (DictionaryEntry entry in (IDictionary)collection) pairs.Add(new KeyValuePair<object, object>(entry.Key, entry.Value));
            var dead = new List<object>();
            var kept = new List<KeyValuePair<object, object>>();
            foreach (var pair in pairs)
            {
                if (OldKey(pair.Key) || OldValue(pair.Value)) dead.Add(pair.Key);
                else kept.Add(pair);
            }
            var removed = 0;
            foreach (var key in dead)
                if (RemoveOne(type, collection, key, concurrent)) ++removed;
            Report(item.Path, removed, pairs.Count);
            foreach (var pair in kept)
            {
                QueueEntry(pair.Key, item.Path + "[]", item.Depth);
                QueueEntry(pair.Value, item.Path + "[]", item.Depth);
            }
        }

        private void ProcessSet(object collection, Type type, Item item)
        {
            var elements = new List<object>();
            foreach (var element in (IEnumerable)collection) elements.Add(element);
            var dead = new List<object>();
            var kept = new List<object>();
            foreach (var element in elements)
            {
                if (OldKey(element)) dead.Add(element);
                else kept.Add(element);
            }
            var removed = 0;
            foreach (var element in dead)
                if (RemoveOne(type, collection, element, false)) ++removed;
            Report(item.Path, removed, elements.Count);
            foreach (var element in kept) QueueEntry(element, item.Path + "[]", item.Depth);
        }

        // Lists: a single entry is never removed, because the position matters. When every entry is old, the list is
        // cleared, unless it is paired with another list of the same holder. The value test is used, so a list of
        // destroyed textures or materials stays.
        private void ProcessList(object collection, Type type, Item item)
        {
            var entries = new List<object>();
            foreach (var entry in (IEnumerable)collection) entries.Add(entry);
            var nonNull = 0;
            var oldCount = 0;
            foreach (var entry in entries)
            {
                if (entry == null) continue;
                ++nonNull;
                if (OldValue(entry)) ++oldCount;
            }
            var allOld = nonNull > 0 && oldCount == nonNull;
            if (allOld && !item.Paired)
            {
                type.GetMethod("Clear", Type.EmptyTypes).Invoke(collection, null);
                Report(item.Path, entries.Count, entries.Count);
                return;
            }
            if (oldCount > 0)
            {
                ++LeftLists;
                if (leftListLogs++ < MaxLogs)
                    logger((allOld ? "left as is, paired with another list: " : "left as is, part of it is current: ") + item.Path);
            }
            foreach (var entry in entries) QueueEntry(entry, item.Path + "[]", item.Depth);
        }

        // The fields of an object of a mod type. Each field is read first, so the paired flags use the counts before any change.
        private void ProcessObject(object owner, Type type, Item item)
        {
            var fields = FieldsOf(type);
            var values = new object[fields.Length];
            var sizes = new int[fields.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                values[i] = fields[i].GetValue(owner);
                sizes[i] = SizeOf(values[i]);
            }
            for (var i = 0; i < fields.Length; i++)
            {
                var value = values[i];
                if (value == null) continue;
                var field = fields[i];
                var path = item.Path + "." + field.Name;
                if (value is Delegate handlers)
                {
                    if (!field.IsInitOnly) CleanHandlers(owner, field, handlers, path);
                    continue;
                }
                if (OldKey(value)) { SingleLeft(path); continue; }
                var valueType = value.GetType();
                if (!Worth(valueType)) continue;
                Enqueue(value, path, item.Depth + 1, IsListKind(valueType) && sizes[i] > 0 && HasTwin(sizes, i));
            }
        }

        // Removes the handlers whose target is old. A static field has no owner: SetValue(null, ...) is used then.
        private void CleanHandlers(object owner, FieldInfo field, Delegate value, string path)
        {
            var all = value.GetInvocationList();
            Delegate kept = null;
            var removed = 0;
            foreach (var handler in all)
            {
                if (handler.Target != null && OldKey(handler.Target))
                {
                    ++removed;
                    continue;
                }
                kept = kept == null ? handler : Delegate.Combine(kept, handler);
            }
            if (removed == 0) return;
            field.SetValue(owner, kept);
            Handlers += removed;
            logger(path + " handlers removed " + removed + " of " + all.Length);
        }

        private void QueueEntry(object value, string path, int parentDepth)
        {
            if (value == null || value.GetType().IsValueType || !Worth(value.GetType())) return;
            Enqueue(value, path, parentDepth + 1, false); // entries of a collection are never paired
        }

        private void Report(string path, int removed, int total)
        {
            if (removed == 0) return;
            ++Changed;
            Removed += removed;
            logger(path + " removed " + removed + " of " + total);
        }

        private void SingleLeft(string path)
        {
            ++LeftReferences;
            if (leftReferenceLogs++ < MaxLogs) logger("single reference left as is: " + path);
        }

        private void Fail(string path, Exception e)
        {
            ++Failures;
            if (failureLogs++ < MaxFailureLogs) logger("failure at " + path + ": " + e.Message);
        }

        // Removes one key. ConcurrentDictionary has no public Remove(key), so TryRemove is used there.
        private static bool RemoveOne(Type type, object collection, object key, bool concurrent)
        {
            var arguments = type.GetGenericArguments();
            if (concurrent)
            {
                var tryRemove = type.GetMethod("TryRemove", new[] { arguments[0], arguments[1].MakeByRefType() });
                return (bool)tryRemove.Invoke(collection, new object[] { key, null });
            }
            var remove = type.GetMethod("Remove", new[] { arguments[0] });
            return (bool)remove.Invoke(collection, new object[] { key });
        }

        // True for a List, HashSet or Queue with at least one entry whose entries all pass the test. Stops at the first that does not.
        internal static bool AllEntries(object collection, Func<object, bool> test)
        {
            var type = collection.GetType();
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            if (definition != typeof(List<>) && definition != typeof(HashSet<>) && definition != typeof(Queue<>)) return false;
            if (type.GetGenericArguments()[0].IsValueType) return false;
            var any = false;
            foreach (var entry in (IEnumerable)collection)
            {
                if (entry == null) continue;
                if (!test(entry)) return false;
                any = true;
            }
            return any;
        }

        // Only reference values are tested. Null and boxed values are never old.
        private bool OldKey(object value) => value != null && !value.GetType().IsValueType && oldTest(value);

        private bool OldValue(object value) => value != null && !value.GetType().IsValueType && oldValueTest(value);

        // Worth a visit: a collection of the kinds above (unless all its type arguments are plain), or an object of a mod type.
        private bool Worth(Type type)
        {
            if (type.IsValueType) return false;
            if (IsCollectionKind(type)) return !AllPlain(type.GetGenericArguments());
            return modTest(type);
        }

        private static bool IsCollectionKind(Type type) =>
            type.IsGenericType && CollectionDefinitions.Contains(type.GetGenericTypeDefinition());

        private static bool IsListKind(Type type)
        {
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            return definition == typeof(List<>) || definition == typeof(Queue<>) || definition == typeof(Stack<>) || definition == typeof(LinkedList<>);
        }

        // Kinds whose count is compared with the other fields of the same holder.
        private static bool IsPairKind(Type type)
        {
            if (type.IsArray) return true;
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            return IsListKind(type) || definition == typeof(Dictionary<,>) || definition == typeof(HashSet<>);
        }

        // Count of a list, dictionary, set or array; -1 for anything else.
        private static int SizeOf(object value)
        {
            if (value == null) return -1;
            if (value is Array array) return array.Length;
            var type = value.GetType();
            if (!IsPairKind(type)) return -1;
            return (int)type.GetProperty("Count").GetValue(value);
        }

        // A list is paired when another field of the same holder has the same count, and that count is above zero.
        private static bool HasTwin(int[] sizes, int index)
        {
            for (var j = 0; j < sizes.Length; j++)
                if (j != index && sizes[j] == sizes[index]) return true;
            return false;
        }

        // True when every type argument is a value type, string or Type: such a collection cannot hold a mod's object.
        private static bool AllPlain(Type[] arguments)
        {
            foreach (var argument in arguments)
                if (!argument.IsValueType && argument != typeof(string) && argument != typeof(Type)) return false;
            return true;
        }

        private static bool IsSkippedObject(object value) =>
            value is string || value is Type || value is System.Reflection.MemberInfo || value is Assembly
            || value is Thread || value is Task;

        // Instance fields of reference type, of the class and its base classes while they are mod types. Cached per type.
        private FieldInfo[] FieldsOf(Type type)
        {
            if (fieldCache.TryGetValue(type, out var cached)) return cached;
            var list = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object) && modTest(t); t = t.BaseType)
                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!field.FieldType.IsValueType) list.Add(field);
            var fields = list.ToArray();
            fieldCache[type] = fields;
            return fields;
        }

        // Visited objects are compared by reference, not by Equals.
        private sealed class ByReference : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
