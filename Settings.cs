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
            LazyPathModels = Box("Path and tube models made when shown", "Each path tile and tubeway keeps the models it does not show empty, and fills one when the game shows it. Less memory, faster loading. Needs \"Path variants start hidden\" for the best effect.");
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
            MeshCopies = Box("Leftover model copies removed", "Preparing a building's model makes up to three working copies of it. They are removed once the model is ready instead of staying in memory.");
            ModelFiles = Box("Model files read when needed", "Mods' model files are read again from disk when a model is made instead of staying in memory for the whole session. Less memory.");
            PreviewMap = Box("Placement preview map made when needed", "The second copy of the map that placement previews use is made when you first preview a building, not at load. Less memory.");
            TrimMap = Box("Map without empty upper layers", "The game's block map leaves out the height layers above your highest building and grows when you build higher. Less memory.");
            TrackSigns = Box("Train track signs made when needed", "One-way train tracks without a signal do not carry hidden signal posts. They are made when you set a direction or signal. Less memory.");
            SlimVariants = Box("Joined shapes made when needed", "Bobingabout-style levees, walls and covers only create the joined shape they show, not every hidden one. Less memory, faster loading on saves with many of them.");
            ViewFill = Box("Joined shapes made when first seen", "After a load, Bobingabout-style levees, walls and covers get their shape when that part of the map first comes into view. Less memory, faster loading. Needs \"Joined shapes made when needed\".");
            ShapeRoots = Box("Hidden shape holders left out", "Joined levees, walls and covers do not keep an empty object for each shape they could have. It is made when the shape is needed. Less memory. Needs \"Joined shapes made when needed\".");
            LazyUnfinished = Box("Construction models made when needed", "A finished building no longer carries its hidden construction stages; they are created if the building ever shows them. Less memory, faster loading.");
            LazyStatusIcons = Box("Status icons made when needed", "A building's floating status icon is created the first time it has something to show, not for every building at load. Less memory.");
            NavMeshLists = Box("Smaller navigation lists", "Each building keeps its path links once instead of twice; the second list is made when the building is removed. Less memory. With T3MP this only applies when another mod has already switched off T3MP's own navigation shortcut. Same paths.");
            NavMeshPack = Box("Packed navigation links", "The path links each building keeps are stored in about a quarter of the space and unpacked when the game or another mod reads them. Needs \"Smaller navigation lists\".");
            NavShare = Box("Path data shared", "The game keeps three copies of its path network. Parts that are the same in all three are kept once until something changes. Less memory.");
            BlueprintText = Box("Blueprint text kept compressed", "The text of all building and item definitions is kept compressed after loading and unpacked when something asks for it. Less memory.");
            AsyncSave = Box("Saves written in the background", "Saving from the save box or a queued autosave only pauses the game to collect the world; writing, compressing and storing the file happen in the background. Same save contents.");
            MoreModLogsClock = Box("More Mod Logs: cheap clock", "More Mod Logs times calls with a clock that skips the time-zone lookup; the logged times are the same.");
            T3mpWrapperCache = Box("T3MP: event wrappers built once", "T3MP's fast event wrappers are made once per event type instead of by reflection for every subscription.");
            NaturalTemplate = Box("Plant growth models start hidden", "Trees and crops start with their growth-stage models already hidden.");
            HeapGiveBack = Box("Give empty memory back to Windows", "After loading, memory the game reserved but no longer uses is returned to Windows once. Loading may take a few seconds longer. Less memory.");
            UnityGiveBack = Box("Give Unity's empty memory back to Windows", "After loading, empty space in Unity's own memory is returned to Windows once, after the other background work of the load is done. Loading may take a few seconds longer. Less memory.");
            TextureCopies = Box("Textures of mods kept once", "Pictures from mod files are kept on the graphics card only. The copy in normal memory is read again from the file when something needs it. Less memory.");
            FinalMeshes = Box("Finished models kept once", "Finished building models are kept on the graphics card only. When a mod needs to read one, it is read back from there. Less memory.");
            EarlyMeshes = Box("Spare model copies freed during the load", "The spare copies of finished building models are freed during the load instead of after it, so the load needs less memory at its peak. Needs the option above.");
            EarlyTextures = Box("Spare mod picture copies freed during the load", "The spare copies of mod pictures are freed while the load runs instead of after it, so the load needs less memory at its peak. Needs \"Textures of mods kept once\".");
            EarlyGiveBack = Box("Freed space given back to Windows during the load", "Memory freed by the spare copies above is given back to Windows while the load runs instead of after it, so the load needs less memory at its peak. Needs \"Give Unity's empty memory back to Windows\" and one of the spare copy options above.");
            BundleTextures = Box("Bundle textures kept once", "Compressed pictures from asset bundles are kept in a temporary file on disk and read back when something needs them. Less memory.");
            BundleModels = Box("Bundle models kept once", "Compressed model data from asset bundles is kept in a temporary file on disk and read back when something needs it. Less memory.");
            TrackMarkers = Box("Train track markers made when shown", "The markers of train track sections are made the first time the section overlay is shown. Less memory.");
            OutlandLists = Box("TimberShine landscape data freed", "The working data TimberShine used to build the landscape is freed once the landscape stands. Less memory.");
            // Off by default until it passes an FPS test; -loadSpeedTrimAfterLoad turns it on for a test.
            TrimAfterLoad = new ModSetting<bool>(false, ModSettingDescriptor.Create("Working set trimmed once after load").SetTooltip("Once after loading, Windows takes the pages the game is not using out of its working set. This does not free memory: the game's private memory stays the same, and unused pages may be written to the page file, so using them again later takes some time. Less working set only." + Restart));
            FreeOldCity = Box("Previous world freed on reload", "On a reload, the UI of the previous world is released before the new world loads, so the old world can be freed. Skipped when the pathfinding mod's own drain is on.");
            OldCityLists = Box("Previous city dropped from other mods' lists", "Any mod: on a reload, objects of the previous city that a mod's own lists still hold are removed, so the previous city can be freed. Less memory after a reload.");
            OldCityDeep = Box("Previous city dropped from inside other mods", "Any mod: also looks inside other mods' own objects, value lists and event handlers for the previous city on a reload. Less memory after a reload.");
            OldCityStatics = Box("Previous city released from other mods' direct links", "Any mod: clears the links other mods keep to parts of the previous city on a reload. Needs the option above.");
            LoadCollections = Box("Fewer memory clean-ups while loading", "Memory clean-ups stop the whole game for seconds each time. While a save loads they run only after 1 GB of new memory, or sooner when the PC is low on memory.");
            StrictCollections = Box("No hidden memory clean-ups while loading", "The game starts some memory clean-ups even when they are paused. This holds those back too while a save loads. Needs the box above.");
            ReloadCollect = Box("Previous city's memory reused on reload", "When you load a save from inside a city, the memory of the old city is cleaned up before the new one loads, so the game needs less memory. The clean-up can take a few seconds. Needs \"Previous city dropped from other mods' lists\".");
            OldCityLinks = Box("Previous city taken apart on reload", "When you load a save from inside a city, the links between the old city's removed parts are cut, so one leftover link can't keep the whole old city in memory. Needs the option above.");
            // Off by default: an experiment; -loadSpeedEmptyOldCity turns it on for a test.
            EmptyOldCity = new ModSetting<bool>(false, ModSettingDescriptor.Create("Previous world emptied on reload").SetTooltip("On a reload, if the previous world is still alive, its game services are emptied so that only small shells remain. Experimental. Less memory." + Restart));
            EventDispatch = Box("Any mod: faster event announcements", "When something happens in the city, the game tells every building and mod that asked to know. The list of who to tell is kept ready. Same listeners, same order.");
            TextPrefix = Box("Any mod: faster file name checks", "Checks whether a plain name starts with another are done letter by letter instead of with language rules. Same answers.");
            LocalClock = Box("Any mod: cheap clock", "The local time is worked out without looking up the time zone on every call. Same time.");
            BlueprintProperties = Box("Any mod: blueprint fields remembered", "The fields of each kind of blueprint are looked up once instead of for every blueprint.");
            ComponentLookup = Box("Any mod: faster part lookup", "Finding a part of a building or beaver compares part types directly. Same parts.");
            SpriteOutlines = Box("Any mod: simple picture outlines", "Pictures that mods make while loading get a rectangle instead of a traced outline. They look the same.");
            ModelNumbers = Box("Any building: model numbers read directly", "The numbers in model files are read in one step. Same numbers.");
            HiddenParts = Box("Any building: hidden parts made when shown", "Parts that start hidden are left out of each copy of a building and added the moment something shows them. Less memory and shorter loads.");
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
        public ModSetting<bool> MeshCopies { get; }
        public ModSetting<bool> ModelFiles { get; }
        public ModSetting<bool> PreviewMap { get; }
        public ModSetting<bool> TrimMap { get; }
        public ModSetting<bool> TrackSigns { get; }
        public ModSetting<bool> ViewFill { get; }
        public ModSetting<bool> ShapeRoots { get; }
        public ModSetting<bool> LazyUnfinished { get; }
        public ModSetting<bool> LazyStatusIcons { get; }
        public ModSetting<bool> NavMeshLists { get; }
        public ModSetting<bool> NavMeshPack { get; }
        public ModSetting<bool> NavShare { get; }
        public ModSetting<bool> BlueprintText { get; }
        public ModSetting<bool> SlimVariants { get; }
        public ModSetting<bool> TypeCache { get; }
        public ModSetting<bool> MoreModLogsClock { get; }
        public ModSetting<bool> T3mpWrapperCache { get; }
        public ModSetting<bool> DecalEvent { get; }
        public ModSetting<bool> HeapGiveBack { get; }
        public ModSetting<bool> UnityGiveBack { get; }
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

        // Stored value at game start; default on, like the switches.
        internal static bool Stored(string property) =>
            PlayerPrefs.GetInt("ModSetting.LocalAI.LoadSpeed." + nameof(LoadSpeedSettings) + "." + property, 1) == 1;

        // Stored value for a switch that is off by default: false when nothing is saved.
        internal static bool StoredOff(string property) =>
            PlayerPrefs.GetInt("ModSetting.LocalAI.LoadSpeed." + nameof(LoadSpeedSettings) + "." + property, 0) == 1;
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
