# Load Speed

Load Speed is a Timberborn mod that makes big saves load faster. You get the same settlement as without it: the slow steps of the load are done in a faster way, and a few things, such as placement previews, are made when you first use them.

[Steam Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3859495381) · [All my Timberborn mods](https://github.com/IsaacMujica/timberborn-mods)

![Load time with and without Load Speed](screens/01-load-time.png)

## What it does for players

- Big saves load much faster: a save with 1,557 beavers and bots went from about 175 s to 61 s. Small saves gain less.
- Loading uses less memory on big saves.
- Saving pauses the game only briefly, because the file is written in the background.
- The loading bar stays visible while you wait.
- Several popular mods load faster too.

## Requirements

- Timberborn 1.1.2.9 or newer
- [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=3284904751) 2.4.1 or newer
- [Mod Settings](https://steamcommunity.com/sharedfiles/filedetails/?id=3283831040) 1.1.1 or newer

It is safe to add to or remove from an existing save, because it changes nothing that is saved.

## How it works

This describes version 0.14.0. All measurements were taken on one PC, with Timberborn 1.1.2.9. Time is the wall time of T3MP's LoadAll step on fresh game starts. Your gain depends on the save: mostly on how many paths, power buildings, construction sites and plants it has.

The first test save is a Folktails settlement with 1,557 beavers and bots, 73 power networks and 82,347 objects, running T3MP and about 20 other mods. Each row below is its own pair of fresh starts, without and with that fix, so the rows don't chain exactly.

| Version and fix | Without the fix | With the fix |
|---|---|---|
| Game alone (baseline) | 174.5 s | - |
| 0.2.0 power networks + path index | 174.5 s | 123.3 s |
| 0.3.0 terrain blockers | 124.3 s | 114.3 s |
| 0.4.0 path variants + construction stages | 116.8 s | 76.5 s |
| 0.5.0 hidden-model colliders | 84.0 s | 62.6 s |
| 0.6.0 plant growth models | 63.0 s | 61.1 s |

In total, about 175 s down to 61 s on that save. A normal start with 0.6.0 loaded in 59.1 s. Peak memory during the load dropped from 21.7 GB to 19.2 GB with 0.2.0.

The second test save is an Iron Teeth settlement with 2,300 beavers and over 150 mods. These are single runs, not pairs: 383.7 s with 0.8.1 and 159.5 s with 0.14.0.

### Power networks
The stock game rebuilds a power network node by node every time two networks join, which grows roughly with the cube of the network size. Load Speed counts nodes in constant time and joins the smaller network into the larger one.

### Path models
Path model parts are found through an index instead of a search. Unused path variants are already hidden in the cached templates, so each path tile no longer switches dozens of objects off while loading. Checked against the stock search: 223,146 lookups, 0 mismatches.

### Construction sites
Construction stages are already hidden in the cached templates.

### Colliders
Colliders of building models that start hidden are already off in the cached templates. They are turned back on for previews. Enabled colliders (764,665) were equal with and without the fix.

### Trees and plants
Unused growth-stage models are off in the cached templates, and restored for every copy made outside the normal entity load. Active plant models (13,099) were equal with and without the fix.

### Terrain blockers
Each terrain event goes to the blocker next to the building, instead of to every handler. 0 mismatches in the checks.

### Farms, gatherers and tubeways
Farms and gatherers only hear about new objects inside their range. All beavers share one tubeway listener.

### Building models and previews
Buildings pick their final model once after the load, instead of again for every neighbour. Placement and planting previews are made when you first use them.

### Less memory
Placed objects drop a model-name tag that only the game's model optimizer reads. Levees, walls and covers built on Bobingabout's shape system create only the joined shape they show, and make another when a neighbour changes. On the second save, which has more than 45,000 levees, this lowered peak memory from about 45 GB to about 40 GB (single run). Most saves gain much less. In the same save, 300 buildings' shapes and 5,000 buildings' colours matched the stock result.

### Saving
Saves from the save box and queued autosaves are written in the background, so the game pauses only while it collects the world. The save contents are the same.

### Loading bar
With T3MP installed, Load Speed replaces T3MP's loading bar with one that stays visible when the game window is not focused, and sits under the Loading text instead of covering the tip.

### Log line
After each load, Load Speed writes one power-network summary line to Player.log, so runs can be compared.

## Settings and launch options

In the main menu, open **Mods** and click the gear next to Load Speed. Each fix has its own switch, and all of them are on by default. A change applies from the next game start, and the loaded settlement is the same either way. The fixes for other mods have their own switches too.

If something looks wrong, first turn off the switch that matches it: **Joined shapes made when needed** for levees and walls, or **Saves written in the background** for saving.

The launch option `-loadSpeedVerify` (Steam: Properties > Launch options) checks the fixes against the game's own results and writes any mismatch to Player.log. It is slower and only meant for checking.

## Works with other mods

- Tested with More More More Performance (T3MP) 1.2.6: both stay active.
- Slow load steps are also fixed for Flat Banner, Building Decal, TimberPhysics, Japanese Buttress, Bobingabout's mods, More Mod Logs and T3MP. Without those mods, these fixes do nothing.

## Build it yourself

You need the .NET SDK, your own copy of Timberborn, and Harmony and Mod Settings from the Workshop. The project targets .NET Standard 2.1 and uses the game's own assemblies, which are not included here. Point it at the Steam library that holds the game:

```
dotnet build -c Release -p:SteamLibrary="C:/Program Files (x86)/Steam"
```

Copy `LoadSpeed.dll` from `bin/Release/netstandard2.1` and `manifest.json` into a `LoadSpeed` folder under `Documents/Timberborn/Mods`.

## Report a problem

Post in the Discussions tab of the [Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3859495381) and attach your full log:

1. Close the game right after the problem happens, because the log is replaced each time the game starts.
2. Press Win+R, paste `%USERPROFILE%\AppData\LocalLow\Mechanistry\Timberborn` and press Enter.
3. Take `Player.log`, or `Player-prev.log` if you already restarted the game.
4. If the game showed an error window, also take the newest zip from `Documents\Timberborn\Error reports`.
5. Upload the files to a file host and paste the link in your post, with what you were doing and your mod list.

## About

- Version described: 0.14.0. The version history is in the Workshop page's Change Notes.
- `FlatBannerIndex.cs` and `TerrainColliderChunks.cs` are newer than the released 0.14.0. They now let Flat Banner's and TimberPhysics' own methods run and only give them less to go through.
- The comments, the build paths and the self-check behind `-loadSpeedVerify` also differ from the released build.
- Made with the help of AI: AI tools were used to write, test and document this mod.
- Licence: [MIT](LICENSE). You may reuse and change this code if you keep the copyright notice. It covers this repository only, not the game or other mods.
- This is a fan-made mod. It is not made or endorsed by Mechanistry.
