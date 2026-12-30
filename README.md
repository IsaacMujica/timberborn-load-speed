# Speed Load

Speed Load (formerly Load Speed) is a Timberborn mod that makes big saves load faster. You get the same settlement as without it: the slow steps of the load are done in a faster way, and a few things, such as placement previews, are made when you first use them.

[Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3859495381) · [mod.io](https://mod.io/g/timberborn/m/load-speed) · [All my Timberborn mods](https://github.com/IsaacMujica/timberborn-mods)

![One large city with and without Speed Load](screens/01-with-and-without.png)

## What it does for players

- Big saves load much faster: a save with 1,557 beavers and bots went from about 3 minutes to about 1 minute 20 seconds. Small saves gain less.
- Loading uses less memory on big saves: 13 GB at most instead of 26 GB in that same city.
- Saving freezes the game for a shorter time: usually about 1 s instead of 3 s in that city. About one save in three still takes 4 to 5 s, because the game cleans its memory at that moment.
- The game doesn't freeze right after your town opens: the memory clean-up is done before you see it.
- With T3MP installed, its loading bar stays visible while you wait.
- With the X-Ray mod installed, the ground keeps its shadows after you leave X-Ray mode.
- Many of the fixes work for every mod and every building, and several popular mods have fixes of their own.

## Requirements

- Timberborn 1.1.2.9 or newer
- [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=3284904751) 2.4.1 or newer
- Optional: [Mod Settings](https://steamcommunity.com/sharedfiles/filedetails/?id=3283831040) 1.1.1 or newer, to turn single fixes off

It is safe to add to or remove from an existing save, because it changes nothing that is saved.

## How it works

This describes version 0.24.2. All measurements were taken on one PC (Ryzen 7 7800X3D, 64 GB of RAM, RTX 4070 Ti SUPER), with Timberborn 1.1.2.9. Time is the wall time of T3MP's LoadAll step on fresh game starts. Your gain depends on the save: mostly on how many paths, power buildings, construction sites and plants it has.

### Newest measurements

One large city, the first test save below, one fresh start per number. The PC has 64 GB, but except in the last two rows Speed Load was told to act as on a 32 GB PC. "Without" means that every fix was switched off.

| | Without | With | Version |
|---|---|---|---|
| Load, clean-up included | 187.8 s | 77.3 s | 0.23.0 |
| Load, clean-up included | 209.1 s | 82.8 s | 0.23.2 |
| Load, clean-up included | 204.9 s | 69.6 s | 0.24.2 |
| Highest memory during the load | 25.8 GB | 11.6 GB | 0.23.0 |
| Highest memory during the load | not read | 12.7 GB | 0.24.2 |
| Freeze when saving, middle of 7 saves | 3.3 s | 1.6 s | 0.23.2 |
| Freeze when saving, middle of 7 saves | 3.2 s | 1.0 s | 0.24.2 |
| Load on a PC with 48 GB or more, clean-up included | - | 69.9 s, with 15.4 GB | 0.23.0 |
| Load on a PC with 48 GB or more, clean-up included | - | 60.9 s and 60.0 s, with 15.3 and 14.5 GB | 0.24.2 |

In 3 of 9 saves with 0.23.2 the game cleaned its memory during the save, and the freeze was 3.9 to 5.1 s. The game's own way had one such save in 7, which took 11.2 s. With 0.24.2 it was 2 of 7 saves, 4.4 and 4.6 s. The other mods were not the same for every version, so compare a row's two numbers, not the versions. Memory is counted here in units of 1,000 MB.

### Older measurements, fix by fix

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

The second test save is a very large Iron Teeth city: about 2,300 beavers, over 150 mods, about 74,500 objects and more than 45,000 levees, with T3MP installed. It is far bigger than most saves, so don't expect the same gain on yours.

| Second save | Load time | Peak memory during the load |
|---|---|---|
| 0.8.1 | 383.7 s (one start) | not compared |
| 0.14.0 | 159.5 s (one start) | 22.7 GB (one start, separate run) |
| 0.17.8, "Fewer memory clean-ups while loading" off | 164 s (162.8 and 165.5) | about 16.3 GB |
| 0.17.8, all default settings | 145 s (145.3 and 144.5) | about 17.4 GB |

The second save was measured with 0.17.8, not again with later versions. The two 0.17.8 rows are fresh starts that differ only in that one setting. T3MP's own control of the clean-ups was not running in either, as on a PC with less than 24 GB of free memory. The older rows come from other days, so compare them with care. All of these compare versions of Speed Load with each other, not with the game without the mod.

Version 0.17.17 was measured on a third save, another large city, with four fresh starts each way. Later versions were not timed again there. It loads in 57.5 s, against 62.8 s with **No hidden memory clean-ups while loading** off.

### Limits of these measurements

- Everything above comes from one Windows PC. On Linux and Mac, the fixes that give memory back to Windows and **No hidden memory clean-ups while loading** stay off. Small saves gain less.
- In 12 starts of 0.17.17, **No hidden memory clean-ups while loading** showed no loss of FPS while playing. FPS with Speed Load was not compared with the game without the mod.
- The very large city still uses 13 to 14 GB after loading. A PC with 16 GB of RAM will probably struggle with a city that size, and we have not tested it.

### Mods with the same building file name
When two mods have a building with the same file name, both keep the game's own model parts, so neither gets the other's.

### Power networks
The stock game rebuilds a power network node by node every time two networks join, which grows roughly with the cube of the network size. Speed Load counts nodes in constant time and joins the smaller network into the larger one.

### Path models
Path model parts are found through an index instead of a search. Unused path variants are already hidden in the cached templates, so each path tile no longer switches dozens of objects off while loading. Checked against the stock search: 223,146 lookups, 0 mismatches.

### Construction sites
Construction stages are already hidden in the cached templates. Most sites were drawn grey until 0.24.2, which gives them their colours back.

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

### Construction models that need the game's own copy
Some construction models have moving parts, services from the game, or places where beavers stand. Since 0.20.0 models with moving parts are made when needed too. The game's own way stays when another mod may look for those parts as soon as the building is placed, when the model uses services from the game, or when it marks where beavers stand. This also counts for buildings from other mods.

### X-Ray mod
Turning X-Ray mode on makes that mod save the ground's shadow settings twice, the second time as "off", so the ground casts no shadow afterwards. Speed Load keeps the settings from the first time. This has its own switch and works without a restart.

### Fixes for any mod and building
These were added after 0.14.0 and don't depend on which mods you use:

- The list of who gets each game event is kept ready, in the same order.
- Plain file names are compared letter by letter instead of with language rules.
- The local time is worked out without looking up the time zone on every call.
- The fields of each kind of blueprint are looked up once instead of for every blueprint.
- Parts of a building or beaver are found by comparing part types directly.
- Pictures that mods make while loading get a simple outline instead of a traced one.
- The numbers in model files are read in one step.
- Building parts that start hidden are left out of each copy and added when something shows them.

### Fewer memory clean-ups while loading
The game stops for seconds each time it cleans up memory, and on a big save this can happen dozens of times in one load. While a save loads, Speed Load runs these clean-ups itself, after 1 to 2 GB of new memory, or sooner when the PC is low on memory. Since 0.17.17 it also holds back the clean-ups that the game starts even when they are paused, unless less than 1 GB of memory is free. In the table above, the first part saves about 19 s and costs about 1 GB of peak memory. Since 0.24.2 no clean-up runs near the end of a load, unless less than 3 GB of memory is free: the one at the end of the loading screen does the work once. Until then the game holds more throwaway data, so the highest memory of the load can be higher. Normal clean-ups come back after it.

### Less memory
- **Made when needed:** joined shapes of levees, walls and covers built on Bobingabout's shape system, path and tubeway models, construction stages of finished buildings, status icons, train track signs and markers, and the map copy used for placement previews.
- **Kept once instead of several times:** leftover copies of building models, path links of buildings, and parts of the path network that are the same in all three of the game's copies.
- **Kept smaller:** blueprint text is compressed, path links are packed, and the block map leaves out the empty layers above your highest building.
- **Read back when something asks for it:** model files and pictures from mods are read again from disk, and finished models from the graphics card. Compressed pictures and models from asset bundles are kept in a temporary file, which is deleted when the game closes.
- **Freed during the load:** the spare copies of finished building models and mod pictures are freed, and their memory is given back to Windows, while the load still runs. In our test the load ended about 1 GB lower, and the peak stayed about the same.
- **Given back to Windows:** memory that the game reserved but no longer uses is returned once, at the end of the loading screen. This may take a few seconds.
- Placed objects drop a model-name tag that only the game's model optimizer reads.

If a self-check of a picture or model fails, that fix stops for the session and the original stays in memory.

### PCs with much memory
The game reads once, when it starts, how much memory the PC has. With about 48 GB or more, and at least 24 GB of it free for the game, a load may use up to 6 GB of new memory before a clean-up, and nothing is given back to Windows. At least 12 GB always stays free. Every other PC keeps the way that needs little memory.

### Files of your mods
The first time the game opens a mod's file after a while, Windows can take a few milliseconds for each. Speed Load opens these files in the background from the start screen on. It is meant for the first load after you start your PC. The gain was not measured.

### Loading a save again without closing the game
The game and other mods can keep parts of the previous city in memory. Speed Load releases the previous city's interface and removes its objects from other mods' lists, objects and links. It also cuts the links between the old city's own parts, and cleans up its memory before the new city loads, so the new city can reuse it. This clean-up can take a few seconds. Part of the previous city can still stay until you close the game, so close the game first if memory is short.

### Saving
Saves from the save box and queued autosaves are written in the background, so the game pauses only while it collects the world. Since 0.23.2 this makes far less throwaway data, and 0.24.2 leaves out more of it. A clean-up can still fall into a save, and then the freeze is some seconds longer. The save contents are the same as the game's own.

### Loading bar
With T3MP installed, Speed Load replaces T3MP's loading bar with one that stays visible when the game window is not focused, and sits under the Loading text instead of covering the tip.

### Log line
After each load, Speed Load writes one power-network summary line to Player.log, so runs can be compared.

## Settings and launch options

Without Mod Settings, every fix runs at its default. With it: in the main menu, open **Mods** and click the gear next to Speed Load. Each fix has its own switch, with its text in English and Spanish. All of them are on by default except **Working set trimmed once after load** and **Previous world emptied on reload**, which are experiments. A change applies from the next game start, and the loaded settlement is the same either way. The fixes for other mods have their own switches too.

If something looks wrong, first turn off the switch that matches it: **Joined shapes made when needed** for levees and walls, **Saves written in the background** for saving, or **Any building: hidden parts made when shown** for a missing part of a building.

The launch option `-loadSpeedVerify` (Steam: Properties > Launch options) checks the fixes against the game's own results and writes any mismatch to Player.log. It is slower and only meant for checking.

## Works with other mods

- Works alongside More More More Performance (T3MP): both stay active. During a load, Speed Load controls the memory clean-ups, so T3MP's own control does not run. To use T3MP's, turn off **Fewer memory clean-ups while loading** in Mod Settings.
- T3MP's control can be the better choice on a PC with plenty of memory. With 24 GB or more free, it loaded the second test save in 124.5 s, but memory peaked at 26.4 GB (one start).
- Slow load steps are also fixed for Flat Banner, Building Decal, TimberPhysics, Japanese Buttress, Bobingabout's mods, More Mod Logs and T3MP. Without those mods, these fixes do nothing.
- The fixes for Flat Banner and TimberPhysics let those mods' own code run and only give it less to go through.
- TimberShine's working data for the landscape is freed once the landscape stands.

## Build it yourself

You need the .NET SDK, your own copy of Timberborn, and Harmony from the Workshop. The settings page is a second, small project that also needs Mod Settings. The project targets .NET Standard 2.1 and uses the game's own assemblies, which are not included here. Point it at the Steam library that holds the game:

```
dotnet build LoadSpeed.csproj -c Release -p:SteamLibrary="C:/Program Files (x86)/Steam"
dotnet build settings/LoadSpeed.ModSettings.csproj -c Release -p:SteamLibrary="C:/Program Files (x86)/Steam"
```

Copy `LoadSpeed.dll` from `bin/Release/netstandard2.1`, `manifest.json` and the `Localizations` folder into a `LoadSpeed` folder under `Documents/Timberborn/Mods`. For the settings page, also copy `LoadSpeed.ModSettings.dll` from `settings/bin/Release/netstandard2.1` there, and rename it to `LoadSpeed.ModSettings.bin`.

## Report a problem

Post in the Discussions tab of the [Workshop page](https://steamcommunity.com/sharedfiles/filedetails/?id=3859495381) and attach your full log:

1. Close the game right after the problem happens, because the log is replaced each time the game starts.
2. Press Win+R, paste `%USERPROFILE%\AppData\LocalLow\Mechanistry\Timberborn` and press Enter.
3. Take `Player.log`, or `Player-prev.log` if you already restarted the game.
4. If the game showed an error window, also take the newest zip from `Documents\Timberborn\Error reports`.
5. Upload the files to a file host and paste the link in your post, with what you were doing and your mod list.

## About

- Version described: 0.24.2. The visible name changed from Load Speed to Speed Load; the mod id, the DLL and the folder kept their names. The version history is in the Workshop page's Change Notes.
- Made with the help of AI: AI tools were used to write, test and document this mod.
- Licence: [MIT](LICENSE). You may reuse and change this code if you keep the copyright notice. It covers this repository only, not the game or other mods.
- This is a fan-made mod. It is not made or endorsed by Mechanistry.
