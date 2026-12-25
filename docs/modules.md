# Supporting a terrain mod: modules

The sampler answers for land nobody has generated. It knows how vanilla makes land. If a mod makes it in another way, the
sampler has to be told how, and that is what a **module** is: a small class that answers for one mod.

Anyone can write one. It can live in your own mod, in a small mod beside it, or in this repository. The seven the sampler
follows by itself (`AlgernonsTerrainSampler/Supported/`, a folder each) are written against the same interface you have.

- [Do you need one?](#do-you-need-one)
- [What you need to have first](#what-you-need-to-have-first)
- [Which parts to implement](#which-parts-to-implement)
- [Three ways to ship it](#three-ways-to-ship-it)
- [A module step by step](#a-module-step-by-step)
- [The rules](#the-rules)
- [Testing it](#testing-it)
- [When something is wrong](#when-something-is-wrong)

## Do you need one?

| Your mod | Module? |
| --- | --- |
| Adds or changes landforms, climate, block layers or rock strata through JSON assets or patches | No. The sampler loads the same assets |
| Puts its own `MapLayerBase` into one of `GenMaps`' fields (climate, upheaval, ocean, landforms, forest, shrubs) | No. The sampler sees it there and follows it |
| Changes how the game fills a column with rock (patches `GenRockStrataNew.genBlockColumn`) | No. The sampler calls the patched method |
| Adds things that stand on the land: ruins, trees, ores, caves | No. The sampler answers for the ground without them |
| Patches `GenTerra`, changes the height after it, writes over a region's maps, or makes the land itself | **Yes** |

Not sure? Run the [world check](#2-against-a-real-world) with your mod and without a module. If it says `RESULT: good`,
there is nothing to do.

Without a module, a mod that takes `GenTerra`'s place is noticed: the log names it and the tile service stays off, because
no far terrain is better than far terrain that is not there. One that changes the land *after* `GenTerra` is not noticed,
and the samples are simply wrong where it did.

## What you need to have first

**A function from a column to its height**, that needs nothing but the world's seed, its settings and your own files:

```csharp
int Height(int worldX, int worldZ)
```

If your generator works out its heights inside `OnChunkColumnGeneration`, the real work is to move that into a class of its
own that both your generator and your module call. Do that rather than writing the arithmetic twice: two copies agree
until the first time you change one. `examples/ExampleHills/HillShape.cs` shows the shape of it.

Things that make this hard, and what the existing modules do about them:

| Your generator | What helps |
| --- | --- |
| Reads the block accessor or a neighbouring chunk | It cannot be sampled as it is. Work the value out from the seed in both places |
| Reads the region's maps (`IMapRegion.ClimateMap` and so on) | `ModuleWorld.Map(kind, regionX, regionZ)` gives the same values for any region, generated or not |
| Works a whole chunk or region out at once | Keep the last few in a cache per thread (`ThreadLocal`), as `Supported/Earth` does |
| Draws from a `Random` or an `LCGRandom` in the order chunks come | Seed it from the place (`InitPositionSeed`), or it differs from one world to the next anyway |

## Which parts to implement

A module opens a `WorldTerrain` for the world. What it does there, it says by the interfaces it implements. Most mods need
one or two of the first four.

| Interface | Your mod | Example |
| --- | --- | --- |
| `IBuildsLand` | makes the land in place of the game's generator | `Supported/Earth`, `Supported/AlpineStory` |
| `IReshapesLand` | changes the height the game (or another mod) has made | `examples/ExampleHillsSampler` |
| `IPaintsMaps` | writes over a region's climate, upheaval, ocean, landform, forest, shrub or province map | `Supported/RealisticWorlds`, `Supported/Watersheds` |
| `INamesRock` | makes its land of a rock the game's strata do not name | `Supported/AlpineStory` |
| `IChangesGenTerra` | patches the arithmetic inside `GenTerra` | `Supported/TerraPrety` |
| `ICutsRivers` | keeps vanilla's land and cuts valleys and channels into it | `Supported/Rivers` |
| `IMakesMaps` | runs its own `GenMaps` in place of the game's | `Supported/Watersheds` |
| `ISamplesColumns` | has a sampler of its own that answers for everything in a column | `Supported/Watersheds` |

`IChangesGenTerra`, `ICutsRivers` and `IMakesMaps` are cut to the mods that have them today, and may still change within 2.x.
The compiler says so (`SAMPLER001`): switch that off with `<NoWarn>$(NoWarn);SAMPLER001</NoWarn>` and tell us that you use
one. The others stay as they are.

A column is put together in this order:

1. The region's maps: from the game's generators or `IMakesMaps`, then painted over by every `IPaintsMaps`.
2. The height: from `ISamplesColumns`; or else `IBuildsLand`; or else vanilla's own, with `IChangesGenTerra` and `ICutsRivers`.
3. `IReshapesLand`, every one, in the modules' order.
4. A dry sea floor is raised, as the game does last of all.
5. The rock at that height: `INamesRock`, or else the game's strata.

An answer of `ISamplesColumns` is taken as complete, so 3 and 4 are left to it, and another mod that reshapes the land beside
it cannot be followed: the log says so, and the tile service stays off. So it is with two mods that both make the land.

"Height" is always the highest solid block of the ground: what `IMapChunk.WorldGenTerrainHeightMap` holds when your generator
is through. Not soil on top, not trees, not the surface of the water. The game's `GenBlockLayers` (order 0.4) may still
raise a dry sea floor after that, which is step 4 and not yours to work out. A generator that changes the land after 0.4
cannot be told to the sampler as it is.

## Three ways to ship it

**A. A small mod beside yours.** Its `modinfo.json` depends on both your mod and `algernonsterrainsampler`, and whoever has
both installs it. Neither of the two needs the other. This is what `examples/ExampleHillsSampler` is, and what we suggest.

**B. In this repository.** A folder under `AlgernonsTerrainSampler/Supported/` and one line in `SupportedMods.cs`. Your
players then need nothing extra. The module has to find your mod by reflection, because the sampler does not depend on it.

**C. Without a reference.** For a mod that makes the land itself, or knows the finished height, one call from your own mod
is enough, and your mod still loads when the sampler is not there:

```csharp
public override void StartServerSide(ICoreServerAPI api)
{
    if (api.ModLoader.GetModSystem("AlgernonsTerrainSampler.Modules.TerrainModules") is { } modules)
    {
        ((dynamic)modules).RegisterLand(
            "My Mod",
            (System.Func<ICoreServerAPI, string?>)(_ => "mymod " + this.Mod.Info.Version),   // null: not in this world
            (System.Func<int, int, int>)((x, z) => this.shape.Height(x, z)),                 // made by the time the generators start
            anyThread: true);
    }
}
```

Write `System.Func`, in full: the game has a `Func` of its own (`Vintagestory.API.Common.Func`), and that one is refused.

> **Do not put a class that derives from `TerrainModule` into your main mod**, unless your mod requires the sampler. When
> the sampler is not installed, .NET cannot load that class, the game cannot list your mod's types, and none of your mod
> loads. That is why A is a mod of its own and C uses `dynamic`.

A module registered under the name of one of the sampler's own (`"Watersheds"`, say) takes its place. So a mod's author
can always ship better support than the sampler has, without waiting for anybody.

## A module step by step

`examples/ExampleHills` is a mod that raises hills on vanilla's land, with its module and its tests. It is short; reading it
first is worth the five minutes. In outline:

```csharp
public sealed class ExampleHillsModule : TerrainModule
{
    public override string Name => "Example Hills";

    // Asked as the world generators start. Null: the mod is not here, or does nothing in this world.
    public override WorldTerrain? Open(ModuleWorld world)
        => world.FindMod("examplehills") is { } mod
            ? new HillsTerrain(new HillShape(world.Api.WorldManager.Seed, world.SeaLevel, world.MapSizeY), mod.Info.Version)
            : null;
}

public sealed class HillsTerrain(HillShape shape, string version) : WorldTerrain, IReshapesLand
{
    public override string Fingerprint => "hills " + version;

    public int Reshape(int worldX, int worldZ, int height) => shape.Raised(worldX, worldZ, height);
}
```

1. **Copy** `examples/ExampleHillsSampler` and rename it. In your own project, refer to `algernonsterrainsampler.dll` from the
   sampler's zip, with *Copy Local* off.
2. **`Open`** decides whether your mod does anything in this world. When your mod is there but is not as you expect it
   (another version, a renamed field), throw: `ModuleWorld.Need(value, "what it is")` does. The log then names your mod and
   the tile service stays off, in place of wrong land.
3. **Pick the interfaces** from the table above.
4. **`Fingerprint`**: everything your answers depend on that the world's own settings do not show. Tiles are kept on disk for
   months, and a changed fingerprint throws them away. Too little in it and players see old land after an update; too much
   and every update makes the server start again. A number you raise when the land changes is best; your version is fine.
   Never the seed.
5. **Register** it from `StartServerSide`: `api.ModLoader.GetModSystem<TerrainModules>().Register(new ExampleHillsModule())`.

**The seed**: use the one your generator uses. From game 1.23 there are two. `WorldManager.Seed` is known to every player;
the game makes its terrain from another, kept secret, and `ModuleWorld.Seed` is that one.

**When things happen.** `Open` is called as the world generators start, at order 0.15: a mod of yours whose own generator starts
later has not started yet. `WorldTerrain.Settled` comes when all have, just before the game runs; what needs your generator
belongs there. Both come again after `/wgen regen`, with a new `WorldTerrain`. Region maps (`ModuleWorld.Map`) can be asked
for when a column is: not earlier, and not from inside `Paint`.

`ModuleWorld` has what else you may need: the map's size, the landforms, the region maps. Only worlds of the type "standard" are
sampled at all.

## The rules

The [test kit](#testing-it) checks the first, the third and the last two. The second and the fourth only show in a real world,
and some of the third as well: see below the table.

| Rule | Why |
| --- | --- |
| The same answer for the same column, always: in any order, after a restart, on another machine | A tile made today lies beside one made in March |
| Only from the seed, the settings and your files. Never from which chunks exist | Players would see the land move as they walk |
| From several threads at once. If you cannot, set `AnyThread` to false | On the main thread alone the sampler makes about ten tiles a minute in place of hundreds |
| Asking leaves no trace: no block set, nothing written into a region, no generator's random state moved | Far terrain must not change the world |
| Throw when you cannot answer. Never return 0 or sea level | A thrown answer is tried again or shows as a gap. A wrong one is kept |
| Quick, and without garbage: under 100 microseconds and 256 bytes a column | A tile is 16,641 columns, and the whole server stops while garbage is collected |

**The game generates chunks on a thread of its own all the while, whatever `AnyThread` says.** So your answers must share
nothing that changes with your generator: no buffer, no `Random`, no "current chunk" field. Give the module an instance of its
own of whatever keeps such things, or lock it in both places. No check can prove this; it shows as land that is wrong once in
a thousand chunks.

For the last: reuse buffers in a `ThreadStatic` or `ThreadLocal`, use `stackalloc` for small ones, keep the last chunk's or
region's results, and avoid LINQ and `MethodInfo.Invoke` for each column (make a delegate once in `Open`).

## Testing it

Three checks, from the quickest to the one that counts.

### 1. Without the game

`ModuleCheck` asks your module for some 3,500 columns in several orders and from four threads at once, and tests every rule
above that can be tested without a world. Give it a way to make a new one rather than the one: the answers have to be the same
after a restart, when nothing is worked out yet. In a unit test:

```csharp
IReadOnlyList<ModuleCheck.Finding> findings = ModuleCheck.Run(
    () => new HillsTerrain(new HillShape(1234, 110, 256), "1.0.0"),
    new ModuleCheck.World());
Assert.All(findings, finding => Assert.True(finding.Result == ModuleCheck.Result.Passed, finding.ToString()));
```

`examples/ExampleHills.Tests` runs with `dotnet test` in a second.

### 2. Against a real world

This is the one that says whether your module is *right*. It starts the game's dedicated server with your mods in a folder of
its own, has it generate 100 chunks in four places, and compares every column with what the sampler says. No window, no
player, about a minute, and your own worlds are not touched:

```powershell
./tools/worldcheck/check.ps1 -Mods path/to/mymod.zip, path/to/mymod-sampler.zip
```

(From inside PowerShell 7. Started from another shell as `pwsh check.ps1 -Mods a, b`, the list comes as one word.)

```
[worldcheck] Example Hills: reshapes the land
[worldcheck]   Passed: any thread: the same answers to 4 threads at once
[worldcheck] middle: heights: 25 chunks, 25536 columns and 64 opened by caves: 100.00 % exact, 100.00 % within 1 block, 100.00 % within 3; mean error 0.000, bias 0.000, worst 0 at 0, 0
[worldcheck] middle: top rock: 99.97 % right of 25596
[worldcheck] RESULT: good
```

Expect all but a few columns to be exactly right. The sampler answers for the land without its caves, so columns whose ground
a cave has taken away are counted apart. The check also compares the region maps the sampler works from with the world's
own: if those differ, begin there. When it is not good,
`columns.csv` in the check's folder has every column with both heights: a map of the error usually says what it is at a
glance. Try a few seeds (`-Seed`) and your mod's other world heights (`-WorldHeight`); `-Keep` runs a new build against the
same chunks.

### 3. In your own world

As an operator, in the game:

| Command | |
| --- | --- |
| `/terrainsampler modules` | Which mods are followed here, and what each does |
| `/terrainsampler heightcheck 4` | The sampler against the chunks round you |
| `/terrainsampler rockcheck 4` | The same for the rock |
| `/terrainsampler mapcheck` | The region maps, value by value |
| `/terrainsampler modulecheck` | The checks of 1, on the modules at work here |

## When something is wrong

| You see | Look at |
| --- | --- |
| The log does not say "*Your Mod* is followed" | `Open` returned null, or `Register` was not called. `/terrainsampler modules` shows it |
| "this version of *Your Mod* is not one the sampler knows" | `Open` threw; the reason is in the same line |
| "they cannot both be followed" | Your module and another each want the last word on the land. When yours only changes what the other made, use `IReshapesLand`; beside an `ISamplesColumns` not even that is possible |
| "no longer asked" or "not kept any more" | A module threw while the server ran, or a `/wgen regen` changed the land. Tiles are not made until the server starts again, so that none is made of both |
| "*Your Mod* and *Another* all build this world's land" | Two modules want the same part. The first in `Order` is followed. If yours only changes what the other made, use `IReshapesLand` |
| A bias of a few blocks everywhere | Your height is probably the first air block, or has the soil on it. The highest solid block is wanted |
| Right on land, wrong under the sea | The dry sea floor. `IBuildsLand.GameRaisesSeaFloor` says whether the game goes over your heights afterwards |
| Right in the middle of a region, wrong at its edges | The maps' padding: `TopLeftPadding` values lie outside the region on each side |
| `any thread` fails, `any order` passes | A buffer or cache shared between threads |
| Right in a new world, wrong after `/wgen regen` | Something kept from the last `Open`. Keep it in the `WorldTerrain`, not in the module |
