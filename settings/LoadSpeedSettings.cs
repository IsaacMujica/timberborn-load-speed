using Bindito.Core;
using ModSettings.Core;
using Timberborn.Modding;
using Timberborn.SettingsSystem;

namespace LoadSpeed.Settings
{
    // One switch per fix in Mod Settings. The fixes are installed when the game starts, before any save loads, so a
    // change applies from the next game start. StartMod reads the stored values itself (Switches.cs), so this class must
    // keep its name. It is shipped as LoadSpeed.ModSettings.bin and loaded only when Mod Settings is there (OptionalSettings.cs).
    public sealed class LoadSpeedSettings : ModSettingsOwner
    {
        public LoadSpeedSettings(ISettings settings, ModSettingsOwnerRegistry registry, ModRepository mods) : base(settings, registry, mods)
        {
            GraphCount = Box(nameof(GraphCount));
            GraphUnion = Box(nameof(GraphUnion));
            PathChildIndex = Box(nameof(PathChildIndex));
            TerrainBlockers = Box(nameof(TerrainBlockers));
            PathTemplate = Box(nameof(PathTemplate));
            LazyPathModels = Box(nameof(LazyPathModels));
            StageTemplate = Box(nameof(StageTemplate));
            ColliderTemplate = Box(nameof(ColliderTemplate));
            LoadBar = Box(nameof(LoadBar));
            LazyToolPreview = Box(nameof(LazyToolPreview));
            FlatBannerIndex = Box(nameof(FlatBannerIndex));
            DecalEvent = Box(nameof(DecalEvent));
            TerrainColliders = Box(nameof(TerrainColliders));
            TubeTrackerEvents = Box(nameof(TubeTrackerEvents));
            ButtressEvents = Box(nameof(ButtressEvents));
            MergeableDefer = Box(nameof(MergeableDefer));
            BuildingModelDefer = Box(nameof(BuildingModelDefer));
            DynamicModelNames = Box(nameof(DynamicModelNames));
            YielderRangeIndex = Box(nameof(YielderRangeIndex));
            LazyPlantingPreviews = Box(nameof(LazyPlantingPreviews));
            DirectSaveJson = Box(nameof(DirectSaveJson));
            TypeCache = Box(nameof(TypeCache));
            ModelTagStrip = Box(nameof(ModelTagStrip));
            MeshCopies = Box(nameof(MeshCopies));
            ModelFiles = Box(nameof(ModelFiles));
            ReadAhead = Box(nameof(ReadAhead));
            PreviewMap = Box(nameof(PreviewMap));
            TrimMap = Box(nameof(TrimMap));
            TrackSigns = Box(nameof(TrackSigns));
            SlimVariants = Box(nameof(SlimVariants));
            ViewFill = Box(nameof(ViewFill));
            ShapeRoots = Box(nameof(ShapeRoots));
            LazyUnfinished = Box(nameof(LazyUnfinished));
            MovingUnfinished = Box(nameof(MovingUnfinished));
            LazyStatusIcons = Box(nameof(LazyStatusIcons));
            NavMeshLists = Box(nameof(NavMeshLists));
            NavMeshPack = Box(nameof(NavMeshPack));
            NavShare = Box(nameof(NavShare));
            BlueprintText = Box(nameof(BlueprintText));
            AsyncSave = Box(nameof(AsyncSave));
            LeanSave = Box(nameof(LeanSave));
            MoreModLogsClock = Box(nameof(MoreModLogsClock));
            XRayShadows = Box(nameof(XRayShadows));
            T3mpWrapperCache = Box(nameof(T3mpWrapperCache));
            NaturalTemplate = Box(nameof(NaturalTemplate));
            HeapGiveBack = Box(nameof(HeapGiveBack));
            UnityGiveBack = Box(nameof(UnityGiveBack));
            CleanBeforeShow = Box(nameof(CleanBeforeShow));
            SpareMemory = Box(nameof(SpareMemory));
            TextureCopies = Box(nameof(TextureCopies));
            FinalMeshes = Box(nameof(FinalMeshes));
            EarlyMeshes = Box(nameof(EarlyMeshes));
            EarlyTextures = Box(nameof(EarlyTextures));
            EarlyGiveBack = Box(nameof(EarlyGiveBack));
            BundleTextures = Box(nameof(BundleTextures));
            BundleModels = Box(nameof(BundleModels));
            TrackMarkers = Box(nameof(TrackMarkers));
            OutlandLists = Box(nameof(OutlandLists));
            // Off by default until it passes an FPS test; -loadSpeedTrimAfterLoad turns it on for a test.
            TrimAfterLoad = Box(nameof(TrimAfterLoad), false);
            FreeOldCity = Box(nameof(FreeOldCity));
            OldCityLists = Box(nameof(OldCityLists));
            OldCityDeep = Box(nameof(OldCityDeep));
            OldCityStatics = Box(nameof(OldCityStatics));
            LoadCollections = Box(nameof(LoadCollections));
            CollectionsToTheEnd = Box(nameof(CollectionsToTheEnd));
            StrictCollections = Box(nameof(StrictCollections));
            ReloadCollect = Box(nameof(ReloadCollect));
            OldCityLinks = Box(nameof(OldCityLinks));
            // Off by default: an experiment; -loadSpeedEmptyOldCity turns it on for a test.
            EmptyOldCity = Box(nameof(EmptyOldCity), false);
            EventDispatch = Box(nameof(EventDispatch));
            TextPrefix = Box(nameof(TextPrefix));
            LocalClock = Box(nameof(LocalClock));
            BlueprintProperties = Box(nameof(BlueprintProperties));
            ComponentLookup = Box(nameof(ComponentLookup));
            SpriteOutlines = Box(nameof(SpriteOutlines));
            ModelNumbers = Box(nameof(ModelNumbers));
            HiddenParts = Box(nameof(HiddenParts));
        }

        // Names and tooltips are in Localizations/enUS.csv and esES.csv, by property name.
        private static ModSetting<bool> Box(string property, bool on = true) =>
            new ModSetting<bool>(on, ModSettingDescriptor.CreateLocalized("LoadSpeed." + property).SetLocalizedTooltip("LoadSpeed." + property + ".Tip"));

        public ModSetting<bool> GraphCount { get; }
        public ModSetting<bool> GraphUnion { get; }
        public ModSetting<bool> PathChildIndex { get; }
        public ModSetting<bool> TerrainBlockers { get; }
        public ModSetting<bool> PathTemplate { get; }
        public ModSetting<bool> StageTemplate { get; }
        public ModSetting<bool> ColliderTemplate { get; }
        public ModSetting<bool> NaturalTemplate { get; }
        public ModSetting<bool> LoadBar { get; }
        public ModSetting<bool> LazyToolPreview { get; }
        public ModSetting<bool> FlatBannerIndex { get; }
        public ModSetting<bool> TerrainColliders { get; }
        public ModSetting<bool> TubeTrackerEvents { get; }
        public ModSetting<bool> ButtressEvents { get; }
        public ModSetting<bool> MergeableDefer { get; }
        public ModSetting<bool> BuildingModelDefer { get; }
        public ModSetting<bool> DynamicModelNames { get; }
        public ModSetting<bool> YielderRangeIndex { get; }
        public ModSetting<bool> LazyPlantingPreviews { get; }
        public ModSetting<bool> DirectSaveJson { get; }
        public ModSetting<bool> AsyncSave { get; }
        public ModSetting<bool> LeanSave { get; }
        public ModSetting<bool> ModelTagStrip { get; }
        public ModSetting<bool> MeshCopies { get; }
        public ModSetting<bool> ModelFiles { get; }
        public ModSetting<bool> ReadAhead { get; }
        public ModSetting<bool> PreviewMap { get; }
        public ModSetting<bool> TrimMap { get; }
        public ModSetting<bool> TrackSigns { get; }
        public ModSetting<bool> ViewFill { get; }
        public ModSetting<bool> ShapeRoots { get; }
        public ModSetting<bool> LazyUnfinished { get; }
        public ModSetting<bool> MovingUnfinished { get; }
        public ModSetting<bool> LazyStatusIcons { get; }
        public ModSetting<bool> NavMeshLists { get; }
        public ModSetting<bool> NavMeshPack { get; }
        public ModSetting<bool> NavShare { get; }
        public ModSetting<bool> BlueprintText { get; }
        public ModSetting<bool> SlimVariants { get; }
        public ModSetting<bool> TypeCache { get; }
        public ModSetting<bool> MoreModLogsClock { get; }
        public ModSetting<bool> XRayShadows { get; }
        public ModSetting<bool> T3mpWrapperCache { get; }
        public ModSetting<bool> DecalEvent { get; }
        public ModSetting<bool> HeapGiveBack { get; }
        public ModSetting<bool> UnityGiveBack { get; }
        public ModSetting<bool> CleanBeforeShow { get; }
        public ModSetting<bool> SpareMemory { get; }
        public ModSetting<bool> LazyPathModels { get; }
        public ModSetting<bool> TextureCopies { get; }
        public ModSetting<bool> FinalMeshes { get; }
        public ModSetting<bool> EarlyMeshes { get; }
        public ModSetting<bool> EarlyTextures { get; }
        public ModSetting<bool> EarlyGiveBack { get; }
        public ModSetting<bool> BundleTextures { get; }
        public ModSetting<bool> BundleModels { get; }
        public ModSetting<bool> TrackMarkers { get; }
        public ModSetting<bool> OutlandLists { get; }
        public ModSetting<bool> TrimAfterLoad { get; }
        public ModSetting<bool> FreeOldCity { get; }
        public ModSetting<bool> OldCityLists { get; }
        public ModSetting<bool> OldCityDeep { get; }
        public ModSetting<bool> OldCityStatics { get; }
        public ModSetting<bool> LoadCollections { get; }
        public ModSetting<bool> CollectionsToTheEnd { get; }
        public ModSetting<bool> StrictCollections { get; }
        public ModSetting<bool> ReloadCollect { get; }
        public ModSetting<bool> OldCityLinks { get; }
        public ModSetting<bool> EmptyOldCity { get; }
        public ModSetting<bool> EventDispatch { get; }
        public ModSetting<bool> TextPrefix { get; }
        public ModSetting<bool> LocalClock { get; }
        public ModSetting<bool> BlueprintProperties { get; }
        public ModSetting<bool> ComponentLookup { get; }
        public ModSetting<bool> SpriteOutlines { get; }
        public ModSetting<bool> ModelNumbers { get; }
        public ModSetting<bool> HiddenParts { get; }

        public override ModSettingsContext ChangeableOn => ModSettingsContext.All;
        protected override string ModId => "LocalAI.LoadSpeed";
    }

    // No [Context] here: LoadSpeed.dll installs it.
    public sealed class SettingsConfigurator : Configurator
    {
        protected override void Configure() => Bind<LoadSpeedSettings>().AsSingleton();
    }
}
