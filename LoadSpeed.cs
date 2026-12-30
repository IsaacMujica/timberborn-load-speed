using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Timberborn.MechanicalSystem;
using Timberborn.ModManagerScene;
using Timberborn.SingletonSystem;
using Timberborn.BaseComponentSystem;
using UnityEngine;

namespace LoadSpeed
{
    // Each MechanicalGraph.AddNode calls MechanicalGraphRegistry.AddGraph, which runs
    // graph.Nodes.Count() == 1. Nodes is HashSet.Select(identity), so Count() walks the whole set. Joining two
    // networks moves every node into a new graph one by one, so building an n-node network on load costs O(n^3).
    // The sampled profile of a 1,557-beaver test save put ~62 s of a 190 s load under MechanicalNode.OnEnterFinishedState.
    // This prefix answers the same "is this a one-node graph?" question with HashSet.Count (O(1)) and lets the
    // original body run only in that case, so registry contents and events are unchanged.
    public sealed class LoadSpeedStarter : IModStarter
    {
        public void StartMod(IModEnvironment environment)
        {
            var harmony = new Harmony("LocalAI.LoadSpeed");
            var args = Environment.GetCommandLineArgs();
            OptionalSettings.ModPath = environment.ModPath;
            Debug.Log("[LoadSpeed] Mod Settings " + (OptionalSettings.Available ? "is on: using your settings" : "is off: every setting at its default"));
            // Each fix installs on its own; one that cannot resolve its game members stays stock and logs why.
            // A fix runs when its Mod Settings switch is on (default) and no -loadSpeedNo... flag turns it off.
            Types.Enabled = Switches.Stored("TypeCache") && !args.Contains("-loadSpeedNoTypeCache");
            Types.Verify = args.Contains("-loadSpeedVerify");
            Install("type lookups remembered (enabled=" + Types.Enabled + ")", null, () => { }); // nothing to patch: Types reads the switch itself
            GraphCountPatch.Enabled = Switches.Stored("GraphCount") && !args.Contains("-loadSpeedNoGraphCount");
            PathChildIndex.Verify = args.Contains("-loadSpeedVerify");
            TerrainBlockers.Verify = PathChildIndex.Verify;
            LazyToolPreviews.Verify = PathChildIndex.Verify && !args.Contains("-loadSpeedVerifyNoToolPreviews"); // building every preview ran out of memory on a very large test save
            FlatBannerIndex.Verify = PathChildIndex.Verify || args.Contains("-loadSpeedVerifyFlatBanner");
            TerrainColliderChunks.Enabled = Switches.Stored("TerrainColliders") && !args.Contains("-loadSpeedNoTerrainColliders");
            DecalEventList.Enabled = Switches.Stored("DecalEvent") && !args.Contains("-loadSpeedNoDecalEvent");
            MergeableDefer.Buildings = Switches.Stored("BuildingModelDefer") && !args.Contains("-loadSpeedNoBuildingModelDefer");
            DynamicModelNames.Enabled = Switches.Stored("DynamicModelNames") && !args.Contains("-loadSpeedNoDynamicModelNames");
            YielderRangeIndex.Enabled = Switches.Stored("YielderRangeIndex") && !args.Contains("-loadSpeedNoYielderRangeIndex");
            YielderRangeIndex.Verify = args.Contains("-loadSpeedVerify");
            LazyPlantingPreviews.Enabled = Switches.Stored("LazyPlantingPreviews") && !args.Contains("-loadSpeedNoLazyPlantingPreviews");
            LazyPlantingPreviews.Verify = args.Contains("-loadSpeedVerify");
            DirectSaveJson.Enabled = Switches.Stored("DirectSaveJson") && !args.Contains("-loadSpeedNoDirectSaveJson");
            DirectSaveJson.Verify = args.Contains("-loadSpeedVerify");
            DirectSaveJson.Bench = args.Contains("-loadSpeedSaveBench");
            AsyncSave.Enabled = Switches.Stored("AsyncSave") && !args.Contains("-loadSpeedNoAsyncSave");
            LeanSave.Enabled = Switches.Stored("LeanSave") && !args.Contains("-loadSpeedNoLeanSave");
            AsyncSave.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedSaveBench");
            MoreModLogsClock.Enabled = Switches.Stored("MoreModLogsClock") && !args.Contains("-loadSpeedNoMoreModLogsClock");
            // 0.17.0: fixes that work for every mod, each on its own switch.
            EventDispatch.Enabled = Switches.Stored("EventDispatch") && !args.Contains("-loadSpeedNoEventDispatch");
            EventDispatch.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyGeneral");
            TextPrefix.Enabled = Switches.Stored("TextPrefix") && !args.Contains("-loadSpeedNoTextPrefix");
            TextPrefix.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyGeneral");
            LocalClock.Enabled = Switches.Stored("LocalClock") && !args.Contains("-loadSpeedNoLocalClock");
            LocalClock.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyGeneral");
            BlueprintProperties.Enabled = Switches.Stored("BlueprintProperties") && !args.Contains("-loadSpeedNoBlueprintProperties");
            BlueprintProperties.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyGeneral");
            ComponentLookup.Enabled = Switches.Stored("ComponentLookup") && !args.Contains("-loadSpeedNoComponentLookup");
            SpriteOutlines.Enabled = Switches.Stored("SpriteOutlines") && !args.Contains("-loadSpeedNoSpriteOutlines");
            ModelNumbers.Enabled = Switches.Stored("ModelNumbers") && !args.Contains("-loadSpeedNoModelNumbers");
            T3mpWrapperCache.Enabled = Switches.Stored("T3mpWrapperCache") && !args.Contains("-loadSpeedNoT3mpWrapperCache");
            OrdinalAssetPaths.Enabled = args.Contains("-loadSpeedOrdinalAssetPaths"); // 2026-12-21 17:11: patching the closed iterator broke the shared generic code (InvalidCastException in AssetLoader, 0/7); off until redone
            OrdinalAssetPaths.Verify = args.Contains("-loadSpeedVerify");
            MergeableDefer.Enabled = Switches.Stored("MergeableDefer") && !args.Contains("-loadSpeedNoMergeableDefer");
            SelfCheck.On = args.Contains("-loadSpeedSelfCheck"); // lines for the scripted in-game checks
            XRayShadows.Allowed = !args.Contains("-loadSpeedNoXRayShadows");
            ButtressEvents.Enabled = Switches.Stored("ButtressEvents") && !args.Contains("-loadSpeedNoButtressEvents");
            TubeTrackerEvents.Enabled = Switches.Stored("TubeTrackerEvents") && !args.Contains("-loadSpeedNoTubeTrackerEvents");
            TubeTrackerEvents.DeferInLoad = !args.Contains("-loadSpeedNoTubeLoadDefer");
            TubeTrackerEvents.Verify = args.Contains("-loadSpeedVerify");
            EventCensus.Enabled = args.Contains("-loadSpeedEventCensus");
            TrackSigns.Enabled = Switches.Stored("TrackSigns") && !args.Contains("-loadSpeedNoTrackSigns");
            SlimVariants.Enabled = Switches.Stored("SlimVariants") && !args.Contains("-loadSpeedNoSlimVariants");
            SlimVariants.Unfinished = Switches.Stored("LazyUnfinished") && !args.Contains("-loadSpeedNoLazyUnfinished");
            SlimVariants.Moving = Switches.Stored("MovingUnfinished") && !args.Contains("-loadSpeedNoMovingUnfinished");
            SlimVariants.FirstShape = SlimVariants.Enabled && !args.Contains("-loadSpeedNoSlimFirstShape");
            SlimVariants.ShapeRoots = Switches.Stored("ShapeRoots") && !args.Contains("-loadSpeedNoShapeRoots");
            SlimVariants.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifySlimVariants");
            SlimVariants.HiddenParts = Switches.Stored("HiddenParts") && !args.Contains("-loadSpeedNoHiddenParts");
            ViewFill.Enabled = SlimVariants.Enabled && Switches.Stored("ViewFill") && !args.Contains("-loadSpeedNoViewFill");
            LazyStatusIcons.Enabled = Switches.Stored("LazyStatusIcons") && !args.Contains("-loadSpeedNoLazyStatusIcons");
            NavMeshLists.Enabled = Switches.Stored("NavMeshLists") && !args.Contains("-loadSpeedNoNavMeshLists");
            NavMeshLists.Pack = Switches.Stored("NavMeshPack") && !args.Contains("-loadSpeedNoNavMeshPack");
            NavMeshLists.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyNavMeshLists");
            NavShare.Enabled = Switches.Stored("NavShare") && !args.Contains("-loadSpeedNoNavShare");
            NavShare.Verify = args.Contains("-loadSpeedVerifyNavShare");
            BlueprintText.Enabled = Switches.Stored("BlueprintText") && !args.Contains("-loadSpeedNoBlueprintText");
            HeapGiveBack.Enabled = Switches.Stored("HeapGiveBack") && !args.Contains("-loadSpeedNoHeapGiveBack");
            UnityGiveBack.Enabled = Switches.Stored("UnityGiveBack") && !args.Contains("-loadSpeedNoUnityGiveBack");
            CleanBeforeShow.Enabled = Switches.Stored("CleanBeforeShow") && !args.Contains("-loadSpeedNoCleanBeforeShow");
            TextureCopies.Enabled = Switches.Stored("TextureCopies") && !args.Contains("-loadSpeedNoTextureCopies");
            FinalMeshes.Enabled = Switches.Stored("FinalMeshes") && !args.Contains("-loadSpeedNoFinalMeshes");
            FinalMeshes.Early = Switches.Stored("EarlyMeshes") && !args.Contains("-loadSpeedNoEarlyMeshes");
            TextureCopies.Early = Switches.Stored("EarlyTextures") && !args.Contains("-loadSpeedNoEarlyTextures");
            UnityGiveBack.DuringLoad = Switches.Stored("EarlyGiveBack") && !args.Contains("-loadSpeedNoEarlyGiveBack");
            BundleTextures.Enabled = Switches.Stored("BundleTextures") && !args.Contains("-loadSpeedNoBundleTextures");
            BundleModels.Enabled = Switches.Stored("BundleModels") && !args.Contains("-loadSpeedNoBundleModels");
            TrackMarkers.Enabled = Switches.Stored("TrackMarkers") && !args.Contains("-loadSpeedNoTrackMarkers");
            OutlandLists.Enabled = Switches.Stored("OutlandLists") && !args.Contains("-loadSpeedNoOutlandLists");
            TrimAfterLoad.Enabled = (args.Contains("-loadSpeedTrimAfterLoad") || Switches.StoredOff("TrimAfterLoad")) && !args.Contains("-loadSpeedNoTrimAfterLoad");
            FreeOldCity.Enabled = Switches.Stored("FreeOldCity") && !args.Contains("-loadSpeedNoFreeOldCity");
            OldCityLists.Enabled = Switches.Stored("OldCityLists") && !args.Contains("-loadSpeedNoOldCityLists");
            LoadCollections.Enabled = Switches.Stored("LoadCollections") && !args.Contains("-loadSpeedNoLoadCollections");
            LoadCollections.ToTheEnd = Switches.Stored("CollectionsToTheEnd") && !args.Contains("-loadSpeedNoCollectionsToTheEnd");
            LoadCollections.Strict = Switches.Stored("StrictCollections") && !args.Contains("-loadSpeedNoStrictCollections");
            ReloadCollect.Enabled = Switches.Stored("ReloadCollect") && !args.Contains("-loadSpeedNoReloadCollect");
            OldCityLinks.Enabled = Switches.Stored("OldCityLinks") && ReloadCollect.Enabled && !args.Contains("-loadSpeedNoOldCityLinks");
            foreach (var arg in args) if (arg.StartsWith("-loadSpeedRoomyMB=", StringComparison.Ordinal) && long.TryParse(arg.Substring(18), out var roomy)) LoadCollections.RoomyLimitMB = roomy;
            foreach (var arg in args) if (arg.StartsWith("-loadSpeedLowMB=", StringComparison.Ordinal) && long.TryParse(arg.Substring(16), out var low)) LoadCollections.LowMemoryLimit = low << 20;
            foreach (var arg in args) if (arg.StartsWith("-loadSpeedPretendRoomMB=", StringComparison.Ordinal) && long.TryParse(arg.Substring(24), out var room)) LoadCollections.PretendRoomMB = room;
            SpareMemory.Enabled = Switches.Stored("SpareMemory") && !args.Contains("-loadSpeedNoSpareMemory");
            OldCityLists.Deep = Switches.Stored("OldCityDeep") && !args.Contains("-loadSpeedNoOldCityDeep");
            OldCityLists.Statics = Switches.Stored("OldCityStatics") && !args.Contains("-loadSpeedNoOldCityStatics");
            EmptyOldCity.OnFile = args.Contains("-loadSpeedEmptyOldCityOnFile");
            EmptyOldCity.Enabled = (args.Contains("-loadSpeedEmptyOldCity") || EmptyOldCity.OnFile || Switches.StoredOff("EmptyOldCity")) && !args.Contains("-loadSpeedNoEmptyOldCity");
            ModelTagStrip.Enabled = Switches.Stored("ModelTagStrip") && !args.Contains("-loadSpeedNoModelTagStrip");
            MeshCopies.Enabled = Switches.Stored("MeshCopies") && !args.Contains("-loadSpeedNoMeshCopies");
            ModelFiles.Enabled = Switches.Stored("ModelFiles") && !args.Contains("-loadSpeedNoModelFiles"); ModelFiles.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyModelFiles");
            ReadAhead.Enabled = Switches.Stored("ReadAhead") && !args.Contains("-loadSpeedNoReadAhead");
            MapArrays.Preview = Switches.Stored("PreviewMap") && !args.Contains("-loadSpeedNoPreviewMap");
            MapArrays.Trim = Switches.Stored("TrimMap") && !args.Contains("-loadSpeedNoTrimMap");
            MapArrays.Verify = args.Contains("-loadSpeedVerify") || args.Contains("-loadSpeedVerifyMapArrays");
            FlatBannerIndex.Enabled = Switches.Stored("FlatBannerIndex") && !args.Contains("-loadSpeedNoFlatBannerIndex");
            TerrainBlockers.Enabled = Switches.Stored("TerrainBlockers") && !args.Contains("-loadSpeedNoTerrainBlockers");
            PathTemplates.Enabled = Switches.Stored("PathTemplate") && !args.Contains("-loadSpeedNoPathTemplate");
            Install("path variants hidden in templates (enabled=" + PathTemplates.Enabled + ")", null, () => PathTemplates.Install(harmony));
            LazyPathModels.Enabled = Switches.Stored("LazyPathModels") && !args.Contains("-loadSpeedNoLazyPathModels");
            Install("path and tube models made when shown (enabled=" + LazyPathModels.Enabled + ")", null, () => LazyPathModels.Install(harmony));
            NaturalTemplates.Enabled = Switches.Stored("NaturalTemplate") && !args.Contains("-loadSpeedNoNaturalTemplate");
            Install("plant lifecycle models hidden in templates (enabled=" + NaturalTemplates.Enabled + ")", null, () => NaturalTemplates.Install(harmony));
            ColliderTemplates.Enabled = Switches.Stored("ColliderTemplate") && !args.Contains("-loadSpeedNoColliderTemplate");
            Install("hidden-model colliders disabled in templates (enabled=" + ColliderTemplates.Enabled + ")", null, () => ColliderTemplates.Install(harmony));
            StageTemplates.Enabled = Switches.Stored("StageTemplate") && !args.Contains("-loadSpeedNoStageTemplate");
            Install("construction stages hidden in templates (enabled=" + StageTemplates.Enabled + ")", null, () => StageTemplates.Install(harmony));
            LazyToolPreviews.Enabled = Switches.Stored("LazyToolPreview") && !args.Contains("-loadSpeedNoLazyToolPreview");
            Install("ordinal path test in mod asset providers (enabled=" + OrdinalAssetPaths.Enabled + ")", null, () => OrdinalAssetPaths.Install(harmony));
            Install("building-tool previews made on first use (enabled=" + LazyToolPreviews.Enabled + ")", null, () => LazyToolPreviews.Install(harmony));
            LoadBar.Enabled = Switches.Stored("LoadBar") && !args.Contains("-loadSpeedNoLoadBar");
            // Installed early: the component index is made while the first save loads, before the scene-loaded block runs.
            Install("component type index with reference comparison (enabled=" + ComponentLookup.Enabled + ")", null, () => { if (ComponentLookup.Enabled) ComponentLookup.Install(harmony); });
            // T3MP starts after this mod, so its loading bar is replaced once the first scene (main menu) has loaded.
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> once = null;
            once = (_, __) =>
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= once;
                // Other mods' types exist once every mod has started, which is true by the first scene.
                Install("event listeners cached per event type (enabled=" + EventDispatch.Enabled + ")", null, () => { if (EventDispatch.Enabled) EventDispatch.Install(harmony); });
                Install("Text StartsWith checks answered without culture lookup for plain text (enabled=" + TextPrefix.Enabled + ")", null, () => { if (TextPrefix.Enabled) TextPrefix.Install(harmony); });
                Install("local clock read once per second (enabled=" + LocalClock.Enabled + ")", null, () => { if (LocalClock.Enabled) LocalClock.Install(harmony); });
                Install("blueprint serialized property lists kept (enabled=" + BlueprintProperties.Enabled + ")", null, () => { if (BlueprintProperties.Enabled) BlueprintProperties.Install(harmony); });
                Install("pictures made by mods get a simple rectangle instead of a traced outline (enabled=" + SpriteOutlines.Enabled + ")", null, () => { if (SpriteOutlines.Enabled) SpriteOutlines.Install(harmony); });
                Install("model numbers read directly (enabled=" + ModelNumbers.Enabled + ")", null, () => { if (ModelNumbers.Enabled) ModelNumbers.Install(harmony); });
                Install("Bobingabout dynamic model child names read once per model (enabled=" + DynamicModelNames.Enabled + ")", null, () => DynamicModelNames.Install(harmony));
                Install("farms and gatherers told only about objects in their range (enabled=" + YielderRangeIndex.Enabled + ")", null, () => YielderRangeIndex.Install(harmony));
                Install("planting previews built when first shown (enabled=" + LazyPlantingPreviews.Enabled + ")", null, () => LazyPlantingPreviews.Install(harmony));
                Install("saves written as JSON without a second copy of the world (enabled=" + DirectSaveJson.Enabled + ")", null, () => DirectSaveJson.Install(harmony));
                Install("queued saves written and compressed in the background (enabled=" + AsyncSave.Enabled + ")", null, () => { AsyncSave.Install(harmony); if (DirectSaveJson.Bench) AsyncSave.InstallCheck(harmony); });
                Install("background saves with less throwaway data (enabled=" + LeanSave.Enabled + ")", null, () => LeanSave.Install(harmony));
                Install("More Mod Logs timing clock without time-zone lookups (enabled=" + MoreModLogsClock.Enabled + ")", null, () => MoreModLogsClock.Install(harmony));
                Install("T3MP event wrappers built once per event type (enabled=" + T3mpWrapperCache.Enabled + ")", null, () => T3mpWrapperCache.Install(harmony));
                Install("TimberPhysics terrain colliders in chunks of 128 (enabled=" + TerrainColliderChunks.Enabled + ")", null, () => TerrainColliderChunks.Install(harmony));
                Install("Building Decal reload handlers kept in a list (enabled=" + DecalEventList.Enabled + ")", null, () => DecalEventList.Install(harmony));
                Install("Bobingabout mergeable models (enabled=" + MergeableDefer.Enabled + ") and building model visibility (enabled=" + MergeableDefer.Buildings + ") set once after load", null, () => MergeableDefer.Install(harmony));
                Install("Japanese Buttress events only for nearby buttresses (enabled=" + ButtressEvents.Enabled + ")", null, () => ButtressEvents.Install(harmony));
                Install("X-Ray mod: the ground keeps its shadows (enabled=" + XRayShadows.Enabled + ")", null, () => XRayShadows.Install(harmony));
                Install("event subscriber census (enabled=" + EventCensus.Enabled + ")", null, () => EventCensus.Install(harmony));
                Install("hidden shape variants left out of templates (enabled=" + SlimVariants.Enabled + "), hidden parts of any building (enabled=" + SlimVariants.HiddenParts + "), empty shape holders left out (enabled=" + SlimVariants.ShapeRoots + ") and construction models made when shown (enabled=" + SlimVariants.Unfinished + "), also with moving parts (enabled=" + (SlimVariants.Unfinished && SlimVariants.Moving) + ")", null, () => SlimVariants.Install(harmony));
                Install("train track signs made when used (enabled=" + TrackSigns.Enabled + ")", null, () => TrackSigns.Install(harmony));
                Install("joined shapes made when first in view (enabled=" + ViewFill.Enabled + ")", null, () => ViewFill.Install(harmony));
                Install("status icons made when first shown (enabled=" + LazyStatusIcons.Enabled + ")", null, () => LazyStatusIcons.Install(harmony));
                Install("navigation change lists kept once per building (enabled=" + NavMeshLists.Enabled + ") and packed (enabled=" + (NavMeshLists.Enabled && NavMeshLists.Pack) + ")", null, () => NavMeshLists.Install(harmony));
                Install("model name tags dropped from optimized prefabs (enabled=" + ModelTagStrip.Enabled + ")", null, () => ModelTagStrip.Install(harmony));
                Install("one tube listener for all beavers' tube trackers (enabled=" + TubeTrackerEvents.Enabled + ")", null, () => TubeTrackerEvents.Install(harmony));
                Install("Flat Banner checks over a cell index during batch load (enabled=" + FlatBannerIndex.Enabled + ")", null, () => FlatBannerIndex.Install(harmony));
                Install("loading bar under the loading label, visible without focus (enabled=" + LoadBar.Enabled + ")", null, () => LoadBar.Install(harmony));
                Install("train track markers made when shown (enabled=" + TrackMarkers.Enabled + ")", null, () => TrackMarkers.Install(harmony));
                Install("TimberShine landscape data freed once the landscape stands (enabled=" + OutlandLists.Enabled + ")", null, () => OutlandLists.Install(harmony));
                Install("TimberShine landscape meshes freed after load (enabled=" + FinalMeshes.Enabled + ")", null, () => FinalMeshes.InstallLandscape(harmony));
            };
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += once;
            Install("terrain-blocker event lookup (enabled=" + TerrainBlockers.Enabled + ")", null, () => TerrainBlockers.Install(harmony));
            Install("leftover model meshes removed after import (enabled=" + MeshCopies.Enabled + ")", null, () => MeshCopies.Install(harmony));
            Install("model files read when needed (enabled=" + ModelFiles.Enabled + ")", null, () => ModelFiles.Install(harmony));
            Install("mod files opened ahead on background threads (enabled=" + ReadAhead.Enabled + ")", null, () => { }); // nothing to patch: Settings starts it
            Install("placement preview map made at the first preview (enabled=" + MapArrays.Preview + ")", null, () => MapArrays.InstallPreview(harmony));
            Install("map block array without its empty upper layers (enabled=" + MapArrays.Trim + ")", null, () => MapArrays.InstallTrim(harmony));
            Install("path data of the three navigation copies shared after load (enabled=" + NavShare.Enabled + ")", null, () => NavShare.Install(harmony));
            Install("blueprint text packed after load and unpacked on read (enabled=" + BlueprintText.Enabled + ")", null, () => BlueprintText.Install(harmony));
            Install("spare memory used for faster loading on a PC with much memory (enabled=" + SpareMemory.Enabled + ")", null, SpareMemory.Install);
            Install("empty heap memory given back to Windows once after load (enabled=" + HeapGiveBack.Enabled + ")", null, () => HeapGiveBack.Install(harmony));
            Install("mod picture copies freed after load and read again when needed (enabled=" + TextureCopies.Enabled + ")", null, () => TextureCopies.Install(harmony));
            Install("CPU copies of finished models freed after load and read from the graphics card when needed early=" + FinalMeshes.Early + " (enabled=" + FinalMeshes.Enabled + ")", null, () => FinalMeshes.Install(harmony));
            Install("bundle textures freed after load and read back from a temporary file when needed (enabled=" + BundleTextures.Enabled + ")", null, () => BundleTextures.Install(harmony));
            Install("bundle models parked in a temporary file after load and read back when needed (enabled=" + BundleModels.Enabled + ")", null, () => BundleModels.Install(harmony));
            Install("empty Unity memory given back to Windows once after load (enabled=" + UnityGiveBack.Enabled + ")", null, () => UnityGiveBack.Install(harmony));
            Install("memory given back before the town is shown (enabled=" + CleanBeforeShow.Enabled + ")", null, () => CleanBeforeShow.Install(harmony));
            var earlyFree = TextureCopies.Early || FinalMeshes.Early || UnityGiveBack.DuringLoad;
            Install("spare copies freed while the save loads, and the memory given back then (enabled=" + earlyFree + ")", null, () => { if (earlyFree) EarlyFree.Install(harmony); });
            Install("working set trimmed once after load (enabled=" + TrimAfterLoad.Enabled + ")", null, () => TrimAfterLoad.Install(harmony));
            Install("previous world's UI drained at load start, load end and before the heap give-back (enabled=" + FreeOldCity.Enabled + ")", null, () => FreeOldCity.Install(harmony));
            Install("previous city's objects dropped from other mods' lists at load start deep=" + OldCityLists.Deep + " statics=" + OldCityLists.Statics + " (enabled=" + OldCityLists.Enabled + ")", null, () => OldCityLists.Install(harmony));
            Install("fewer memory clean-ups during a load (budgetMB=" + LoadCollections.BudgetMB + " strict=" + LoadCollections.Strict + ") (enabled=" + LoadCollections.Enabled + ")", null, () => LoadCollections.Install(harmony));
            Install("memory clean-ups held back until the last step of a load (enabled=" + (LoadCollections.Enabled && LoadCollections.ToTheEnd) + ")", null, () => { }); // part of LoadCollections.Install
            Install("previous city's memory collected before a reload starts (enabled=" + ReloadCollect.Enabled + ")", null, () => ReloadCollect.Install(harmony));
            Install("links between the previous city's parts cut before a reload starts (enabled=" + OldCityLinks.Enabled + ")", null, () => OldCityLinks.Install(harmony));
            Install("previous world's game services emptied after a reload when the world is still alive (enabled=" + EmptyOldCity.Enabled + ")", null, () => EmptyOldCity.Install(harmony));
            // Every static that points into a world is dropped when a scene unloads, so no reload keeps the old world alive.
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += _ => ClearSceneState();
            var check = new GameObject("LoadSpeed graph check");
            UnityEngine.Object.DontDestroyOnLoad(check);
            check.AddComponent<GraphCheck>();
            Install("O(1) node count in MechanicalGraphRegistry.AddGraph (enabled=" + GraphCountPatch.Enabled + ")", null, () =>
                harmony.Patch(AccessTools.Method(typeof(MechanicalGraphRegistry), nameof(MechanicalGraphRegistry.AddGraph)),
                    prefix: new HarmonyMethod(typeof(GraphCountPatch), nameof(GraphCountPatch.AddGraphPrefix))));
            Install("union-by-size in MechanicalGraphFactory.Join", args.Contains("-loadSpeedNoGraphUnion") ? "-loadSpeedNoGraphUnion" : !Switches.Stored("GraphUnion") ? "Mod Settings" : null, () =>
            {
                GraphUnion.Init();
                harmony.Patch(AccessTools.Method(Types.ByName("Timberborn.MechanicalSystem.MechanicalGraphFactory"), "Join"),
                    prefix: new HarmonyMethod(typeof(GraphUnion), nameof(GraphUnion.JoinPrefix)));
            });
            Install("child-name index in DynamicPathModel.InitializeModels", args.Contains("-loadSpeedNoPathChildIndex") ? "-loadSpeedNoPathChildIndex" : !Switches.Stored("PathChildIndex") ? "Mod Settings" : null, () =>
            {
                harmony.Patch(AccessTools.Method(Types.ByName("Timberborn.PathSystem.DynamicPathModel"), "InitializeModels"),
                    prefix: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.Begin)),
                    finalizer: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.End)));
                harmony.Patch(AccessTools.Method(typeof(Timberborn.Common.GameObjectExtensions), "FindChildRecursive"),
                    prefix: new HarmonyMethod(typeof(PathChildIndex), nameof(PathChildIndex.FindPrefix)));
            });
        }

        private static void ClearSceneState()
        {
            GraphCountPatch.Registry = null;
            GraphCheck.Reported = null;
            GraphUnion.ClearScene();
            PathChildIndex.ClearScene();
            TerrainBlockers.ClearScene();
            PathTemplates.ClearScene();
            StageTemplates.ClearScene();
            ColliderTemplates.ClearScene();
            NaturalTemplates.ClearScene();
            LazyToolPreviews.ClearScene();
            FlatBannerIndex.ClearScene();
            TerrainColliderChunks.ClearScene();
            TubeTrackerEvents.ClearScene();
            ModelTagStrip.ClearScene();
            MeshCopies.ClearScene();
            SlimVariants.ClearScene();
            TrackSigns.ClearScene();
            ViewFill.ClearScene();
            LazyStatusIcons.ClearScene();
            NavMeshLists.ClearScene();
            NavShare.ClearScene();
            BlueprintText.ClearScene();
            ButtressEvents.ClearScene();
            YielderRangeIndex.ClearScene();
            LazyPlantingPreviews.ClearScene();
            DirectSaveJson.ClearScene();
            AsyncSave.ClearScene();
            MergeableDefer.ClearScene();
            HeapGiveBack.ClearScene();
            UnityGiveBack.ClearScene();
            CleanBeforeShow.ClearScene();
            LazyPathModels.ClearScene();
            TextureCopies.ClearScene();
            FinalMeshes.ClearScene();
            BundleTextures.ClearScene();
            BundleModels.ClearScene();
            TextureReplicas.ClearScene();
            TrackMarkers.ClearScene();
            OutlandLists.ClearScene();
            TrimAfterLoad.ClearScene();
            FreeOldCity.ClearScene();
            DynamicModelNames.ClearScene();
            EventDispatch.ClearScene();
        }

        private static void Install(string name, string disabledBy, Action patch)
        {
            if (disabledBy != null) { Debug.Log($"[LoadSpeed] skipped ({disabledBy}): {name}"); return; }
            try { patch(); Debug.Log("[LoadSpeed] installed: " + name); }
            catch (Exception e) { Debug.LogError($"[LoadSpeed] not installed, stock behavior kept: {name}: {e}"); }
        }
    }

    internal static class GraphCountPatch
    {
        private static readonly AccessTools.FieldRef<MechanicalGraph, HashSet<MechanicalNode>> Nodes =
            AccessTools.FieldRefAccess<MechanicalGraph, HashSet<MechanicalNode>>("_nodes");

        public static bool Enabled = true;
        public static MechanicalGraphRegistry Registry;
        public static float LastCall;

        // Also records the registry for GraphCheck; with -loadSpeedNoGraphCount the stock body runs unchanged.
        public static bool AddGraphPrefix(MechanicalGraphRegistry __instance, MechanicalGraph __0)
        {
            Registry = __instance;
            LastCall = Time.realtimeSinceStartup;
            return !Enabled || Nodes(__0).Count == 1;
        }

        internal static HashSet<MechanicalNode> Of(MechanicalGraph graph) => Nodes(graph);
    }

    // Stock Join creates an empty graph and moves every node of every joined graph into it, so a network
    // that grows one node at a time is rebuilt from scratch on each join: O(n^2) node moves on load. Union by size
    // keeps the largest graph and moves only the others' nodes into it (each node moves O(log n) times).
    // Same final node sets, counters (sums of node actuals) and registry contents; Created/Removed events still
    // fire for the graphs that appear or disappear. Stock marks the merged graph dirty for model updates through
    // the GeneratorAdded events of moved generators; when the kept graph already has generators, one
    // GeneratorAdded event is posted for it so its shaft models refresh as they would after a stock join.
    internal static class GraphUnion
    {
        private static AccessTools.FieldRef<MechanicalGraph, List<MechanicalNode>> Generators;
        private static AccessTools.FieldRef<MechanicalGraph, EventBus> Bus;
        private static Action<MechanicalGraph, MechanicalNode> AddNode;
        private static ConstructorInfo GeneratorAdded;

        // Resolved before patching, so a game update that changes these members leaves Join stock instead of failing inside a load.
        public static void Init()
        {
            Generators = AccessTools.FieldRefAccess<MechanicalGraph, List<MechanicalNode>>("_generators");
            Bus = AccessTools.FieldRefAccess<MechanicalGraph, EventBus>("_eventBus");
            AddNode = AccessTools.MethodDelegate<Action<MechanicalGraph, MechanicalNode>>(AccessTools.Method(typeof(MechanicalGraph), "AddNode"));
            GeneratorAdded = AccessTools.Constructor(Types.ByName("Timberborn.MechanicalSystem.MechanicalGraphGeneratorAddedEvent"), new[] { typeof(MechanicalGraph) })
                ?? throw new MissingMethodException("MechanicalGraphGeneratorAddedEvent(MechanicalGraph)");
        }
        private static readonly List<MechanicalGraph> Graphs = new List<MechanicalGraph>();
        internal static void ClearScene() => Graphs.Clear(); // normally empty outside JoinPrefix; an exception inside it would keep the graphs

        public static bool JoinPrefix(IEnumerable<MechanicalGraph> __0)
        {
            Graphs.Clear();
            Graphs.AddRange(__0);
            MechanicalGraph kept = null;
            foreach (var g in Graphs)
                if (kept == null || GraphCountPatch.Of(g).Count > GraphCountPatch.Of(kept).Count) kept = g;
            var moved = false;
            foreach (var g in Graphs)
            {
                if (ReferenceEquals(g, kept)) continue;
                foreach (var node in GraphCountPatch.Of(g).ToArray()) { AddNode(kept, node); moved = true; }
            }
            if (moved && kept != null && Generators(kept).Count > 0) Bus(kept).Post(GeneratorAdded.Invoke(new object[] { kept }));
            Graphs.Clear();
            return false;
        }
    }
}

namespace LoadSpeed
{
    // DynamicPathModel.InitializeModels (once per path, ~18,600 in a 1,557-beaver test save) makes 12 FindChild calls on
    // the same model; each one walks the hierarchy depth-first and reads Object.name, which allocates a new string
    // per visited node. While InitializeModels runs on one path, this builds a name index for that path once, in
    // the same depth-first order, keeping the first match per name, and answers FindChildRecursive from it. Only
    // SetActive and material changes happen in between, so names and order cannot change; the stock search runs
    // for any other root and outside InitializeModels.
    internal static class PathChildIndex
    {
        private static GameObject root;
        public static bool Verify;
        public static long Lookups, Mismatches;

        // The reference answer for -loadSpeedVerify, from Unity's own hierarchy walk instead of the index:
        // GetComponentsInChildren lists parents before their children and siblings in order, starting with the parent itself.
        private static Transform FirstByName(Transform parent, string name)
        {
            foreach (var candidate in parent.GetComponentsInChildren<Transform>(true))
                if (candidate != parent && candidate.name == name) return candidate;
            return null;
        }

        private static readonly Dictionary<string, Transform> Index = new Dictionary<string, Transform>();

        public static void Begin(BaseComponent __instance)
        {
            root = __instance.GameObject;
            Index.Clear();
            Fill(root.transform);
        }

        public static Exception End(Exception __exception)
        {
            root = null;
            Index.Clear();
            return __exception;
        }

        internal static void ClearScene() { root = null; Index.Clear(); } // End clears them too; this covers a load that never reached End

        // Same preorder as the stock search: a child is checked before its own children, then the next sibling.
        private static void Fill(Transform parent)
        {
            for (var i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                Index.TryAdd(child.name, child);
                Fill(child);
            }
        }

        public static bool FindPrefix(GameObject __0, string __1, ref Transform __result)
        {
            if (root == null || !ReferenceEquals(__0, root)) return true;
            __result = Index.TryGetValue(__1, out var hit) ? hit : null;
            ++Lookups;
            if (Verify && !ReferenceEquals(__result, FirstByName(root.transform, __1))) ++Mismatches;
            return false;
        }
    }
}

namespace LoadSpeed
{
    // Correctness evidence for A/B: once graph building has been quiet for 3 s after a load, logs a summary
    // of every power network that does not depend on graph identity or hash order. Both arms run it (the baseline
    // arm installs the mod with every fix switched off), so equal lines mean equal networks.
    internal sealed class GraphCheck : MonoBehaviour
    {
        public static MechanicalGraphRegistry Reported;

        // The background work that HeapGiveBack and UnityGiveBack wait for.
        internal static void Passes()
        {
            BlueprintText.Tick();
            TextureReplicas.Tick();
            TextureCopies.Tick();
            FinalMeshes.Tick();
            BundleTextures.Tick();
            BundleModels.Tick();
        }

        private void LateUpdate() => CleanBeforeShow.Run();

        private void Update()
        {
            LazyPathModels.Tick();
            ViewFill.Tick();
            Passes();
            HeapGiveBack.Tick();
            LoadCollections.Tick();
            UnityGiveBack.Tick();
            TrimAfterLoad.Tick();
            EmptyOldCity.Tick();
            var registry = GraphCountPatch.Registry;
            if (registry == null || ReferenceEquals(registry, Reported) || Time.realtimeSinceStartup - GraphCountPatch.LastCall < 3f) return;
            Reported = registry;
            try
            {
                var graphs = registry.MechanicalGraphs;
                var sizes = graphs.Select(g => GraphCountPatch.Of(g).Count).OrderByDescending(n => n).ToList();
                long sumSquares = sizes.Sum(n => (long)n * n);
                Debug.Log($"[LoadSpeed] graphs={graphs.Count} nodes={sizes.Sum()} sumSquares={sumSquares} largest={string.Join(",", sizes.Take(5))} "
                    + $"generators={graphs.Sum(g => g.Generators.Count)} batteries={graphs.Sum(g => g.Batteries.Count)} "
                    + $"supply={graphs.Sum(g => g.PowerSupply)} demand={graphs.Sum(g => g.PowerDemand)} "
                    + $"charge={graphs.Sum(g => g.BatteryCharge)} capacity={graphs.Sum(g => g.BatteryCapacity)} "
                    + $"pathLookups={PathChildIndex.Lookups} pathMismatches={(PathChildIndex.Verify ? PathChildIndex.Mismatches.ToString() : "unchecked")} "
                    + TerrainBlockers.Summary() + " " + ViewFill.Summary() + $" gcCollections={GC.CollectionCount(0)} " + LazyStatusIcons.Summary() + " " + PathTemplates.Summary() + " " + StageTemplates.Summary() + " " + ColliderTemplates.Summary() + " " + NaturalTemplates.Summary() + " " + LazyToolPreviews.Summary() + " " + FlatBannerIndex.Summary() + " " + $"terrainColliders={TerrainColliderChunks.Made} " + TubeTrackerEvents.Summary() + " " + ButtressEvents.Summary() + " " + MergeableDefer.Summary() + " "  + OrdinalAssetPaths.Summary() + " " + DynamicModelNames.Summary() + " " + YielderRangeIndex.Summary() + " " + LazyPlantingPreviews.Summary() + " " + DirectSaveJson.Summary() + " " + AsyncSave.Summary() + " " + ModelTagStrip.Summary() + " " + MeshCopies.Summary() + " " + ModelFiles.Summary() + " " + MapArrays.Summary() + " " + NavMeshLists.Summary() + " " + NavShare.Summary() + " " + BlueprintText.Summary() + " " + SlimVariants.Summary() + " " + TrackSigns.Summary() + " " + Types.Summary() + " " + HeapGiveBack.Summary() + " " + UnityGiveBack.Summary() + " " + LazyPathModels.Summary() + " " + TextureCopies.Summary() + " " + FinalMeshes.Summary() + " " + BundleTextures.Summary() + " " + BundleModels.Summary() + " " + TextureReplicas.Summary() + " " + TrackMarkers.Summary() + " " + OutlandLists.Summary() + " " + TrimAfterLoad.Summary() + " " + FreeOldCity.Summary() + " " + EmptyOldCity.Summary() + " " + OldCityLists.Summary() + " " + LoadCollections.Summary() + " " + ReloadCollect.Summary() + " " + OldCityLinks.Summary() + " events["+ EventDispatch.Summary() + "] textPrefix[" + TextPrefix.Summary() + "] localClock[" + LocalClock.Summary() + "] blueprintProps[" + BlueprintProperties.Summary() + "] componentLookup[" + ComponentLookup.Summary() + "] sprites[" + SpriteOutlines.Summary() + "] modelNumbers[" + ModelNumbers.Summary() + "]" + $" t3mpWrappers={T3mpWrapperCache.Calls} moreModLogsPatched={MoreModLogsClock.Patched} "
                    + $"orphans={graphs.Sum(g => GraphCountPatch.Of(g).Count(n => !ReferenceEquals(n.Graph, g)))}");
            }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] graph check failed: " + e.Message); }
            try { EventCensus.Report(); }
            catch (Exception e) { Debug.LogWarning("[LoadSpeed] event census failed: " + e.Message); }
            if (DirectSaveJson.Bench && DirectSaveJson.Saver != null)
            {
                try { DirectSaveJson.RunBench(DirectSaveJson.Saver); }
                catch (Exception e) { Debug.LogWarning("[LoadSpeed] save bench failed: " + e); }
                try { AsyncSave.RunCheck(DirectSaveJson.Saver); }
                catch (Exception e) { Debug.LogWarning("[LoadSpeed] background save check failed: " + e); }
            }
        }
    }
}
