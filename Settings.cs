using Bindito.Core;
using ModSettings.Core;
using Timberborn.Modding;
using Timberborn.SettingsSystem;
using UnityEngine;

namespace LoadSpeed
{
    // One switch per fix in Mod Settings. The fixes are installed when the game starts, before any save loads, so a
    // change applies from the next game start. StartMod reads the stored values straight from PlayerPrefs with the
    // key Mod Settings uses ("ModSetting." + ModId + "." + owner type + "." + property); a -loadSpeedNo... launch
    // flag still turns a fix off for one launch.
    public sealed class LoadSpeedSettings : ModSettingsOwner
    {
        private const string Restart = " Takes effect the next time the game starts. Results are identical either way.";

        public LoadSpeedSettings(ISettings settings, ModSettingsOwnerRegistry registry, ModRepository mods) : base(settings, registry, mods)
        {
            GraphCount = Box("Fast power-network counts", "Counts power-network nodes directly instead of walking them on every join.");
            GraphUnion = Box("Fast power-network joins", "Joins power networks by moving the smaller one into the larger.");
            PathChildIndex = Box("Indexed path model lookups", "Finds path model parts by name from an index.");
            TerrainBlockers = Box("Terrain-blocker event lookup", "Sends building events only to the terrain blockers next to the building.");
            PathTemplate = Box("Path variants start hidden", "Path tiles start with their unused model variants already hidden.");
            StageTemplate = Box("Construction stages start hidden", "Buildings start with their construction stages already hidden.");
            ColliderTemplate = Box("Hidden-model colliders start off", "Buildings start with the colliders of their hidden models already off.");
            LoadBar = new ModSetting<bool>(true, ModSettingDescriptor.Create("Better loading bar").SetTooltip("Replaces T3MP's loading bar with one that stays visible when the game is not focused and sits under the Loading text instead of over the tip. Takes effect the next time the game starts."));
            LazyToolPreview = Box("Building previews made on first use", "Each building's placement preview is made the first time you pick that building, not while the save loads.");
            FlatBannerIndex = Box("Fast Flat Banner checks", "While a save loads, Flat Banner's placement checks look only at the banner's own cell instead of every object in the world.");
            DecalEvent = Box("Fast Building Decal setup", "Building Decal's decals sign up for its reload event in a list instead of rebuilding the whole event each time.");
            TerrainColliders = Box("Fast TimberPhysics terrain colliders", "TimberPhysics' terrain colliders are spread over small holder objects under the same parent instead of piled on one.");
            TubeTrackerEvents = Box("One tube listener for all beavers", "Beavers' tube trackers share one listener for new and removed objects instead of each hearing about every object.");
            ButtressEvents = Box("Japanese Buttress: nearby events only", "Japanese Buttress pieces hear only about blocks next to them instead of every block placed.");
            MergeableDefer = Box("Bobingabout merged models once", "Bobingabout's fences and walls pick their joined model once after a load instead of again for every neighbour placed.");
            BuildingModelDefer = Box("Building models set once after load", "Buildings pick finished, unfinished or uncovered models once after a load instead of again for every neighbour placed.");
            DynamicModelNames = Box("Bobingabout colour variants: names read once", "Bobingabout's colour and style variants read each part's name once while a building is set up.");
            YielderRangeIndex = Box("Farms and gatherers: nearby objects only", "Farms, gatherers and scavengers hear only about new plants and ruins inside their range instead of every object.");
            LazyPlantingPreviews = Box("Planting previews built when first shown", "Planting spot previews are built when planting mode first shows them instead of all at load.");
            DirectSaveJson = Box("Saves skip a second copy of the world", "Saving writes the game's collected world straight to the file, without first copying it into a second JSON tree. Same bytes.");
            TypeCache = Box("Faster mod checks at start", "Load Speed looks up the other mods it works with by exact name, once, instead of searching every loaded type when a mod is not installed. About 1 s less at game start.");
            ModelTagStrip = Box("Lighter model copies", "Placed objects no longer carry the model-name tag that only the game's model optimizer reads, once per model part (1.8 million on a large save). Less memory, faster loading. Same models.");
            SlimVariants = Box("Joined shapes made when needed", "Bobingabout-style levees, walls and covers only create the joined shape they show, not every hidden one. Less memory, faster loading on saves with many of them.");
            AsyncSave = Box("Saves written in the background", "Saving from the save box or a queued autosave only pauses the game to collect the world; writing, compressing and storing the file happen in the background. Same save contents.");
            MoreModLogsClock = Box("More Mod Logs: cheap clock", "More Mod Logs times calls with a clock that skips the time-zone lookup; the logged times are the same.");
            T3mpWrapperCache = Box("T3MP: event wrappers built once", "T3MP's fast event wrappers are made once per event type instead of by reflection for every subscription.");
            NaturalTemplate = Box("Plant growth models start hidden", "Trees and crops start with their growth-stage models already hidden.");
        }

        private static ModSetting<bool> Box(string name, string tooltip) =>
            new ModSetting<bool>(true, ModSettingDescriptor.Create(name).SetTooltip(tooltip + Restart));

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
        public ModSetting<bool> ModelTagStrip { get; }
        public ModSetting<bool> SlimVariants { get; }
        public ModSetting<bool> TypeCache { get; }
        public ModSetting<bool> MoreModLogsClock { get; }
        public ModSetting<bool> T3mpWrapperCache { get; }
        public ModSetting<bool> DecalEvent { get; }

        public override ModSettingsContext ChangeableOn => ModSettingsContext.All;
        protected override string ModId => "LocalAI.LoadSpeed";

        // Stored value at game start; default on, like the switches.
        internal static bool Stored(string property) =>
            PlayerPrefs.GetInt("ModSetting.LocalAI.LoadSpeed." + nameof(LoadSpeedSettings) + "." + property, 1) == 1;
    }

    [Context("MainMenu")]
    public sealed class LoadSpeedMenuConfigurator : Configurator
    {
        protected override void Configure() => Bind<LoadSpeedSettings>().AsSingleton();
    }

    [Context("Game")]
    public sealed class LoadSpeedGameConfigurator : Configurator
    {
        protected override void Configure() => Bind<LoadSpeedSettings>().AsSingleton();
    }
}
