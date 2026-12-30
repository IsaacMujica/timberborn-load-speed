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
    // A template stays stock when anything about its variants cannot be replayed: a component that needs the game's services, a field or collection other than a list
    // that points into them, a component that looks one of their objects up by name, a collider in them (path and tube holders
    // excepted: their collider states are replayed by Fill), or an object
    // that Awake changed. Building previews are always filled completely.
    //
    // The same is done with a building's unfinished model (construction stages and base), which a finished building never
    // shows: switch "LazyUnfinished". It is filled when the game is about to show it, when construction progress picks a
    // stage, when a doorstep is put into it, or once per template to measure how high its status icon must float.
    // An unfinished model with moving parts (switch "MovingUnfinished") is copied by the game's own instantiator, which gives
    // each animator the services it needs before it wakes.
    // Its colliders are no obstacle: the game looks them up under the model each time it shows or hides it.
    internal static class SlimVariants
    {
        internal static bool Enabled, Unfinished, Moving, FirstShape, Verify, ShapeRoots, HiddenParts;
        internal static long HiddenTemplates, HiddenRoots, HiddenDropped, HiddenObjectsLeftOut, HiddenFilled;
        internal static long RootTemplates, RootsLeftOut, RootsMade, RootFailures;
        internal static long FirstFilled, FirstEmpty;
        internal static long UnfinishedTemplates, UnfinishedStock, UnfinishedFilled, UnfinishedMeasured, MovingTemplates, MovingFilled;
        internal static long Templates, StockTemplates, SlimEntities, Filled, Failures, Checked, Mismatches, LearnTicks, FillTicks, PaintMismatches;

        private const string HueTurn = "HueAndTurnX.Components.HueTurnComponent";
        private const string EntityMaterials = "Timberborn.Rendering.EntityMaterials";
        private const string BuildingModelName = "Timberborn.Buildings.BuildingModel", SiteMode = "Timberborn.ConstructionMode.ConstructionModeModel";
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
            public Transform Stash, EmptyRoot; // EmptyRoot: the shape root itself, kept out of the template under ShapeRoots
            public string Signature;
            public bool[] Active, Drawn; // per transform, as Awake left them
            public int[] Layers;
            public bool[][] ColliderStates; // per transform, the enabled state of each collider in component order (path and tube holders)
            public bool Materials;
            public bool Services; // copied by the game's instantiator: it has animators
            public bool Hidden; // HiddenParts: a root that starts hidden in every entity, made when first shown
            public int Objects; // transforms below the root (hidden roots only)
            public readonly List<Target> Targets = new List<Target>();
        }

        private sealed class Plan { public string Name, UnfinishedPath; public bool Mergeable; public int FullMaterials; public string[][] ShapePaths; public readonly float?[] IconTop = new float?[2]; public readonly Dictionary<string, Variant> Variants = new Dictionary<string, Variant>(); public readonly List<string> HiddenPaths = new List<string>(); }

        private static readonly Dictionary<object, Plan> Plans = new Dictionary<object, Plan>(ByReference.Instance); // null = stock
        private static readonly Dictionary<string, Plan> ByName = new Dictionary<string, Plan>();
        private static readonly List<GameObject> Found = new List<GameObject>(); // name lookups made while a new template's first entity awakes
        private static readonly List<Transform> Buffer = new List<Transform>();
        private static readonly List<GameObject> Painted = new List<GameObject>(); // filled entities whose colours Summary compares (verify only)
        private static readonly List<MeshRenderer> Renderers = new List<MeshRenderer>();
        private static readonly List<GameObject> Mergeables = new List<GameObject>(); // made since the load began, for CheckFirstShapes
        private static readonly Dictionary<EntityId, Variant> Waiting = new Dictionary<EntityId, Variant>(); // HiddenParts: empty root's entity id -> variant, until shown
        private static readonly HashSet<string> hiddenChecked = new HashSet<string>(); // templates whose first hidden entity was verified
        private static int hiddenLogged;
        private static GameObject stashRoot, standIn, lastEntity; // standIn: one shared inactive stand-in for every shape root left out
        private static Plan lastPlan;
        private static object matching; // the variations object whose SetMatchingModel is running
        private static bool inPreview, learning, checkedShapes;
        private static int instantiating;

        private static Type cacheType, modelType, baseComponent;
        private static FieldInfo cacheComponents, modelsArray, variationModels, variationModel, currentModel, variationsBlock, childMaterials, highlighted, highlightColorer, dynamicModels, dynamicCurrent;
        private static PropertyInfo prefabProp, gameObjectProp;
        private static MethodInfo getCached, addMaterials, findChildTransform, updateHighlight, setProperties;
        private static FieldInfo baseInstantiator, gameInstantiator;
        private static Type animatorType, nodeUpdaterType;
        private static Bindito.Unity.IInstantiator services; // the loaded game's own instantiator; null when it was not found
        private static MethodInfo setMatching, addModel, getModel, findChild, findShape;
        private static int emission, grayscale, lighting;
        private static Type buildingModelType, visualizerType;
        private static PropertyInfo unfinishedModel, isFinished, isPositioned, showProgress, previewBlocked;
        private static FieldInfo stagesField, visualizerBlock, visualizerModel, offsetterModel, offsetterVisualizer;
        private static PropertyInfo offsetterBlock;
        private static MethodInfo unfinishedTop, canSpawnDoorstep;
        private static bool measuring;
        private static PropertyInfo[] paintModels; // BuildingModel: UnfinishedModel, FinishedModel, FinishedUncoveredModel
        private static PropertyInfo componentEnabled;
        private static bool sharedReady; // FindShared finished: the paint and hue helpers can be used

        internal static void Install(Harmony harmony)
        {
            ShapeRoots &= Enabled && FirstShape; // effective only with the joined shapes it is part of
            if (!Enabled && !Unfinished && !TrackSigns.Active && !HiddenParts) return;
            modelType = Enabled ? Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModel") : null;
            if (Enabled && modelType == null) Debug.Log("[LoadSpeed] slim variants: Bobingabout mergeable objects not installed");
            ShapeRoots &= modelType != null;
            if (modelType == null && !Unfinished && !TrackSigns.Active && !HiddenParts) return;
            MethodInfo match = null;
            if (modelType != null) match = FindBobingabout();
            if (Unfinished) FindUnfinished();
            FindShared();
            if (match != null && ShapeRoots) FindShapeRoots();
            var instantiator = Types.ByName("Timberborn.TemplateInstantiation.TemplateInstantiator");
            var instantiate = Need(AccessTools.Method(instantiator, "Instantiate"), "Instantiate");
            var create = Need(AccessTools.Method(Types.ByName("Timberborn.BlockObjectTools.PreviewFactory"), "Create"), "PreviewFactory.Create");
            SharedNames.Install(harmony); // throws before anything else is patched when the game changed
            // Every lookup is done before the first patch, so a changed game or mod leaves everything stock. The template
            // patch goes last: without the others in place nothing may be taken out of a template.
            if (match != null) harmony.Patch(match, prefix: ShapeRoots ? new HarmonyMethod(typeof(SlimVariants), nameof(BeginMatch)) : null,
                postfix: new HarmonyMethod(typeof(SlimVariants), nameof(AfterMatch)), finalizer: ShapeRoots ? new HarmonyMethod(typeof(SlimVariants), nameof(EndMatch)) : null);
            if (Unfinished) PatchUnfinished(harmony);
            // After MergeableDefer has picked the shapes, before ViewFill makes those in view.
            if (match != null && FirstShape) harmony.Patch(Need(AccessTools.Method(Types.ByName("Timberborn.SingletonSystem.SingletonLifecycleService"), "LoadAll"), "LoadAll"), finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(FillFirstShapes)) { priority = Priority.Low });
            harmony.Patch(create, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(PreviewStart)), finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(PreviewEnd)));
            harmony.Patch(findChildTransform, finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(AfterFind)));
            if (ShapeRoots)
            {
                harmony.Patch(addModel, transpiler: new HarmonyMethod(typeof(SlimVariants), nameof(ShapeLookup)));
                harmony.Patch(getModel, postfix: new HarmonyMethod(typeof(SlimVariants), nameof(AfterGetModel)));
            }
            harmony.Patch(instantiate, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeInstantiate)), finalizer: new HarmonyMethod(typeof(SlimVariants), nameof(AfterInstantiate)));
            // Last: a hidden root is made when the game first sets it active. Only installed with HiddenParts.
            if (HiddenParts) harmony.Patch(Need(AccessTools.Method(typeof(GameObject), "SetActive", new[] { typeof(bool) }), "GameObject.SetActive"), prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeSetActive)));
        }

        // Bobingabout's members; returns the method that picks the shape.
        private static MethodInfo FindBobingabout()
        {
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
            return setMatching = Need(AccessTools.Method(variations, "SetMatchingModel"), "SetMatchingModel");
        }

        // ShapeRoots: AddModel, GetModel and the shape holder's lookups. Every member is resolved before the first patch.
        private static void FindShapeRoots()
        {
            var variations = Need(Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModelVariations"), "variations");
            var variation = Need(Types.ByName("Bobingabout.MergeableObject.BobingaboutMergeableObjectModelVariation"), "variation");
            addModel = Need(AccessTools.Method(variations, "AddModel", new[] { typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }), "AddModel");
            getModel = Need(AccessTools.Method(variation, "GetModel"), "GetModel");
            findChild = Need(AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChild", new[] { typeof(GameObject), typeof(string) }), "FindChild");
            findShape = Need(AccessTools.Method(typeof(SlimVariants), nameof(FindShape)), "FindShape");
        }

        private static void FindShared()
        {
            cacheType = Need(Types.ByName("Timberborn.BaseComponentSystem.ComponentCache"), "ComponentCache");
            cacheComponents = Need(AccessTools.Field(cacheType, "_components"), "_components");
            baseComponent = Need(Types.ByName("Timberborn.BaseComponentSystem.BaseComponent"), "BaseComponent");
            gameObjectProp = Need(AccessTools.Property(baseComponent, "GameObject"), "GameObject");
            componentEnabled = Need(AccessTools.Property(baseComponent, "Enabled"), "Enabled");
            var building = Need(Types.ByName(BuildingModelName), "BuildingModel");
            paintModels = new[] { "UnfinishedModel", "FinishedModel", "FinishedUncoveredModel" }.Select(n => Need(AccessTools.Property(building, n), n)).ToArray();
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
            findChildTransform = Need(AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildTransform"), "FindChildTransform");
            // Moving parts of unfinished models. Not needed for anything else: when one is missing those models stay stock.
            baseInstantiator = AccessTools.Field(instantiator, "_baseInstantiator");
            gameInstantiator = baseInstantiator == null ? null : AccessTools.Field(baseInstantiator.FieldType, "_instantiator");
            animatorType = Types.ByName("Timberborn.TimbermeshAnimations.TimbermeshAnimator");
            nodeUpdaterType = Types.ByName("Timberborn.TimbermeshAnimations.NodeAnimationUpdater");
            Moving &= Unfinished && gameInstantiator != null && animatorType != null && nodeUpdaterType != null;
            sharedReady = true;
        }

        // ---- unfinished models ----

        private static void FindUnfinished()
        {
            buildingModelType = Need(Types.ByName("Timberborn.Buildings.BuildingModel"), "BuildingModel");
            unfinishedModel = Need(AccessTools.Property(buildingModelType, "UnfinishedModel"), "UnfinishedModel");
            visualizerType = Need(Types.ByName("Timberborn.ConstructionSites.ConstructionSiteProgressVisualizer"), "ConstructionSiteProgressVisualizer");
            stagesField = Need(AccessTools.Field(visualizerType, "_stages"), "_stages");
            visualizerBlock = Need(AccessTools.Field(visualizerType, "_blockObject"), "_blockObject");
            visualizerModel = Need(AccessTools.Field(visualizerType, "_buildingModel"), "_buildingModel");
            showProgress = Need(AccessTools.Property(visualizerType, "ShouldShowProgress"), "ShouldShowProgress");
            isFinished = Need(AccessTools.Property(visualizerBlock.FieldType, "IsFinished"), "IsFinished");
            isPositioned = Need(AccessTools.Property(visualizerBlock.FieldType, "Positioned"), "Positioned");
            var offsetter = Need(Types.ByName("Timberborn.BuildingStatuses.BuildingStatusIconOffsetter"), "BuildingStatusIconOffsetter");
            offsetterModel = Need(AccessTools.Field(offsetter, "_buildingModel"), "offsetter _buildingModel");
            offsetterVisualizer = Need(AccessTools.Field(offsetter, "_constructionSiteProgressVisualizer"), "offsetter visualizer");
            offsetterBlock = Need(AccessTools.Property(offsetter, "BlockObject"), "offsetter BlockObject");
            previewBlocked = Need(AccessTools.Property(offsetter, "IsPreviewModelBlocked"), "IsPreviewModelBlocked");
            unfinishedTop = Need(AccessTools.Method(offsetter, "GetUnfinishedTopBound"), "GetUnfinishedTopBound");
        }

        private static void PatchUnfinished(Harmony harmony)
        {
            var toggle = Need(AccessTools.Method(buildingModelType, "ToggleModelVisibility", new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }), "ToggleModelVisibility");
            var stages = Need(AccessTools.Method(visualizerType, "InitializeStages"), "InitializeStages");
            var progress = Need(AccessTools.Method(visualizerType, "UpdateVisualization"), "UpdateVisualization");
            canSpawnDoorstep = Need(AccessTools.Method(Types.ByName("Timberborn.BuildingDoorsteps.BuildingDoorstepSpawner"), "CanSpawnDoorstep"), "CanSpawnDoorstep");
            var doorstep = Need(AccessTools.Method(Types.ByName("Timberborn.BuildingDoorsteps.BuildingDoorstepSpawner"), "SpawnDoorstep", new[] { buildingModelType }), "SpawnDoorstep");
            harmony.Patch(toggle, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeToggleModels)));
            harmony.Patch(stages, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeStages)));
            harmony.Patch(progress, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeProgress)));
            harmony.Patch(doorstep, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeDoorstep)));
            harmony.Patch(unfinishedTop, prefix: new HarmonyMethod(typeof(SlimVariants), nameof(BeforeIconTop)));
        }

        // The plan of a building whose unfinished model is still empty, or null.
        private static Plan EmptyUnfinished(object buildingModel, out GameObject entity, out GameObject root)
        {
            entity = null; root = null;
            if (ByName.Count == 0 || buildingModel == null) return null;
            root = (GameObject)unfinishedModel.GetValue(buildingModel);
            if (root == null || root.transform.childCount > 0) return null;
            entity = (GameObject)gameObjectProp.GetValue(buildingModel);
            return ByName.TryGetValue(TemplateName(entity), out var plan) && plan.UnfinishedPath != null ? plan : null;
        }

        private static void FillUnfinished(object buildingModel)
        {
            var plan = EmptyUnfinished(buildingModel, out var entity, out var root);
            if (plan == null) return;
            try
            {
                Fill(entity, root, plan.Variants[plan.UnfinishedPath]);
                // As in a building that has never shown this model; ToggleModelVisibility switches them on when it does.
                foreach (var c in root.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                ++UnfinishedFilled;
            }
            catch (Exception e) { Fail(root, e); }
        }

        private static void BeforeToggleModels(object __instance, bool __3) { if (__3) FillUnfinished(__instance); }

        // The game asks for every building; only one with an entrance gets a doorstep in its unfinished model.
        private static void BeforeDoorstep(object __instance, object __0)
        {
            var block = EmptyUnfinished(__0, out var entity, out _) == null ? null : Get(Components(entity), "Timberborn.BlockSystem.BlockObject");
            if (block != null && (bool)canSpawnDoorstep.Invoke(canSpawnDoorstep.IsStatic ? null : __instance, new[] { block })) FillUnfinished(__0);
        }

        // The game takes the model's children as stages and throws when their number is wrong. Fill adds them to its list.
        private static bool BeforeStages(object __instance) => EmptyUnfinished(visualizerModel.GetValue(__instance), out _, out _) == null;

        // Only a placed, unfinished building shows a stage; for any other the game only hides the ones in its list.
        private static void BeforeProgress(object __instance)
        {
            if (((ICollection)stagesField.GetValue(__instance)).Count > 0) return;
            var block = visualizerBlock.GetValue(__instance);
            if (!(bool)isFinished.GetValue(block) && (bool)isPositioned.GetValue(block)) FillUnfinished(visualizerModel.GetValue(__instance));
        }

        // The floating icon's height over the unfinished model is asked for finished buildings too. It is the same distance
        // from the building's origin for every copy of a template, so one copy is filled and measured by the game's own code.
        private static bool BeforeIconTop(object __instance, ref float __result)
        {
            if (measuring) return true;
            var model = offsetterModel.GetValue(__instance);
            var plan = EmptyUnfinished(model, out var entity, out _);
            if (plan == null || (bool)previewBlocked.GetValue(__instance)) return true;
            if (!(bool)isFinished.GetValue(offsetterBlock.GetValue(__instance))) { FillUnfinished(model); return true; }
            var visualizer = offsetterVisualizer.GetValue(__instance);
            var kind = visualizer != null && (bool)showProgress.GetValue(visualizer) ? 1 : 0;
            if (plan.IconTop[kind] == null)
            {
                FillUnfinished(model);
                measuring = true;
                try { plan.IconTop[kind] = (float)unfinishedTop.Invoke(__instance, null) - entity.transform.position.y; ++UnfinishedMeasured; }
                finally { measuring = false; }
            }
            __result = entity.transform.position.y + plan.IconTop[kind].Value;
            return false;
        }

        private static T Need<T>(T member, string name) where T : class => member ?? throw new MissingMemberException(name);

        internal static void ClearScene()
        {
            Plans.Clear(); ByName.Clear(); Found.Clear(); Buffer.Clear(); Painted.Clear(); Mergeables.Clear(); FirstFilled = FirstEmpty = 0; checkedShapes = false; stashRoot = null; inPreview = learning = false; instantiating = 0;
            Templates = StockTemplates = SlimEntities = Filled = Failures = Checked = Mismatches = LearnTicks = FillTicks = PaintMismatches = 0;
            UnfinishedTemplates = UnfinishedStock = UnfinishedFilled = UnfinishedMeasured = MovingTemplates = MovingFilled = 0; measuring = false; services = null;
            standIn = lastEntity = null; lastPlan = null;
            Renderers.Clear(); matching = null; // per-use temporaries: they would hold the previous world's objects until the next use
            RootTemplates = RootsLeftOut = RootsMade = RootFailures = 0;
            Waiting.Clear(); hiddenChecked.Clear(); hiddenLogged = 0;
            HiddenTemplates = HiddenRoots = HiddenDropped = HiddenObjectsLeftOut = HiddenFilled = 0;
        }

        private static long Ms(long ticks) => ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;

        internal static string Summary() => (Enabled || Unfinished || HiddenParts) && CheckFirstShapes() && CheckPaint()
            ? $"slimTemplates={Templates} slimStockTemplates={StockTemplates} slimEntities={SlimEntities} slimFilled={Filled} slimLearnMs={Ms(LearnTicks)} slimFillMs={Ms(FillTicks)} slimFailures={Failures} slimFirstFilled={FirstFilled} slimShownEmpty={(FirstShape ? FirstEmpty.ToString() : "stock")} {(ShapeRoots ? $"shapeRoots=lazy rootTemplates={RootTemplates} rootsLeftOut={RootsLeftOut} rootsMade={RootsMade} rootFailures={RootFailures}" : "shapeRoots=stock")} {(Unfinished ? $"unfinishedTemplates={UnfinishedTemplates} unfinishedStock={UnfinishedStock} unfinishedFilled={UnfinishedFilled} unfinishedMeasured={UnfinishedMeasured} movingTemplates={(Moving ? MovingTemplates.ToString() : "stock")} movingFilled={MovingFilled}" : "unfinished=stock")} {(HiddenParts ? $"hiddenTemplates={HiddenTemplates} hiddenRoots={HiddenRoots} hiddenDropped={HiddenDropped} hiddenObjectsLeftOut={HiddenObjectsLeftOut} hiddenFilled={HiddenFilled}" : "hidden=stock")} slimMismatches={(Verify ? $"{Mismatches}/{Checked} slimPaintMismatches={PaintMismatches}/{Painted.Count}" : "unchecked")}"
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
                if (Moving && services == null) services = gameInstantiator.GetValue(baseInstantiator.GetValue(__instance)) as Bindito.Unity.IInstantiator;
                Plans[__0] = Learn(__result, (GameObject)prefabProp.GetValue(getCached.Invoke(__instance, new[] { __0 })));
                LearnTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
                return; // this one was made in full
            }
            if (plan == null) return;
            ++SlimEntities;
            if (FirstShape && !checkedShapes && plan.Mergeable && !inPreview) Mergeables.Add(__result);
            if (inPreview) FillAll(__result, plan);
            else if (Verify && (Checked < VerifyEntities || plan.HiddenPaths.Count > 0 && hiddenChecked.Add(plan.Name))) { FillAll(__result, plan); Check(__result, plan); }
            else if (HiddenParts && plan.HiddenPaths.Count > 0) RegisterHidden(__result, plan);
        }

        // ---- learning ----

        private static Plan Learn(GameObject entity, GameObject prefab)
        {
            if (SharedNames.Contains(prefab.name)) { ++StockTemplates; return null; } // plans are found by name: two buildings must not share one
            string why;
            try
            {
                var components = Components(entity);
                var model = modelType == null ? null : components.Cast<object>().FirstOrDefault(c => modelType.IsInstanceOfType(c));
                var building = !Unfinished ? null : components.Cast<object>().FirstOrDefault(c => buildingModelType.IsInstanceOfType(c));
                var unfinished = building == null ? null : (GameObject)unfinishedModel.GetValue(building);
                if (unfinished != null && unfinished.transform.childCount == 0) unfinished = null;
                // One-way track sign posts (TrackSigns); empty when that switch is off or the track is not managed.
                var signs = TrackSigns.SignRoots(components.Cast<object>().FirstOrDefault(TrackSigns.IsTrack));
                // Path and tube model holders (LazyPathModels); empty when that switch is off or the entity has none.
                var holders = LazyPathModels.HoldersOf(entity);
                if (!HiddenParts && model == null && unfinished == null && signs.Length == 0 && holders.Length == 0) return null;
                var plan = new Plan { Name = prefab.name };
                var known = true; // the shapes, construction models, signs and path holders were accepted
                why = Learn(plan, entity, prefab, components, model, unfinished, signs, holders);
                if (unfinished != null)
                {
                    if (why == null)
                    {
                        ++UnfinishedTemplates;
                        if (plan.Variants[plan.UnfinishedPath].Services)
                        {
                            ++MovingTemplates;
                            Debug.Log($"[LoadSpeed] unfinished model of {prefab.name} has moving parts: made when needed by the game's instantiator");
                        }
                    }
                    else
                    {
                        // The unfinished model cannot be left out here; the joined shapes may still be.
                        ++UnfinishedStock;
                        Debug.Log($"[LoadSpeed] unfinished model of {prefab.name} left as it is ({why})");
                        if (!HiddenParts && model == null && signs.Length == 0 && holders.Length == 0) return null;
                        plan = new Plan { Name = prefab.name };
                        why = Learn(plan, entity, prefab, components, model, null, signs, holders);
                    }
                }
                if (HiddenParts)
                {
                    // Existing roots that stay as they are: the hidden parts are learned in a plan without them.
                    if (ByName.ContainsKey(prefab.name)) { ++StockTemplates; return null; } // plans are found by name, so a second template keeps out
                    if (why != null)
                    {
                        Debug.Log($"[LoadSpeed] slim variants: {prefab.name} left as it is ({why})");
                        plan = new Plan { Name = prefab.name }; why = null; known = false;
                    }
                    try { LearnHidden(plan, entity, prefab, components, signs.Concat(holders)); }
                    catch (Exception e)
                    {
                        foreach (var path in plan.Variants.Where(v => v.Value.Hidden).Select(v => v.Key).ToList()) plan.Variants.Remove(path);
                        plan.HiddenPaths.Clear();
                        Debug.LogError($"[LoadSpeed] hidden parts of {prefab.name} left in the template: {e}");
                    }
                    if (plan.Variants.Count == 0) { ++StockTemplates; return null; }
                }
                if (why == null)
                {
                    // Nothing has been changed until here.
                    if (stashRoot == null) { stashRoot = new GameObject("LoadSpeed variant stash"); stashRoot.SetActive(false); }
                    var shapes = plan.ShapePaths == null ? null : new HashSet<string>(plan.ShapePaths.SelectMany(r => r).Where(p => p != null));
                    var movedRoots = false;
                    foreach (var kv in plan.Variants)
                    {
                        var source = prefab.transform.Find(kv.Key);
                        var stash = new GameObject(plan.Name + "/" + kv.Key).transform;
                        stash.SetParent(stashRoot.transform, false);
                        while (source.childCount > 0) source.GetChild(0).SetParent(stash, false);
                        kv.Value.Stash = stash;
                        if (shapes == null || !shapes.Contains(kv.Key)) continue;
                        // The empty shape root leaves the template too; a copy of it is made when its shape is chosen.
                        if (standIn == null) { standIn = new GameObject("LoadSpeed shape stand-in"); standIn.transform.SetParent(stashRoot.transform, false); standIn.SetActive(false); }
                        source.SetParent(stashRoot.transform, false);
                        kv.Value.EmptyRoot = source;
                        movedRoots = true;
                    }
                    if (movedRoots) ++RootTemplates;
                    plan.Mergeable = model != null;
                    if (known) LazyPathModels.Accepted(entity);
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
        private static string Learn(Plan plan, GameObject entity, GameObject prefab, IList components, object model, GameObject unfinished, GameObject[] signs, GameObject[] holders)
        {
            if (ByName.ContainsKey(plan.Name)) return "second template with this name";
            var roots = new Dictionary<GameObject, Variant>();
            if (model != null) foreach (var variations in (IEnumerable)modelsArray.GetValue(model))
            {
                // The constructor already picks the shape without neighbours, the same one for every entity. With FirstShape it is
                // left out too (most placed pieces have neighbours) and made when SetMatchingModel settles on it.
                var first = (GameObject)currentModel.GetValue(variations);
                foreach (var v in (IEnumerable)variationModels.GetValue(variations))
                {
                    var root = (GameObject)variationModel.GetValue(v);
                    if (root == null || (root == first && !FirstShape) || root.transform.childCount == 0 || roots.ContainsKey(root)) continue;
                    var problem = AddVariant(plan, entity, prefab, root, roots);
                    if (problem != null) return problem;
                }
            }
            if (unfinished != null)
            {
                var problem = AddVariant(plan, entity, prefab, unfinished, roots, true, moving: services != null);
                if (problem != null) return problem;
                plan.UnfinishedPath = RelPath(entity.transform, unfinished.transform);
            }
            foreach (var sign in signs)
            {
                if (sign.transform.childCount == 0 || roots.ContainsKey(sign)) continue;
                var problem = AddVariant(plan, entity, prefab, sign, roots);
                if (problem != null) return problem;
            }
            // Path and tube holders: the same rules as the models (names, references) apply; colliders are allowed and replayed by Fill.
            foreach (var holder in holders)
            {
                if (holder.transform.childCount == 0 || roots.ContainsKey(holder)) continue;
                var problem = AddVariant(plan, entity, prefab, holder, roots, true, LazyPathModels.IsPathHolder(holder));
                if (problem != null) return problem;
            }
            if (roots.Count == 0) return HiddenParts ? null : "no shape variants with parts";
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
            if (ShapeRoots && model != null)
            {
                plan.ShapePaths = ShapePathsOf(entity, components, model, plan, out var kept);
                if (kept != null) Debug.Log($"[LoadSpeed] shape roots of {plan.Name} stay in the template ({kept})");
            }
            return null;
        }

        // ---- HiddenParts ----
        // Parts of any building that start hidden in every entity (an inactive root with children) are left out of the
        // template and made when the root is first shown. A candidate is taken only when every check below passes.

        private const int HiddenRescans = 8, HiddenLogs = 60;

        // The component types a candidate may have, by full name. Anything else stays in the template.
        private static readonly string[] HiddenTypes =
        {
            // No colliders: code that switches colliders usually looks them up below the object before it is shown.
            "UnityEngine.Transform", "UnityEngine.MeshFilter", "UnityEngine.MeshRenderer",
        };

        // Only these components may hold a candidate's parts in a list: their order does not change what the game shows.
        private static bool HiddenListOwner(object owner)
        {
            var name = owner.GetType().FullName;
            return name == EntityMaterials || name == Highlightable || name == HueTurn || name == DynamicModel;
        }

        // Learns the hidden roots of one template into the plan. The plan's existing variants are never changed by this.
        private static void LearnHidden(Plan plan, GameObject entity, GameObject prefab, IList components, IEnumerable<GameObject> managed)
        {
            var existing = managed.Where(g => g != null).Select(g => g.transform).ToList(); // signs and path holders have their own feature, accepted here or not
            foreach (var key in plan.Variants.Keys) { var t = entity.transform.Find(key); if (t != null) existing.Add(t); }
            var tops = new List<Transform>();
            Discover(entity.transform, existing, tops);
            var candidates = new List<(GameObject root, string path, Variant variant)>();
            var roots = new Dictionary<GameObject, Variant>();
            foreach (var top in tops)
            {
                var problem = CandidateProblem(top) ?? AddVariant(plan, entity, prefab, top.gameObject, roots, true);
                if (problem != null) { ++HiddenDropped; LogHidden(prefab.name, top, problem); continue; }
                var path = RelPath(entity.transform, top);
                var variant = plan.Variants[path];
                variant.Hidden = true;
                variant.Objects = top.GetComponentsInChildren<Transform>(true).Length - 1;
                candidates.Add((top.gameObject, path, variant));
            }
            // A candidate that a component refers to in a bad way is dropped alone; the rest are scanned again, at most HiddenRescans times.
            var rescans = 0;
            while (candidates.Count > 0)
            {
                var (problem, culprit) = ScanCandidates(components, candidates);
                if (problem == null) break;
                var index = culprit == null ? -1 : candidates.FindIndex(c => ReferenceEquals(c.variant, culprit));
                if (index < 0 || ++rescans > HiddenRescans)
                {
                    foreach (var c in candidates) DropHidden(plan, c, problem);
                    candidates.Clear();
                    break;
                }
                DropHidden(plan, candidates[index], problem);
                candidates.RemoveAt(index);
            }
            if (candidates.Count == 0) return;
            ++HiddenTemplates;
            foreach (var c in candidates) { plan.HiddenPaths.Add(c.path); ++HiddenRoots; }
        }

        // The top-most inactive roots below the entity that are not, and do not contain, an existing root.
        private static void Discover(Transform parent, List<Transform> existing, List<Transform> tops)
        {
            for (var i = 0; i < parent.childCount; ++i)
            {
                var child = parent.GetChild(i);
                if (existing.Any(r => child == r || child.IsChildOf(r))) continue; // inside or equal to an existing root
                if (existing.Any(r => r.IsChildOf(child))) { Discover(child, existing, tops); continue; } // an ancestor of one: look below it
                if (!child.gameObject.activeSelf && child.childCount > 0) { tops.Add(child); continue; }
                Discover(child, existing, tops);
            }
        }

        // The first reason a candidate cannot be hidden on its own, or null. The root itself may be looked up by name.
        private static string CandidateProblem(Transform top)
        {
            if (top.name == "#Unfinished" || top.name == "#Finished") return "the game's own building model"; // the game reads their children itself
            var place = BeaverPlace(top);
            if (place != null) return "places for beavers: " + place;
            foreach (var t in top.GetComponentsInChildren<Transform>(true))
            {
                foreach (var c in t.GetComponents<Component>())
                    if (c == null || Array.IndexOf(HiddenTypes, c.GetType().FullName) < 0)
                        return "component " + (c == null ? "missing" : c.GetType().Name) + " on " + t.name;
                if (t != top && Found.Contains(t.gameObject)) return "looked up by name: " + t.name;
            }
            return null;
        }

        // Scans the components for references to the candidates' parts, with the candidates' own dictionary.
        private static (string problem, Variant culprit) ScanCandidates(IList components, List<(GameObject root, string path, Variant variant)> candidates)
        {
            var hidden = new Dictionary<Object, (Variant variant, int transform)>();
            foreach (var c in candidates)
            {
                c.variant.Targets.Clear();
                c.variant.Materials = false;
                var all = c.root.GetComponentsInChildren<Transform>(true);
                for (var i = 1; i < all.Length; ++i)
                {
                    hidden[all[i].gameObject] = (c.variant, i);
                    foreach (var comp in all[i].GetComponents<Component>()) if (comp != null) hidden[comp] = (c.variant, i);
                }
            }
            var scan = new Scanner { Hidden = hidden, Strict = true };
            for (var i = 0; i < components.Count; ++i)
            {
                scan.FromEnd = components.Count - i;
                scan.Owner = components[i];
                scan.Path.Clear();
                scan.Walk(components[i], 0);
                if (scan.Problem != null) return (scan.Problem, scan.Culprit);
            }
            return (null, null);
        }

        private static void DropHidden(Plan plan, (GameObject root, string path, Variant variant) candidate, string reason)
        {
            plan.Variants.Remove(candidate.path);
            candidate.variant.Targets.Clear();
            ++HiddenDropped;
            LogHidden(plan.Name, candidate.root.transform, reason);
        }

        private static void LogHidden(string template, Transform root, string reason)
        {
            if (hiddenLogged++ < HiddenLogs) Debug.Log($"[LoadSpeed] hidden parts of {template}/{root.name} left in the template ({reason})");
        }

        // An entity of a template with hidden roots. A root already shown is made now; the others wait for SetActive.
        private static void RegisterHidden(GameObject entity, Plan plan)
        {
            foreach (var path in plan.HiddenPaths)
            {
                var root = entity.transform.Find(path);
                if (root == null || root.childCount > 0) continue;
                var variant = plan.Variants[path];
                if (root.gameObject.activeSelf)
                {
                    try { Fill(entity, root.gameObject, variant); ++HiddenFilled; }
                    catch (Exception e) { Fail(root.gameObject, e); }
                    continue;
                }
                Waiting[root.gameObject.GetEntityId()] = variant; // the entity id is only a key here
                HiddenObjectsLeftOut += variant.Objects;
            }
        }

        // Main thread only. Only a waiting root that is set active is made; every other SetActive call returns at once.
        private static void BeforeSetActive(GameObject __instance, bool value)
        {
            if (!value || Waiting.Count == 0) return;
            var id = __instance.GetEntityId(); // the entity id is only a key here
            if (!Waiting.TryGetValue(id, out var variant)) return;
            Waiting.Remove(id);
            if (__instance.transform.childCount > 0) return;
            try
            {
                var holder = __instance.GetComponentInParent(cacheType, true);
                if (holder == null) throw new InvalidOperationException("no entity above " + __instance.name);
                Fill(holder.gameObject, __instance, variant);
                ++HiddenFilled;
            }
            catch (Exception e) { Fail(__instance, e); }
        }

        // ShapeRoots: the paths of the mergeable model's shapes, or null (roots stay) with why. Only the model may reach a shape root.
        private static string[][] ShapePathsOf(GameObject entity, IList components, object model, Plan plan, out string why)
        {
            why = null;
            var rows = new List<string[]>();
            var shapes = new List<GameObject>();
            foreach (var variations in (IEnumerable)modelsArray.GetValue(model))
            {
                var row = new List<string>();
                foreach (var v in (IEnumerable)variationModels.GetValue(variations))
                {
                    var root = (GameObject)variationModel.GetValue(v);
                    if (root == null) { row.Add(null); continue; }
                    shapes.Add(root);
                    if (!root.transform.IsChildOf(entity.transform)) { why = "outside the building: " + root.name; return null; }
                    var path = RelPath(entity.transform, root.transform);
                    if (!plan.Variants.ContainsKey(path)) { why = "not a variant: " + path; return null; }
                    row.Add(path);
                }
                rows.Add(row.ToArray());
            }
            if (shapes.Count == 0) { why = "no shape roots"; return null; }
            // Throwaway variants: the scan below must not add targets to the real ones.
            var hidden = new Dictionary<Object, (Variant variant, int transform)>();
            var dummies = new List<Variant>();
            foreach (var root in shapes)
            {
                if (root.GetComponents<Component>().Any(c => !(c is Transform))) { why = "component on " + root.name; return null; }
                if (Found.Count(f => f == root) > 1) { why = "looked up by name more than once: " + root.name; return null; }
                var dummy = new Variant();
                dummies.Add(dummy);
                hidden[root] = (dummy, 0);
                hidden[root.transform] = (dummy, 0); // a field that points at the root's transform is a reference too
            }
            var scan = new Scanner { Hidden = hidden };
            for (var i = 0; i < components.Count; ++i)
            {
                var c = components[i];
                if (c == null || modelType.IsInstanceOfType(c)) continue;
                scan.FromEnd = components.Count - i;
                scan.Owner = c;
                scan.Path.Clear();
                scan.Walk(c, 0);
                if (scan.Problem != null || dummies.Any(d => d.Targets.Count > 0)) { why = c.GetType().Name + " refers to a shape root" + (scan.Problem != null ? ": " + scan.Problem : ""); return null; }
            }
            return rows.ToArray();
        }

        private static readonly Dictionary<Type, bool> Injected = new Dictionary<Type, bool>();

        // True for a component that gets game services through an [Inject] method, such as the animator of a moving part.
        // Only the game's own instantiator calls that method: a plain copy would throw as soon as it wakes.
        internal static bool NeedsServices(Type type)
        {
            if (Injected.TryGetValue(type, out var needs)) return needs;
            for (var t = type; t != null && t != typeof(MonoBehaviour) && !needs; t = t.BaseType)
                needs = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Any(m => m.CustomAttributes.Any(a => a.AttributeType.Name == "InjectAttribute"));
            return Injected[type] = needs;
        }

        // The game collects these places from all children once, when the building wakes (SlotRetriever), so parts added
        // later are missed: a missing place breaks the building, or beavers stand in the wrong spot.
        private static string BeaverPlace(Transform root) =>
            root.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name.StartsWith("#Slot#", StringComparison.Ordinal))?.name;

        private static readonly Dictionary<Type, bool> ReadsAnimators = new Dictionary<Type, bool>();

        // True for a component that may keep the animators of the whole building from the moment it wakes: the game's two that
        // collect all of them, and any from another mod whose DLL uses the game's animators. It would miss one made later.
        internal static bool KeepsAnimators(Type type)
        {
            if (ReadsAnimators.TryGetValue(type, out var keeps)) return keeps;
            var game = System.IO.Path.GetDirectoryName(animatorType.Assembly.Location); // a mod loaded from memory has an empty location
            for (var t = type; t != null && t != typeof(object) && !keeps; t = t.BaseType)
            {
                keeps = t.FullName == "Timberborn.MechanicalSystemUI.MechanicalNodeAnimator" || t.FullName == "Timberborn.ModularShafts.ModularShaftAnimator"
                    || !t.Assembly.Location.StartsWith(game, StringComparison.OrdinalIgnoreCase)
                        && t.Assembly.GetReferencedAssemblies().Any(a => a.Name == animatorType.Assembly.GetName().Name);
            }
            return ReadsAnimators[type] = keeps;
        }

        // Why the moving parts below root cannot be made later in this building, or null.
        private static string AnimatorProblem(GameObject entity, GameObject root)
        {
            foreach (var type in Components(entity).Cast<object>().Concat(entity.GetComponentsInChildren<MonoBehaviour>(true)).Where(c => c != null).Select(c => c.GetType()))
                if (KeepsAnimators(type)) return "animators kept by " + type.Name;
            // Most of the game's components take the first animator of the building. That must stay the one of the finished model.
            var first = entity.GetComponentInChildren(animatorType, true);
            return first != null && first.transform.IsChildOf(root.transform) ? "the building's first animator is in " + root.name : null;
        }

        // The game's animator of a model and its moving nodes; a component of any other kind keeps the model stock.
        internal static bool CanMove(Type type) => type == animatorType || type == nodeUpdaterType;

        private static string AddVariant(Plan plan, GameObject entity, GameObject prefab, GameObject root, Dictionary<GameObject, Variant> roots, bool colliders = false, bool pathHolder = false, bool moving = false)
        {
            if (!root.transform.IsChildOf(entity.transform)) return "variant outside the building: " + root.name;
            var path = RelPath(entity.transform, root.transform);
            var source = prefab.transform.Find(path);
            if (source == null || plan.Variants.ContainsKey(path) || entity.transform.Find(path) != root.transform) return "variant path not unique: " + path;
            if (!colliders && root.GetComponentInChildren<Collider>(true) != null) return "collider in variant " + root.name;
            var place = BeaverPlace(root.transform);
            if (place != null) return "places for beavers: " + place;
            var needsServices = false;
            foreach (var part in root.GetComponentsInChildren<MonoBehaviour>(true).Concat(source.GetComponentsInChildren<MonoBehaviour>(true))) // source is what gets copied
            {
                if (part == null || !NeedsServices(part.GetType())) continue;
                if (!moving || !CanMove(part.GetType())) return $"needs the game's services: {part.GetType().Name} on {part.name}";
                needsServices = true;
            }
            // An animator collects its moving parts once, when it wakes: one at or above the root would never see parts added later.
            if (needsServices && root.GetComponentInParent(animatorType, true) != null) return "an animator above the moving parts of " + root.name;
            if (needsServices)
            {
                var problem = AnimatorProblem(entity, root);
                if (problem != null) return problem;
            }
            var signature = Signature(root.transform, true);
            string stock = Signature(source, false, pathHolder), awake = Signature(root.transform, false, pathHolder);
            if (stock != awake) return $"variant {root.name} changed while it awoke: {FirstDifference(stock, awake)}";
            var all = root.GetComponentsInChildren<Transform>(true);
            roots[root] = plan.Variants[path] = new Variant
            {
                Signature = signature,
                Services = needsServices,
                Active = all.Select(t => t.gameObject.activeSelf).ToArray(),
                Layers = all.Select(t => t.gameObject.layer).ToArray(),
                Drawn = all.Select(t => t.GetComponent<Renderer>() is Renderer r && r != null && r.enabled).ToArray(),
                ColliderStates = all.Select(t => t.GetComponents<Collider>().Select(c => c.enabled).ToArray()).ToArray(),
            };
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
            public Variant Culprit; // the variant whose part caused Problem (HiddenParts drops only that one)
            public bool Strict; // HiddenParts candidates: a list of any other component is a problem
            public readonly List<Step> Path = new List<Step>();
            private readonly HashSet<object> seen = new HashSet<object>(ByReference.Instance);

            private bool IsHidden(object x) => x is Object u && Hidden.ContainsKey(u);

            private void Fail(string problem, Variant culprit) { Problem = problem; Culprit = culprit; }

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
                            if (IsHidden(e.Key)) { Fail(where + " is keyed by a hidden part", Hidden[(Object)e.Key].variant); return; }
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
                if (v is Object) { if (IsHidden(v)) Fail(where + " holds a hidden part", Hidden[(Object)v].variant); return; }
                if (v is IList list && (arrayAllowed || !(v is Array))) { WalkList(list, where, depth); return; }
                // Plain references (services, other components) are not followed: only collections own their items. A stored
                // lazy query would run game code when walked; real collections have a Count.
                if (v is IEnumerable items && (v is ICollection || AccessTools.Property(v.GetType(), "Count") != null))
                    foreach (var x in items) if (IsHidden(x)) { Fail(where + " (collection) holds a hidden part", Hidden[(Object)x].variant); return; }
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
                    if (Strict && !HiddenListOwner(Owner)) { Fail(where + " is a list of another component", at.variant); return; }
                    if (part is Component c && c.GetComponents(part.GetType()).Length > 1) { Fail(where + " holds one of several equal components", at.variant); return; }
                    if (Path.Any(s => s.Key != null && !(s.Key is string) && !s.Key.GetType().IsValueType)) { Fail(where + " sits under a key that differs per entity", at.variant); return; }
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
                        if (Owner.GetType().FullName != EntityMaterials) { Fail(where + " holds hidden parts in a struct list", at.variant); return; }
                        at.variant.Materials = true;
                    }
            }
        }

        // ---- filling ----

        private static void AfterMatch(object __instance)
        {
            if (ByName.Count == 0 || instantiating > 0) return; // while components awake, lists are not complete yet
            var root = (GameObject)currentModel.GetValue(__instance);
            if (root == null || root.transform.childCount > 0 || ReferenceEquals(root, standIn)) return;
            try
            {
                var entity = (GameObject)gameObjectProp.GetValue(variationsBlock.GetValue(__instance));
                if (ByName.TryGetValue(TemplateName(entity), out var plan) && plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant) && !variant.Hidden && !ViewFill.Defer(entity, root)) Fill(entity, root, variant);
            }
            catch (Exception e) { Fail(root, e); }
        }

        private static void BeginMatch(object __instance) => matching = __instance;
        private static void EndMatch() => matching = null;

        // AddModel's name lookup. Under ShapeRoots, a template with left-out shape roots gets the stand-in instead; the
        // real root is made when its shape is chosen (AfterGetModel).
        private static GameObject FindShape(GameObject entity, string name)
        {
            if (!ReferenceEquals(entity, lastEntity)) { lastEntity = entity; lastPlan = ByName.TryGetValue(TemplateName(entity), out var p) ? p : null; }
            if (lastPlan != null && lastPlan.ShapePaths != null) { ++RootsLeftOut; return standIn; }
            return Timberborn.Common.GameObjectExtensions.FindChild(entity, name);
        }

        // AddModel calls FindChild once; that call goes to FindShape. Any other count means the method is not the one checked.
        private static IEnumerable<CodeInstruction> ShapeLookup(IEnumerable<CodeInstruction> code)
        {
            var list = code.ToList();
            var replaced = 0;
            foreach (var ins in list)
                if (ins.Calls(findChild)) { ins.operand = findShape; ++replaced; }
            if (replaced != 1) throw new InvalidOperationException("AddModel has " + replaced + " FindChild calls");
            return list;
        }

        // The stand-in is the chosen model only while the game is still building the entity. Asked for the chosen shape
        // once it is settled, the variation makes its real root and hands that out.
        private static void AfterGetModel(object __instance, ref GameObject __result)
        {
            if (standIn == null || !ReferenceEquals(__result, standIn) || instantiating > 0 || matching == null) return;
            try
            {
                var entity = (GameObject)gameObjectProp.GetValue(variationsBlock.GetValue(matching));
                if (!ByName.TryGetValue(TemplateName(entity), out var plan) || plan.ShapePaths == null) throw new InvalidOperationException("no shape plan for " + entity.name);
                var model = Components(entity).Cast<object>().FirstOrDefault(c => modelType.IsInstanceOfType(c));
                var i = IndexOfRef((IEnumerable)modelsArray.GetValue(model), matching);
                var j = IndexOfRef((IEnumerable)variationModels.GetValue(matching), __instance);
                __result = MakeRoot(entity, plan, plan.ShapePaths[i][j], __instance);
            }
            catch (Exception e) { RootFailed(e); }
        }

        private static int IndexOfRef(IEnumerable items, object x)
        {
            var i = 0;
            foreach (var y in items) { if (ReferenceEquals(y, x)) return i; ++i; }
            return -1;
        }

        // The shape root at the path: the one already there, or a copy of the template's empty root. The variation keeps it.
        private static GameObject MakeRoot(GameObject entity, Plan plan, string path, object variation)
        {
            var root = entity.transform.Find(path);
            if (root == null)
            {
                var cut = path.LastIndexOf('/');
                var parent = cut < 0 ? entity.transform : entity.transform.Find(path.Substring(0, cut));
                if (parent == null) throw new InvalidOperationException("no parent for " + path);
                var empty = plan.Variants[path].EmptyRoot;
                root = Object.Instantiate(empty.gameObject, parent, false).transform;
                root.name = empty.name;
                root.gameObject.SetActive(false);
                ++RootsMade;
            }
            variationModel.SetValue(variation, root.gameObject);
            return root.gameObject;
        }

        // Makes every shape root of the entity that is still the stand-in, and chooses again where the stand-in is current.
        private static bool MakeAllRoots(GameObject entity, Plan plan)
        {
            var model = Components(entity).Cast<object>().FirstOrDefault(c => modelType.IsInstanceOfType(c));
            if (model == null) return false;
            var rows = ((IEnumerable)modelsArray.GetValue(model)).Cast<object>().ToList();
            var any = false;
            for (var i = 0; i < rows.Count; ++i)
            {
                var variations = ((IEnumerable)variationModels.GetValue(rows[i])).Cast<object>().ToList();
                for (var j = 0; j < variations.Count; ++j)
                {
                    if (!ReferenceEquals(variationModel.GetValue(variations[j]), standIn)) continue;
                    try { MakeRoot(entity, plan, plan.ShapePaths[i][j], variations[j]); any = true; }
                    catch (Exception e) { RootFailed(e); }
                }
            }
            foreach (var variations in rows)
                if (ReferenceEquals(currentModel.GetValue(variations), standIn)) Rechoose(variations);
            return any;
        }

        // Chooses the shape again, as the game does when a neighbour changes. Returns the new current model, or null when that fails.
        private static GameObject Rechoose(object variations)
        {
            try { setMatching.Invoke(variations, new object[] { false, false, false, false, false, false }); }
            catch (Exception e) { RootFailed(e); return null; }
            return (GameObject)currentModel.GetValue(variations);
        }

        private static void RootFailed(Exception e) { if (++RootFailures <= 5) Debug.LogError("[LoadSpeed] shape roots: " + e); }

        // A lookup by name that finds nothing: if the entity has empty variants, make them and look again.
        private static Exception AfterFind(GameObject __0, string __1, ref Transform __result, Exception __exception)
        {
            if (__exception == null) { if (learning && __result != null) Found.Add(__result.gameObject); return null; }
            if (instantiating > 0 || __0 == null || !ByName.TryGetValue(TemplateName(__0), out var plan) || !FillAll(__0, plan)) return __exception;
            var found = Timberborn.Common.GameObjectExtensions.FindChildTransform(__0, __1); // nothing is empty now, so this cannot come back here
            __result = found;
            return null;
        }

        // ViewFill: the piece has come into view. Its shape may have changed or been made since it was put aside.
        internal static bool FillWaiting(GameObject entity, GameObject root)
        {
            if (entity == null || root == null || !root.activeSelf || root.transform.childCount > 0) return false;
            if (!ByName.TryGetValue(TemplateName(entity), out var plan) || !plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant) || variant.Hidden) return false;
            try { Fill(entity, root, variant); return true; }
            catch (Exception e) { Fail(root, e); return false; }
        }

        private static bool FillAll(GameObject entity, Plan plan)
        {
            var any = plan.ShapePaths != null && MakeAllRoots(entity, plan);
            foreach (var kv in plan.Variants)
            {
                var root = entity.transform.Find(kv.Key);
                if (root == null || root.childCount > 0) continue;
                try { Fill(entity, root.gameObject, kv.Value); any = true; }
                catch (Exception e) { Fail(root.gameObject, e); }
            }
            return any;
        }

        // Whether the game's entity has a learned template with this holder as a variant (LazyPathModels).
        internal static bool Learning => learning;

        internal static bool PlannedVariant(GameObject entity, GameObject holder) =>
            ByName.TryGetValue(TemplateName(entity), out var plan) && plan.Variants.TryGetValue(RelPath(entity.transform, holder.transform), out var held) && !held.Hidden;

        // Fills an empty planned variant from its stash. A failure is counted and logged like the other fills; false then.
        internal static bool FillVariant(GameObject entity, GameObject root)
        {
            if (!ByName.TryGetValue(TemplateName(entity), out var plan) || !plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant) || variant.Hidden) return false;
            try { Fill(entity, root, variant); return true; }
            catch (Exception e) { Fail(root, e); return false; }
        }

        // TrackSigns: the sign posts of a track being made. A root with parts is stock or already filled, so it is left alone.
        internal static void FillSigns(GameObject entity, params GameObject[] roots)
        {
            foreach (var root in roots)
            {
                if (root == null || root.transform.childCount > 0) continue;
                if (!ByName.TryGetValue(TemplateName(entity), out var plan) || !plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant) || variant.Hidden) continue;
                Fill(entity, root, variant);
            }
        }

        // TrackSigns: a twin made after the load joins the hue renderer array and takes the entity's colours. Without the
        // shared lookups nothing can be painted, so the twin keeps the game's own look.
        internal static void AddParts(GameObject entity, GameObject root)
        {
            if (!sharedReady) return;
            var components = Components(entity);
            var hue = Get(components, HueTurn);
            if (hue != null) { HueBefore(hue); AppendRenderers(hue, root); }
            Paint(components, entity, root);
            if (hue != null) HueAfter(hue);
        }

        private static void AppendRenderers(object hue, GameObject root)
        {
            var field = FieldsOf(hue.GetType()).FirstOrDefault(f => f.Name.Contains("Renderers") && f.FieldType.IsArray)
                ?? throw new MissingFieldException(HueTurn + " renderer array");
            var old = (Array)field.GetValue(hue);
            var element = old.GetType().GetElementType();
            var added = new List<Renderer>();
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                if (element.IsInstanceOfType(r) && Array.IndexOf(old, r) < 0) added.Add(r);
            if (added.Count == 0) return;
            var grown = Array.CreateInstance(element, old.Length + added.Count);
            Array.Copy(old, grown, old.Length);
            for (var i = 0; i < added.Count; ++i) grown.SetValue(added[i], old.Length + i);
            field.SetValue(hue, grown);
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
                (variant.Services ? services.Instantiate(source, root.transform) : Object.Instantiate(source, root.transform, false)).name = source.name;
            }
            if (variant.Services) ++MovingFilled;
            var parts = Buffer;
            root.GetComponentsInChildren(true, parts);
            for (var i = 1; i < parts.Count; ++i)
            {
                var part = parts[i].gameObject;
                if (part.layer != variant.Layers[i]) part.layer = variant.Layers[i];
                var drawn = part.GetComponent<Renderer>();
                if (drawn != null && drawn.enabled != variant.Drawn[i]) drawn.enabled = variant.Drawn[i];
                if (part.activeSelf != variant.Active[i]) part.SetActive(variant.Active[i]);
                var states = variant.ColliderStates[i];
                if (states.Length == 0) continue;
                var colliders = part.GetComponents<Collider>();
                for (var k = 0; k < colliders.Length && k < states.Length; ++k) if (colliders[k].enabled != states[k]) colliders[k].enabled = states[k];
            }
            // Before the parts are registered below: EntityMaterials reads the renderers' materials.
            LazyPathModels.BeforeParts(root);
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
            LazyPathModels.OnFill(root);
            ++Filled;
            if (SelfCheck.On && variant.Services)
            {
                var made = Signature(root.transform, true);
                SelfCheck.Compare(TemplateName(entity), variant.Signature, made, () => FirstDifference(variant.Signature, made));
            }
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
        // (HueAndTurnX colours are a highlight). New parts get what the entity's other parts already have. Grayscale is the
        // exception: the game makes only the finished models of a building site grey, never the unfinished one.
        private static void Paint(IList components, GameObject entity, GameObject root)
        {
            var highlight = Get(components, Highlightable);
            if (highlight == null) return;
            entity.GetComponentsInChildren(true, Renderers);
            var building = Get(components, BuildingModelName);
            var inUnfinished = InModel(building, 0, root.transform);
            // ConstructionModeModel is enabled exactly while the building is a site.
            var greySite = (InModel(building, 1, root.transform) || InModel(building, 2, root.transform))
                && Get(components, SiteMode) is object mode && (bool)componentEnabled.GetValue(mode);
            float? gray = greySite ? 1f : (float?)null;
            Color? light = null;
            foreach (var r in Renderers)
            {
                var m = r.sharedMaterial;
                if (m == null || r.transform.IsChildOf(root.transform)) continue;
                if (gray == null && !inUnfinished && m.HasProperty(grayscale) && !InModel(building, 0, r.transform)) gray = m.GetFloat(grayscale);
                if (light == null && m.HasProperty(lighting)) light = m.GetColor(lighting);
                if ((gray != null || inUnfinished) && light != null) break;
            }
            Renderers.Clear();
            if ((gray ?? 0f) != 0f || (light ?? Color.white) != Color.white)
                setProperties.Invoke(highlightColorer.GetValue(highlight), new object[] { root, null, gray, light });
            if ((bool)highlighted.GetValue(highlight)) updateHighlight.Invoke(highlight, null);
        }

        // Whether a part belongs to this one of paintModels.
        private static bool InModel(object building, int model, Transform part) =>
            building != null && paintModels[model].GetValue(building) is GameObject root && root != null && part.IsChildOf(root.transform);

        // Once after the load: a piece whose chosen shape is still empty would be invisible. None is expected, because the
        // game picks a shape for every placed piece; any found is made here and counted.
        // Pieces that never pick a shape during the load keep the first one, so it is made before the first frame.
        private static void FillFirstShapes() => FirstFilled += FillShown();

        private static bool CheckFirstShapes()
        {
            if (checkedShapes) return true;
            FirstEmpty = FillShown();
            checkedShapes = true;
            Mergeables.Clear();
            Mergeables.TrimExcess();
            return true;
        }

        private static int FillShown()
        {
            var count = 0;
            foreach (var entity in Mergeables)
            {
                if (entity == null || !ByName.TryGetValue(TemplateName(entity), out var plan)) continue;
                var model = Components(entity).Cast<object>().FirstOrDefault(c => modelType.IsInstanceOfType(c));
                if (model == null) continue;
                foreach (var variations in (IEnumerable)modelsArray.GetValue(model))
                {
                    var root = (GameObject)currentModel.GetValue(variations);
                    if (standIn != null && ReferenceEquals(root, standIn)) root = Rechoose(variations); // a stand-in is current: choose again
                    if (root == null || ReferenceEquals(root, standIn) || root.transform.childCount > 0 || ViewFill.IsWaiting(root) || !plan.Variants.TryGetValue(RelPath(entity.transform, root.transform), out var variant) || variant.Hidden) continue;
                    if (ViewFill.Defer(entity, root)) continue;
                    ++count;
                    try { Fill(entity, root, variant); } catch (Exception e) { Fail(root, e); }
                }
            }
            return count;
        }

        // Verify only, after the load: every part of a filled entity must have the same colour and light, and the same
        // grayscale as the rest of its model (finished or not).
        private static bool CheckPaint()
        {
            PaintMismatches = 0;
            foreach (var entity in Painted)
            {
                if (entity == null) continue;
                var building = Get(Components(entity), BuildingModelName);
                var seen = new Dictionary<(int, bool), Color>();
                var bad = "";
                foreach (var r in entity.GetComponentsInChildren<MeshRenderer>(true))
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m == null) continue;
                        foreach (var id in new[] { emission, grayscale, lighting })
                        {
                            if (!m.HasProperty(id)) continue;
                            var value = id == grayscale ? new Color(m.GetFloat(id), 0, 0) : m.GetColor(id);
                            var key = (id, id == grayscale && InModel(building, 0, r.transform));
                            if (!seen.TryGetValue(key, out var first)) seen[key] = value;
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

        // The pose of an animated node is left out: its animator sets it, in every copy.
        // Names, order, meshes, materials and poses below a variant root, and with full also layers and renderer switches
        // (those are replayed). Shown/hidden is handled apart.
        // ignoreFirstMaterial leaves the materials of the first renderer out (path holders: stock code sets it in Awake).
        private static string Signature(Transform root, bool full, bool ignoreFirstMaterial = false)
        {
            var sb = new System.Text.StringBuilder();
            var materialSkipped = false;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == root) continue;
                sb.Append(RelPath(root, t));
                if (full) sb.Append(" l=").Append(t.gameObject.layer);
                var mf = t.GetComponent<MeshFilter>();
                if (mf != null) sb.Append(" m=").Append(mf.sharedMesh != null ? mf.sharedMesh.name : "null");
                var r = t.GetComponent<Renderer>();
                if (r != null)
                {
                    var hideMaterials = ignoreFirstMaterial && !materialSkipped;
                    if (ignoreFirstMaterial) materialSkipped = true;
                    sb.Append(" r=").Append(full ? r.enabled.ToString() : "").Append(':');
                    if (!hideMaterials) sb.Append(string.Join(",", r.sharedMaterials.Select(m => m == null ? "null" : m.name.Replace(" (Instance)", ""))));
                }
                foreach (var col in t.GetComponents<Collider>()) sb.Append(" c=").Append(ColliderSignature(col));
                if (nodeUpdaterType != null && t.GetComponent(nodeUpdaterType) != null) sb.Append(" p=animated;");
                else sb.Append(" p=").Append(t.localPosition).Append(t.localRotation.eulerAngles).Append(t.localScale).Append(';');
            }
            return sb.ToString();
        }

        // Type, trigger flag and local shape of a collider. Its enabled state is replayed, not compared.
        private static string ColliderSignature(Collider c)
        {
            var text = c.GetType().Name + " trigger=" + c.isTrigger;
            if (c is BoxCollider box) text += " size=" + box.size + " center=" + box.center;
            else if (c is SphereCollider sphere) text += " radius=" + sphere.radius + " center=" + sphere.center;
            else if (c is CapsuleCollider capsule) text += " radius=" + capsule.radius + " height=" + capsule.height + " direction=" + capsule.direction + " center=" + capsule.center;
            else if (c is MeshCollider mesh) text += " mesh=" + (mesh.sharedMesh == null ? "null" : mesh.sharedMesh.name);
            return text;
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

        internal sealed class ByReference : IEqualityComparer<object>
        {
            public static readonly ByReference Instance = new ByReference();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
