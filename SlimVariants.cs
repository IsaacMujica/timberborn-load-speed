using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace LoadSpeed
{
    // Memory work: hidden shape variants are not made until they are shown. The first entity of each template is
    // created in full. Once all its components are awake, this learns which lists of which components hold parts of each hidden variant, then moves the children of the variants
    // out of the game's cached template into an inactive stash. Later entities are cloned with empty variant roots. When
    // a variant becomes the current shape, its children are cloned from the stash and added to the same lists.
    //
    // A template stays stock when anything about its variants cannot be replayed: a field or collection other than a list
    // that points into them, a component that looks one of their objects up by name, a collider in them, or an object
    // that Awake changed. Building previews are always filled completely.
    internal static class SlimVariants
    {
        internal static bool Enabled, Verify;
        internal static long Templates, StockTemplates, SlimEntities, Filled, Failures, Checked, Mismatches, LearnTicks, FillTicks, PaintMismatches;

        private const string HueTurn = "HueAndTurnX.Components.HueTurnComponent";
        private const string EntityMaterials = "Timberborn.Rendering.EntityMaterials";
        private const string Highlightable = "Timberborn.SelectionSystem.HighlightableObject";
        private const string DynamicModel = "Bobingabout.DynamicModel.BobingaboutDynamicModel";
        private const int VerifyEntities = 300, VerifyPaint = 5000;

        // One hop from an object to the next: a field, a list index or a dictionary key.
        private struct Step { public FieldInfo Field; public int Index; public object Key; }

        // A list (or HueAndTurnX's array) that holds parts of a variant, and which parts: transform index and component type.
        private sealed class Target
        {
            public int FromEnd; // the component's place counted from the end: entities get extra components in front
            public Step[] Path;
            public bool Colour;
            public int FullCount;
            public readonly List<(int transform, Type component)> Parts = new List<(int, Type)>();
        }

        private sealed class Variant
        {
            public Transform Stash;
            public string Signature;
            public bool[] Active, Drawn; // per transform, as Awake left them
            public int[] Layers;
            public bool Materials;
            public readonly List<Target> Targets = new List<Target>();
        }

        private sealed class Plan { public string Name; public int FullMaterials; public readonly Dictionary<string, Variant> Variants = new Dictionary<string, Variant>(); }

        private static readonly Dictionary<object, Plan> Plans = new Dictionary<object, Plan>(ByReference.Instance); // null = stock
        private static readonly Dictionary<string, Plan> ByName = new Dictionary<string, Plan>();
        private static readonly List<GameObject> Found = new List<GameObject>(); // name lookups made while a new template's first entity awakes
        private static readonly List<Transform> Buffer = new List<Transform>();
        private static readonly List<GameObject> Painted = new List<GameObject>(); // filled entities whose colours Summary compares (verify only)
        private static readonly List<MeshRenderer> Renderers = new List<MeshRenderer>();
        private static GameObject stashRoot;
        private static bool inPreview, learning;
        private static int instantiating;

        private static Type cacheType, modelType, baseComponent;
        private static FieldInfo cacheComponents, modelsArray, variationModels, variationModel, currentModel, variationsBlock, childMaterials, highlighted, highlightColorer, dynamicModels, dynamicCurrent;
        private static PropertyInfo prefabProp, gameObjectProp;
        private static MethodInfo getCached, addMaterials, findChildTransform, updateHighlight, setProperties;
        private static int emission, grayscale, lighting;

        internal static void Install(Harmony harmony)
        {
            if (!Enabled) return;
            modelType = Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModel");
            if (modelType == null) { Debug.Log("[LoadSpeed] slim variants: Bobingabout mergeable objects not installed"); return; }
            var variations = Need(Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModelVariations"), "variations");
            var variation = Need(Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModelVariation"), "variation");
            modelsArray = Need(AccessTools.Field(modelType, "_modelsArray"), "_modelsArray");
            variationModels = Need(AccessTools.Field(variations, "Models"), "Models");
            currentModel = Need(AccessTools.Field(variations, "CurrentModel"), "CurrentModel");
            variationsBlock = Need(AccessTools.Field(variations, "BlockObject"), "BlockObject");
            variationModel = Need(AccessTools.Field(variation, "_model"), "_model");
            var dynamicModel = Types.ByName(DynamicModel);
            if (dynamicModel != null)
            {
                dynamicModels = Need(AccessTools.Field(dynamicModel, "_dynamicModels"), "_dynamicModels");
                dynamicCurrent = Need(AccessTools.Field(Types.ByName("Bobingabout.DynamicModel.BobingaboutDynamicModelVariation"), "_currentModels"), "_currentModels");
            }
            cacheType = Need(Types.ByName("Timberborn.BaseComponentSystem.ComponentCache"), "ComponentCache");
            cacheComponents = Need(AccessTools.Field(cacheType, "_components"), "_components");
            baseComponent = Need(Types.ByName("Timberborn.BaseComponentSystem.BaseComponent"), "BaseComponent");
            gameObjectProp = Need(AccessTools.Property(baseComponent, "GameObject"), "GameObject");
            var materials = Need(Types.ByName(EntityMaterials), "EntityMaterials");
            addMaterials = Need(AccessTools.Method(materials, "AddMaterials"), "AddMaterials");
            childMaterials = Need(AccessTools.Field(materials, "_childMaterials"), "_childMaterials");
            var highlightable = Need(Types.ByName(Highlightable), "HighlightableObject");
            highlighted = Need(AccessTools.Field(highlightable, "_isHighlighted"), "_isHighlighted");
            updateHighlight = Need(AccessTools.Method(highlightable, "UpdateColorAndHighlight"), "UpdateColorAndHighlight");
            var colorer = Need(Types.ByName("Timberborn.Rendering.MaterialColorer"), "MaterialColorer");
            highlightColorer = Need(AccessTools.Field(highlightable, "_materialColorer"), "_materialColorer");
            setProperties = Need(AccessTools.Method(colorer, "SetProperties", new[] { typeof(GameObject), typeof(Color?), typeof(float?), typeof(Color?) }), "SetProperties");
            emission = (int)Need(AccessTools.Field(colorer, "EmissionColorProperty"), "EmissionColorProperty").GetValue(null);
            grayscale = (int)Need(AccessTools.Field(colorer, "GrayscaleProperty"), "GrayscaleProperty").GetValue(null);
            lighting = (int)Need(AccessTools.Field(colorer, "LightingColorProperty"), "LightingColorProperty").GetValue(null);
            var instantiator = Need(Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator"), "TemplateInstantiator");
            getCached = Need(AccessTools.Method(instantiator, "GetCachedTemplate"), "GetCachedTemplate");
            prefabProp = Need(AccessTools.Property(getCached.ReturnType, "Prefab"), "Prefab");
            var instantiate = Need(AccessTools.Method(instantiator, "Instantiate"), "Instantiate");
            findChildTransform = Need(AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildTransform"), "FindChildTransform");
            var create = Need(AccessTools.Method(Types.ByName("Timberborn.BlockObjectTools.PreviewFactory"), "Create"), "PreviewFactory.Create");
            var match = Need(AccessTools.Method(variations, "SetMatchingModel"), "SetMatchingModel");
            // Every lookup is done before the first patch, so a changed game or mod leaves everything stock. The template
            // patch goes last: without the others in place nothing may be taken out of a template.
            harmony.Patch(match, postfix: new HarmonyMethod(typeof(SlimVariants), nameof(AfterMatch)));
            harmony.Patch(create, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(PreviewStart)), finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(PreviewEnd)));
            harmony.Patch(findChildTransform, finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(AfterFind)));
            harmony.Patch(instantiate, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeInstantiate)), finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(AfterInstantiate)));
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        internal static void ClearScene()
        {
            Plans.Clear(); ByName.Clear(); Found.Clear(); Buffer.Clear(); Painted.Clear(); stashRoot = null; inPreview = learning = false; instantiating = 0;
            Templates = StockTemplates = SlimEntities = Filled = Failures = Checked = Mismatches = LearnTicks = FillTicks = PaintMismatches = 0;
        }

        private static long Ms(long ticks) => ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;

        internal static string Summary() => Enabled && CheckPaint()
            ? $"slimTemplates={Templates} slimStockTemplates={StockTemplates} slimEntities={SlimEntities} slimFilled={Filled} slimLearnMs={Ms(LearnTicks)} slimFillMs={Ms(FillTicks)} slimFailures={Failures} slimMismatches={(Verify ? $"{Mismatches}/{Checked} slimPaintMismatches={PaintMismatches}/{Painted.Count}" : "unchecked")}"
            : "slimVariants=off";

        private static void PreviewStart() => inPreview = true;
        private static void PreviewEnd() => inPreview = false;

        private static void BeforeInstantiate(object __0)
        {
            if (instantiating++ > 0 || Plans.ContainsKey(__0)) return;
            Found.Clear();
            learning = true;
        }

        private static void AfterInstantiate(object __instance, object __0, GameObject __result, Exception __exception)
        {
            if (--instantiating == 0) learning = false;
            if (__exception != null || __result == null) return;
            if (!Plans.TryGetValue(__0, out var plan))
            {
                if (!__result.activeInHierarchy) return; // not awake yet: learn from a later one
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                Plans[__0] = Learn(__result, (GameObject)prefabProp.GetValue(getCached.Invoke(__instance, new[] { __0 })));
                LearnTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
                return; // this one was made in full
            }
            if (plan == null) return;
            ++SlimEntities;
            if (inPreview) FillAll(__result, plan);
            else if (Verify && Checked < VerifyEntities) { FillAll(__result, plan); Check(__result, plan); }
        }

        // ---- learning ----

        private static Plan Learn(GameObject entity, GameObject prefab)
        {
            string why;
            try
            {
                var components = Components(entity);
                var model = components.Cast<object>().FirstOrDefault(c => modelType.IsInstanceOfType(c));
                if (model == null) return null;
                var plan = new Plan { Name = prefab.name };
                why = Learn(plan, entity, prefab, components, model);
                if (why == null)
                {
                    // Nothing has been changed until here.
                    if (stashRoot == null) { stashRoot = new GameObject("LoadSpeed variant stash"); stashRoot.SetActive(false); }
                    foreach (var kv in plan.Variants)
                    {
                        var source = prefab.transform.Find(kv.Key);
                        var stash = new GameObject(plan.Name + "/" + kv.Key).transform;
                        stash.SetParent(stashRoot.transform, false);
                        while (source.childCount > 0) source.GetChild(0).SetParent(stash, false);
                        kv.Value.Stash = stash;
                    }
                    ByName[plan.Name] = plan;
                    ++Templates;
                    return plan;
                }
            }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            ++StockTemplates;
            Debug.Log($"[LoadSpeed] slim variants: {prefab.name} left as it is ({why})");
            return null;
        }

        // Fills the plan and returns null, or returns why this template must stay stock.
        private static string Learn(Plan plan, GameObject entity, GameObject prefab, IList components, object model)
        {
            if (ByName.ContainsKey(plan.Name)) return "second template with this name";
            var roots = new Dictionary<GameObject, Variant>();
            foreach (var variations in (IEnumerable)modelsArray.GetValue(model))
            {
                // The constructor already picks the shape without neighbours, the same one for every entity: it stays in the template.
                var first = (GameObject)currentModel.GetValue(variations);
                foreach (var v in (IEnumerable)variationModels.GetValue(variations))
                {
                    var root = (GameObject)variationModel.GetValue(v);
                    if (root == null || root == first || root.transform.childCount == 0 || roots.ContainsKey(root)) continue;
                    var path = RelPath(entity.transform, root.transform);
                    var source = prefab.transform.Find(path);
                    if (source == null || plan.Variants.ContainsKey(path) || entity.transform.Find(path) != root.transform) return "variant path not unique: " + path;
                    if (root.GetComponentInChildren<Collider>(true) != null) return "collider in variant " + root.name;
                    var signature = Signature(root.transform, true);
                    string stock = Signature(source, false), awake = Signature(root.transform, false);
                    if (stock != awake) return $"variant {root.name} changed while it awoke: {FirstDifference(stock, awake)}";
                    var all = root.GetComponentsInChildren<Transform>(true);
                    roots[root] = plan.Variants[path] = new Variant
                    {
                        Signature = signature,
                        Active = all.Select(t => t.gameObject.activeSelf).ToArray(),
                        Layers = all.Select(t => t.gameObject.layer).ToArray(),
                        Drawn = all.Select(t => t.GetComponent<Renderer>() is Renderer r && r != null && r.enabled).ToArray(),
                    };
                }
            }
            if (roots.Count == 0) return "no shape variants with parts";
            // Every object and component below a variant root, with its variant and transform index.
            var hidden = new Dictionary<Object, (Variant variant, int transform)>();
            foreach (var kv in roots)
            {
                var all = kv.Key.GetComponentsInChildren<Transform>(true);
                for (var i = 1; i < all.Length; ++i)
                {
                    if (roots.ContainsKey(all[i].gameObject)) return "variant inside another variant: " + all[i].name;
                    hidden[all[i].gameObject] = (kv.Value, i);
                    foreach (var c in all[i].GetComponents<Component>()) if (c != null) hidden[c] = (kv.Value, i);
                }
            }
            foreach (var f in Found) if (f != null && hidden.ContainsKey(f)) return "looked up by name: " + f.name;
            var scan = new Scanner { Hidden = hidden };
            for (var i = 0; i < components.Count; ++i)
            {
                scan.FromEnd = components.Count - i;
                scan.Owner = components[i];
                scan.Path.Clear();
                scan.Walk(components[i], 0);
                if (scan.Problem != null) return scan.Problem;
            }
            var materials = Get(components, EntityMaterials);
            if (materials != null) plan.FullMaterials = MaterialCount(materials);
            return null;
        }

        // Walks an entity's components and the plain objects their collections own. Lists that hold hidden parts become
        // Targets of the variants; any other reference to a hidden part is a Problem.
        private sealed class Scanner
        {
            public Dictionary<Object, (Variant variant, int transform)> Hidden;
            public int FromEnd;
            public object Owner;
            public string Problem;
            public readonly List<Step> Path = new List<Step>();
            private readonly HashSet<object> seen = new HashSet<object>(ByReference.Instance);

            private bool IsHidden(object x) => x is Object u && Hidden.ContainsKey(u);

            public void Walk(object o, int depth)
            {
                if (o == null || depth > 3 || Problem != null || !seen.Add(o)) return;
                var type = o.GetType();
                if (IsSystem(type)) return;
                if (depth > 0 && baseComponent.IsAssignableFrom(type)) return; // another component, scanned on its own
                foreach (var f in FieldsOf(type))
                {
                    var v = f.GetValue(o);
                    if (v == null) continue;
                    var where = type.Name + "." + f.Name;
                    Path.Add(new Step { Field = f });
                    if (v is IDictionary d)
                    {
                        foreach (DictionaryEntry e in d)
                        {
                            if (IsHidden(e.Key)) { Problem = where + " is keyed by a hidden part"; return; }
                            Path.Add(new Step { Key = e.Key });
                            WalkValue(e.Value, where, depth, false);
                            Path.RemoveAt(Path.Count - 1);
                        }
                    }
                    else WalkValue(v, where, depth, depth == 0 && type.FullName == HueTurn && f.Name.Contains("Renderers"));
                    Path.RemoveAt(Path.Count - 1);
                    if (Problem != null) return;
                }
            }

            private void WalkValue(object v, string where, int depth, bool arrayAllowed)
            {
                if (v == null || v is string || Problem != null) return;
                if (v is Object) { if (IsHidden(v)) Problem = where + " holds a hidden part"; return; }
                if (v is IList list && (arrayAllowed || !(v is Array))) { WalkList(list, where, depth); return; }
                // Plain references (services, other components) are not followed: only collections own their items. A stored
                // lazy query would run game code when walked; real collections have a Count.
                if (v is IEnumerable items && (v is ICollection || AccessTools.Property(v.GetType(), "Count") != null))
                    foreach (var x in items) if (IsHidden(x)) { Problem = where + " (collection) holds a hidden part"; return; }
            }

            private void WalkList(IList list, string where, int depth)
            {
                if (!seen.Add(list)) return; // the same list under a second field
                var element = list is Array ? list.GetType().GetElementType() : list.GetType().IsGenericType ? list.GetType().GetGenericArguments()[0] : typeof(object);
                if (element.IsValueType) { WalkStructs(list, element, where); return; }
                Dictionary<Variant, Target> targets = null;
                for (var i = 0; i < list.Count && Problem == null; ++i)
                {
                    var x = list[i];
                    if (x == null) continue;
                    if (!(x is Object part))
                    {
                        Path.Add(new Step { Index = i });
                        Walk(x, depth + 1);
                        Path.RemoveAt(Path.Count - 1);
                        continue;
                    }
                    if (!Hidden.TryGetValue(part, out var at)) continue;
                    if (part is Component c && c.GetComponents(part.GetType()).Length > 1) { Problem = where + " holds one of several equal components"; return; }
                    if (Path.Any(s => s.Key != null && !(s.Key is string) && !s.Key.GetType().IsValueType)) { Problem = where + " sits under a key that differs per entity"; return; }
                    targets ??= new Dictionary<Variant, Target>();
                    if (!targets.TryGetValue(at.variant, out var target))
                    {
                        target = new Target { FromEnd = FromEnd, Path = Path.ToArray(), FullCount = list.Count, Colour = Owner.GetType().FullName == DynamicModel };
                        targets[at.variant] = target;
                        at.variant.Targets.Add(target);
                    }
                    target.Parts.Add((at.transform, part is GameObject ? null : part.GetType()));
                }
            }

            private void WalkStructs(IList list, Type element, string where)
            {
                var unity = element.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(f => typeof(Object).IsAssignableFrom(f.FieldType)).ToArray();
                if (unity.Length == 0) return;
                foreach (var item in list)
                    foreach (var f in unity)
                    {
                        if (!(f.GetValue(item) is Object x) || !Hidden.TryGetValue(x, out var at)) continue;
                        if (Owner.GetType().FullName != EntityMaterials) { Problem = where + " holds hidden parts in a struct list"; return; }
                        at.variant.Materials = true;
                    }
            }
        }

        // ---- filling ----

        private static void AfterMatch(object __instance)
        {
            if (ByName.Count == 0 || instantiating > 0) return; // while components awake, lists are not complete yet
            var root = (GameObject)currentModel.GetValue(__instance);
            if (root == null || root.transform.childCount > 0) return;
            try
            {
                var entity = (GameObject)gameObjectProp.GetValue(variationsBlock.GetValue(__instance));
                if (ByName.TryGetValue(TemplateName(entity), out var plan) && plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant)) Fill(entity, root, variant);
            }
            catch (Exception e) { Fail(root, e); }
        }

        // A lookup by name that finds nothing: if the entity has empty variants, make them and look again.
        private static Exception AfterFind(GameObject __0, string __1, ref Transform __result, Exception __exception)
        {
            if (__exception == null) { if (learning && __result != null) Found.Add(__result.gameObject); return null; }
            if (instantiating > 0 || __0 == null || !ByName.TryGetValue(TemplateName(__0), out var plan) || !FillAll(__0, plan)) return __exception;
            var found = Timberborn.Common.GameObjectExtensions.FindChildTransform(__0, __1); // nothing is empty now, so this cannot come back here
            __result = found;
            return null;
        }

        private static bool FillAll(GameObject entity, Plan plan)
        {
            var any = false;
            foreach (var kv in plan.Variants)
            {
                var root = entity.transform.Find(kv.Key);
                if (root == null || root.childCount > 0) continue;
                try { Fill(entity, root.gameObject, kv.Value); any = true; }
                catch (Exception e) { Fail(root.gameObject, e); }
            }
            return any;
        }

        private static void Fail(GameObject root, Exception e)
        {
            if (++Failures <= 5) Debug.LogError("[LoadSpeed] slim variants: could not fill " + root.name + ": " + e);
        }

        private static void Fill(GameObject entity, GameObject root, Variant variant)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (var i = 0; i < variant.Stash.childCount; ++i)
            {
                var source = variant.Stash.GetChild(i).gameObject;
                Object.Instantiate(source, root.transform, false).name = source.name;
            }
            var parts = Buffer;
            root.GetComponentsInChildren(true, parts);
            for (var i = 1; i < parts.Count; ++i)
            {
                var part = parts[i].gameObject;
                if (part.layer != variant.Layers[i]) part.layer = variant.Layers[i];
                var drawn = part.GetComponent<Renderer>();
                if (drawn != null && drawn.enabled != variant.Drawn[i]) drawn.enabled = variant.Drawn[i];
                if (part.activeSelf != variant.Active[i]) part.SetActive(variant.Active[i]);
            }
            var components = Components(entity);
            var hue = Get(components, HueTurn);
            if (hue != null) HueBefore(hue);
            var coloured = false;
            foreach (var target in variant.Targets)
            {
                var at = components[components.Count - target.FromEnd];
                var last = target.Path[target.Path.Length - 1];
                for (var i = 0; i < target.Path.Length - 1; ++i) at = Follow(at, target.Path[i]);
                var list = (IList)Follow(at, last);
                if (list is Array old)
                {
                    var grown = Array.CreateInstance(old.GetType().GetElementType(), old.Length + target.Parts.Count);
                    Array.Copy(old, grown, old.Length);
                    for (var i = 0; i < target.Parts.Count; ++i) grown.SetValue(PartOf(parts, target.Parts[i]), old.Length + i);
                    last.Field.SetValue(at, grown);
                }
                else foreach (var part in target.Parts) list.Add(PartOf(parts, part));
                if (!target.Colour) continue;
                coloured = true;
                foreach (var part in target.Parts) parts[part.transform].gameObject.SetActive(false);
            }
            if (coloured) ShowCurrentColour(components, root.transform);
            if (variant.Materials) addMaterials.Invoke(Get(components, EntityMaterials), new object[] { root });
            Paint(components, entity, root);
            if (Verify && Painted.Count < VerifyPaint) Painted.Add(entity);
            parts.Clear();
            if (hue != null) HueAfter(hue);
            ++Filled;
            FillTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }

        private static object Follow(object at, Step s) =>
            s.Field != null ? s.Field.GetValue(at) : s.Key != null ? ((IDictionary)at)[s.Key] : ((IList)at)[s.Index];

        private static object PartOf(List<Transform> parts, (int transform, Type component) part) =>
            part.component == null ? (object)parts[part.transform].gameObject : parts[part.transform].GetComponent(part.component);

        // The chosen option's list is one of the lists just extended, so its objects in this variant are the ones to show.
        private static void ShowCurrentColour(IList components, Transform root)
        {
            foreach (var v in (IEnumerable)dynamicModels.GetValue(Get(components, DynamicModel)))
                if (dynamicCurrent.GetValue(v) is IEnumerable current)
                    foreach (var o in current) if (o is GameObject g && g != null && g.transform.IsChildOf(root)) g.SetActive(true);
        }

        // The game writes highlight colours, grayscale and light colour into an entity's renderers once, when they change
        // (HueAndTurnX colours are a highlight). New parts get what the entity's other parts already have.
        private static void Paint(IList components, GameObject entity, GameObject root)
        {
            var highlight = Get(components, Highlightable);
            if (highlight == null) return;
            entity.GetComponentsInChildren(true, Renderers);
            float? gray = null;
            Color? light = null;
            foreach (var r in Renderers)
            {
                var m = r.sharedMaterial;
                if (m == null || r.transform.IsChildOf(root.transform)) continue;
                if (gray == null && m.HasProperty(grayscale)) gray = m.GetFloat(grayscale);
                if (light == null && m.HasProperty(lighting)) light = m.GetColor(lighting);
                if (gray != null && light != null) break;
            }
            Renderers.Clear();
            if ((gray ?? 0f) != 0f || (light ?? Color.white) != Color.white)
                setProperties.Invoke(highlightColorer.GetValue(highlight), new object[] { root, null, gray, light });
            if ((bool)highlighted.GetValue(highlight)) updateHighlight.Invoke(highlight, null);
        }

        // Verify only, after the load: every part of a filled entity must have the same colour, grayscale and light.
        private static bool CheckPaint()
        {
            PaintMismatches = 0;
            foreach (var entity in Painted)
            {
                if (entity == null) continue;
                var seen = new Dictionary<int, Color>();
                var bad = "";
                foreach (var r in entity.GetComponentsInChildren<MeshRenderer>(true))
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m == null) continue;
                        foreach (var id in new[] { emission, grayscale, lighting })
                        {
                            if (!m.HasProperty(id)) continue;
                            var value = id == grayscale ? new Color(m.GetFloat(id), 0, 0) : m.GetColor(id);
                            if (!seen.TryGetValue(id, out var first)) seen[id] = value;
                            else if (first != value) bad = r.name + " " + first + " and " + value;
                        }
                    }
                if (bad != "" && ++PaintMismatches <= 5) Debug.LogWarning("[LoadSpeed] slim variants verify: parts of " + entity.name + " have different colours: " + bad);
            }
            return true;
        }

        // HueAndTurnX transparency keeps two arrays that run parallel to its renderer array. Its own restore call puts the
        // stock materials back and drops both; applying its colour again afterwards rebuilds them for all renderers.
        private static void HueBefore(object hue)
        {
            if (AccessTools.Property(hue.GetType(), "ReplacedMaterials").GetValue(hue) == null) return;
            var service = HueService(hue);
            AccessTools.Method(service.GetType(), "RestoreOriginalMaterials").Invoke(service, new[] { hue });
        }

        private static void HueAfter(object hue)
        {
            var colors = AccessTools.Property(hue.GetType(), "Colors").GetValue(hue);
            var type = colors.GetType();
            if (AccessTools.Property(type, "Color").GetValue(colors) == null && AccessTools.Property(type, "Transparency").GetValue(colors) == null) return;
            if (!(bool)AccessTools.Property(hue.GetType(), "IsFinished").GetValue(hue)) return;
            var service = HueService(hue);
            AccessTools.Method(service.GetType(), "ApplyColor").Invoke(service, new[] { hue });
        }

        private static object HueService(object hue) => AccessTools.Field(hue.GetType(), "<hueTurnService>P").GetValue(hue);

        // ---- checking (-loadSpeedVerify): a slim entity with every variant filled must equal the full one ----

        private static void Check(GameObject entity, Plan plan)
        {
            ++Checked;
            string bad = null;
            try
            {
                var components = Components(entity);
                foreach (var kv in plan.Variants)
                {
                    if (Signature(entity.transform.Find(kv.Key), true) != kv.Value.Signature) bad = kv.Key + " differs from the full entity: " + FirstDifference(kv.Value.Signature, Signature(entity.transform.Find(kv.Key), true));
                    foreach (var target in kv.Value.Targets)
                    {
                        var at = components[components.Count - target.FromEnd];
                        foreach (var s in target.Path) at = Follow(at, s);
                        var list = (IList)at;
                        var where = string.Join(".", target.Path.Select(s => s.Field?.Name ?? s.Key?.ToString() ?? s.Index.ToString()));
                        if (list.Count != target.FullCount) bad = $"{where} has {list.Count} items, stock {target.FullCount}";
                        if (list.Cast<object>().Distinct().Count() != list.Count) bad = where + " has an item twice";
                    }
                }
                var materials = Get(components, EntityMaterials);
                if (materials != null && MaterialCount(materials) != plan.FullMaterials) bad = $"{MaterialCount(materials)} materials, stock {plan.FullMaterials}";
            }
            catch (Exception e) { bad = e.ToString(); }
            if (bad != null && ++Mismatches <= 5) Debug.LogWarning($"[LoadSpeed] slim variants verify mismatch in {plan.Name}: {bad}");
        }

        private static string FirstDifference(string a, string b)
        {
            string[] x = a.Split(';'), y = b.Split(';');
            for (var i = 0; i < Math.Min(x.Length, y.Length); ++i) if (x[i] != y[i]) return $"[{x[i]}] became [{y[i]}]";
            return $"{x.Length} parts became {y.Length}";
        }

        // Names, order, meshes, materials and poses below a variant root, and with full also layers and renderer switches
        // (those are replayed). Shown/hidden is handled apart.
        private static string Signature(Transform root, bool full)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == root) continue;
                sb.Append(RelPath(root, t));
                if (full) sb.Append(" l=").Append(t.gameObject.layer);
                var mf = t.GetComponent<MeshFilter>();
                if (mf != null) sb.Append(" m=").Append(mf.sharedMesh != null ? mf.sharedMesh.name : "null");
                var r = t.GetComponent<Renderer>();
                if (r != null) sb.Append(" r=").Append(full ? r.enabled.ToString() : "").Append(':').Append(string.Join(",", r.sharedMaterials.Select(m => m == null ? "null" : m.name.Replace(" (Instance)", ""))));
                sb.Append(" p=").Append(t.localPosition).Append(t.localRotation.eulerAngles).Append(t.localScale).Append(';');
            }
            return sb.ToString();
        }

        // ---- small helpers ----

        private static int MaterialCount(object entityMaterials) => ((ICollection)childMaterials.GetValue(entityMaterials)).Count;

        private static string TemplateName(GameObject entity)
        {
            var name = entity.name;
            return name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7) : name;
        }

        private static IList Components(GameObject entity) => (IList)cacheComponents.GetValue(entity.GetComponent(cacheType));

        private static object Get(IList components, string typeName)
        {
            foreach (var c in components) if (c != null && c.GetType().FullName == typeName) return c;
            return null;
        }

        private static string RelPath(Transform root, Transform t)
        {
            var path = t.name;
            for (var x = t.parent; x != root; x = x.parent) path = x.name + "/" + path;
            return path;
        }

        private static readonly Dictionary<Type, FieldInfo[]> Fields = new Dictionary<Type, FieldInfo[]>();

        private static bool IsSystem(Type t)
        {
            var n = t.Assembly.GetName().Name;
            return n == "mscorlib" || n.StartsWith("System") || n.StartsWith("UnityEngine") || n.StartsWith("Unity.") || n == "netstandard" || n.StartsWith("Bindito");
        }

        // Instance fields of the type and its bases that can hold a Unity object or a collection.
        private static FieldInfo[] FieldsOf(Type type)
        {
            if (Fields.TryGetValue(type, out var cached)) return cached;
            var list = new List<FieldInfo>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!f.FieldType.IsValueType && f.FieldType != typeof(string) && !typeof(Delegate).IsAssignableFrom(f.FieldType)) list.Add(f);
            return Fields[type] = list.ToArray();
        }

        private sealed class ByReference : IEqualityComparer<object>
        {
            public static readonly ByReference Instance = new ByReference();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
