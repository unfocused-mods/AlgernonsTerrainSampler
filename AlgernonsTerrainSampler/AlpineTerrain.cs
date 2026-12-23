#nullable enable
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using ModSystem = Vintagestory.API.Common.ModSystem;

namespace AlgernonsTerrainSampler;

/// <summary>
/// The mountains of the Alpine Story mod, which takes vanilla's <c>GenTerra</c> out and builds the land from pictures of the
/// Alps, turned and scaled around a grid of points. The sampler asks the mod's own classes for a column's height; they
/// read nothing that changes.
/// </summary>
public sealed class AlpineTerrain : IDisposable
{
    /// <summary>The rock its land is made of. Its strata start five blocks down.</summary>
    public const string Rock = "game:rock-granite";

    // Chunks between two mountains, as the mod's own generator has it.
    private const int ChunksApart = 15;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private readonly ConstructorInfo newManager;
    private readonly MethodInfo elementsOf;
    private readonly MethodInfo highest;
    private readonly object?[] managerArguments;
    private readonly object?[] mapArguments;
    private readonly MethodInfo regionHeights;
    private readonly Func<int, int> rainAt;
    private readonly Func<int, int> temperatureAt;
    private readonly Func<int, int> forestAt;
    private readonly Func<int, int> shrubsAt;
    private readonly int chunksInRegion;
    private readonly ThreadLocal<(int X, int Z, object Manager, object Elements)?> chunk = new();

    private AlpineTerrain(ICoreServerAPI api, ModSystem mod)
    {
        object generator = Field(mod, "alpineMapGenerator");
        Type manager = Need(mod.GetType().Assembly.GetType("MapElementManager"), "MapElementManager");
        this.newManager = Need(manager.GetConstructors(Any).SingleOrDefault(c => c.GetParameters().Length == 7), "MapElementManager()");
        this.elementsOf = Need(manager.GetMethod("getLocalMapElements", Any), "getLocalMapElements");
        this.highest = Need(manager.GetMethod("getHighestValue", Any), "getHighestValue");
        if (this.highest.ReturnType != typeof((int, int)) || this.highest.GetParameters().Length != 7)
            throw new MissingMethodException("MapElementManager", "getHighestValue");

        this.managerArguments =
        [
            api, Field(generator, "uTool"), 0, 0, Field(generator, "min_height_custom"), Field(generator, "max_height_custom"), Field(generator, "height_maps"),
        ];

        // Its AlpineFloor writes the climate and the woods over the game's, by the height of the mountains there.
        object floor = Field(mod, "alpineFloor");
        this.mapArguments = [.. this.managerArguments];
        this.mapArguments[6] = Field(floor, "regionMaps");
        this.regionHeights = Need(manager.GetMethod("generateRegionMap", Any), "generateRegionMap");
        this.chunksInRegion = api.WorldManager.RegionSize / Mapping.CHUNK_SIZE;
        this.rainAt = Rule("getRainFromHeight");
        this.temperatureAt = Rule("getTemperatureFromHeight");
        this.forestAt = Rule("getForestFromHeight");
        this.shrubsAt = Rule("getShrubFromHeight");
        Func<int, int> Rule(string name) => Need(floor.GetType().GetMethod(name, Any), name).CreateDelegate<Func<int, int>>(floor);

        this.Fingerprint = mod.GetType().Assembly.GetName().Name + mod.Mod.Info.Version;
    }

    /// <summary>The mod, for the tile cache's identity.</summary>
    public string Fingerprint { get; }

    /// <summary>For this world, or null without the mod.</summary>
    public static AlpineTerrain? TryCreate(ICoreServerAPI api)
    {
        ModSystem? mod = api.ModLoader.Systems.FirstOrDefault(system => system.GetType().Name == "AlpineStoryModSystem");
        if (mod == null)
            return null;

        try
        {
            AlpineTerrain terrain = new(api, mod);
            _ = terrain.Height(api.WorldManager.MapSizeX / 2, api.WorldManager.MapSizeZ / 2);
            return terrain;
        }
        catch (Exception ex)
        {
            api.Logger.Warning("AlgernonsTerrainSampler: this version of Alpine Story is not one the sampler knows: {0}", ex);
            return null;
        }
    }

    /// <summary>The height of the ground at a column.</summary>
    public int Height(int worldX, int worldZ)
    {
        const int Size = Mapping.CHUNK_SIZE;
        int chunkX = worldX / Size, chunkZ = worldZ / Size;
        if (this.chunk.Value is not { } at || at.X != chunkX || at.Z != chunkZ)
        {
            object manager = this.newManager.Invoke(this.managerArguments);
            at = (chunkX, chunkZ, manager, Need(this.elementsOf.Invoke(manager, [ChunksApart, chunkX, chunkZ]), "getLocalMapElements"));
            this.chunk.Value = at;
        }

        int x = worldX % Size, z = worldZ % Size;
        int LevelAt(int lx, int lz)
            => (((int Level, int))this.highest.Invoke(at.Manager, [at.Elements, ChunksApart, chunkX, chunkZ, lx, lz, Size])!).Level;

        // The mod raises a block with a neighbour on a diagonal two or more above it, looking no further than the chunk.
        int level = LevelAt(x, z);
        bool raised = false;
        for (int corner = 0; corner < 4 && !raised; corner++)
        {
            int lx = x + ((corner & 1) == 0 ? -1 : 1), lz = z + ((corner & 2) == 0 ? -1 : 1);
            raised = lx is >= 0 and < Size && lz is >= 0 and < Size && LevelAt(lx, lz) > level + 1;
        }

        return level + (raised ? 1 : 0) - 1;
    }

    /// <summary>The climate it gives a map region, over the game's.</summary>
    public void Climate(IntDataMap2D map, int regionX, int regionZ)
        => this.Over(map, regionX, regionZ, 1f, (_, height) => (Math.Clamp(this.temperatureAt(height), 0, 255) << 16) + (this.rainAt(height) << 8));

    /// <summary>
    /// The woods it leaves a map region. It thins the game's by a step with every chunk column it makes, down to a fifth of
    /// what the height can have, so this is where it starts from.
    /// </summary>
    public void Forest(IntDataMap2D map, int regionX, int regionZ)
        => this.Over(map, regionX, regionZ, 1f, (now, height) => (int)Math.Clamp(now, this.forestAt(height) * 0.2, this.forestAt(height)));

    /// <summary>The shrubs it gives a map region.</summary>
    public void Shrubs(IntDataMap2D map, int regionX, int regionZ)
        => this.Over(map, regionX, regionZ, 0.5f, (_, height) => this.shrubsAt(height));

    private void Over(IntDataMap2D map, int regionX, int regionZ, float ratio, Func<int, int, int> write)
    {
        int chunkX = regionX * this.chunksInRegion, chunkZ = regionZ * this.chunksInRegion;
        object manager = this.newManager.Invoke(this.mapArguments);
        IntDataMap2D heights = (IntDataMap2D)Need(this.regionHeights.Invoke(manager, [ChunksApart, map, chunkX, chunkZ, this.chunksInRegion, ratio]), "generateRegionMap");
        for (int i = 0; i < map.Data.Length; i++)
            map.Data[i] = write(map.Data[i], heights.Data[i]);
    }

    public void Dispose() => this.chunk.Dispose();

    private static object Field(object of, string name) => Need(of.GetType().GetField(name, Any)?.GetValue(of), name);

    private static T Need<T>(T? value, string name)
        where T : class
        => value ?? throw new MissingMemberException("Alpine Story", name);
}
