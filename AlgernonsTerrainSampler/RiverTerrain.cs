#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AlgernonsTerrainSampler.Terrain;
using ModSystem = Vintagestory.API.Common.ModSystem;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using static AlgernonsTerrainSampler.Mapping;

namespace AlgernonsTerrainSampler;

/// <summary>What a river does to one column. The default is none.</summary>
public readonly record struct RiverColumn(LandformVariant? Landform, float Valley, bool Carved, int Bed, float Roof, float SeaFloorKept)
{
    /// <summary>Whether <paramref name="posY"/> is in the river's channel, where no ground is left.</summary>
    public bool IsChannel(int posY) => this.Carved && posY > this.Bed && posY < this.Roof;
}

/// <summary>
/// The rivers and valleys of the Rivers and RiverGen mods, for the sampler to put in its heights as they do. Both replace
/// vanilla's <c>GenTerra</c> with one that is the same but for these: near a river the land is drawn towards a river
/// landform, upheaval fades, and the river's channel is cut out.
/// </summary>
/// <remarks>
/// <para>
/// Where the rivers run is asked of the mod's own classes, in regions of 32,768 blocks. One the world generator has made
/// is used as it is; it does not change. The sampler never has the mod make one, though, because making one reads the game's ocean generator, which is not
/// thread safe, and Rivers takes the list of places forced to be land out of it for the duration: from another thread that
/// could change the world. So a region is made with a stand-in for the game's API whose <c>GenMaps</c> holds an ocean
/// generator of the sampler's own.
/// </para>
/// <para>
/// Rivers also keeps each region's oceans on disk. Those are read from a copy, so that a region made before some setting
/// changed is the same here, and never written where the mod keeps them.
/// </para>
/// </remarks>
public abstract class RiverTerrain
{
    private const int RegionsKept = 32;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private readonly RegionCache<object> regions = new(RegionsKept);
    private readonly LandformVariant landform;
    private readonly dynamic valleyNoise;
    private readonly int seaLevel = TerraGenConfig.seaLevel;
    private readonly int aboveSeaLevel;
    private readonly int bankTop;
    private readonly float topFactor;

    private protected RiverTerrain(ICoreServerAPI api, object config, object valleyNoise, LandformVariant landform)
    {
        dynamic settings = config;
        this.valleyNoise = valleyNoise;
        this.landform = landform;
        this.ValleyWidth = (double)settings.maxValleyWidth;
        this.aboveSeaLevel = api.WorldManager.MapSizeY - this.seaLevel;
        this.bankTop = this.seaLevel + (int)settings.heightBoost;
        this.topFactor = (float)settings.topFactor;
        this.Fingerprint = config.GetType().Assembly.GetName().Name + JsonSerializer.Serialize(config, config.GetType(), new JsonSerializerOptions { IncludeFields = true });
    }

    /// <summary>The mod and its settings, for the tile cache's identity.</summary>
    public string Fingerprint { get; }

    private protected double ValleyWidth { get; }

    /// <summary>For this world, or null without either mod, or when another mod has taken the terrain over from Rivers.</summary>
    public static RiverTerrain? TryCreate(ICoreServerAPI api, LandformsWorldProperty landforms)
    {
        foreach ((string system, Func<Assembly, RiverTerrain?> make) in new (string, Func<Assembly, RiverTerrain?>)[]
                 {
                     ("Rivers.RiversMod", assembly => Rivers.Create(api, assembly)),
                     ("RiverGen.RiverGenMod", assembly => RiverGen.Create(api, assembly, landforms)),
                 })
        {
            ModSystem? mod = api.ModLoader.GetModSystem(system);
            if (mod == null)
                continue;

            try
            {
                return make(mod.GetType().Assembly);
            }
            catch (Exception ex)
            {
                api.Logger.Warning("AlgernonsTerrainSampler: this version of {0} is not one the sampler knows, so heights near rivers will not match the world's: {1}", system, ex);
                return null;
            }
        }

        return null;
    }

    /// <summary>The rivers that reach one chunk.</summary>
    public sealed class Chunk
    {
        private readonly RiverTerrain rivers;
        private readonly Func<int, int, (double Distance, double Bank)>? nearest;

        internal Chunk(RiverTerrain rivers, Func<int, int, (double Distance, double Bank)>? nearest)
        {
            this.rivers = rivers;
            this.nearest = nearest;
        }

        public RiverColumn At(int x, int z)
        {
            if (this.nearest == null)
                return default;

            (double distance, double bank) = this.nearest(x, z);
            if (distance >= this.rivers.ValleyWidth && distance > 10)
                return default;

            float land = 1f;
            if (distance < this.rivers.ValleyWidth)
            {
                double open = Math.Max(0.02, this.rivers.Openness(Math.Clamp((double)(float)this.rivers.valleyNoise.GetNoise(x, z) * this.rivers.NoiseExpansion, -1.0, 1.0)));
                if (open < 1.0)
                {
                    land = (float)(open + ((1.0 - open) * (distance / this.rivers.ValleyWidth)));
                    land *= land;
                }
            }

            int depth = (int)(bank * this.rivers.aboveSeaLevel);
            ushort whole = (ushort)distance;
            return new RiverColumn(
                this.rivers.landform,
                1f - land,
                distance <= 0,
                this.rivers.bankTop - depth,
                this.rivers.bankTop + (depth * this.rivers.topFactor),
                whole >= 10 ? 1f : whole / 10f);
        }
    }

    /// <summary>The rivers near a chunk. Safe from any thread.</summary>
    public Chunk ForChunk(int chunkX, int chunkZ)
    {
        int size = this.ChunksInRegion;
        (int x, int z) = (chunkX / size, chunkZ / size);
        return new Chunk(this, this.Nearest(this.regions.GetOrAdd(x, z, () => this.GameRegion(x, z) ?? this.MakeRegion(x, z)), chunkX, chunkZ));
    }

    private protected abstract int ChunksInRegion { get; }

    private protected abstract double NoiseExpansion { get; }

    /// <summary>How much of the land is left at a river, from the valley noise in -1 to 1.</summary>
    private protected abstract double Openness(double noise);

    private protected abstract object MakeRegion(int regionX, int regionZ);

    /// <summary>The region if the world generator has made it already: making one can take half a minute.</summary>
    private protected abstract object? GameRegion(int regionX, int regionZ);

    /// <summary>The distance to the nearest river and how deep it is there, by world position; null when none is near.</summary>
    private protected abstract Func<int, int, (double Distance, double Bank)>? Nearest(object region, int chunkX, int chunkZ);

    private static Type Need(Assembly assembly, string name) => assembly.GetType(name) ?? throw new TypeLoadException(name);

    private static object Config(Assembly assembly, string name)
        => Need(assembly, name).GetProperty("Loaded", Any)?.GetValue(null) ?? throw new MissingMemberException(name, "Loaded");

    /// <summary>Rivers 5.</summary>
    private sealed class Rivers : RiverTerrain
    {
        private readonly ICoreServerAPI api;
        private readonly Type region;
        private readonly dynamic generator;
        private readonly IDictionary? gameRegions;
        private readonly double strengthMin;
        private readonly double strengthMax;

        private Rivers(ICoreServerAPI api, Assembly mod, object config, object valleyNoise, LandformVariant landform)
            : base(api, config, valleyNoise, landform)
        {
            dynamic settings = config;
            this.api = api;
            this.region = Need(mod, "Rivers.RiverRegion");
            this.gameRegions = mod.GetType("Rivers.RiverRegionCache")?.GetField("regions", Any)?.GetValue(null) as IDictionary;
            this.generator = Activator.CreateInstance(Need(mod, "Rivers.RiverGenerator"), api)!;
            this.ChunksInRegion = (int)settings.ChunksInRegion;
            this.NoiseExpansion = (float)settings.noiseExpansion;
            this.strengthMin = 1f - (float)settings.valleyStrengthMin;
            this.strengthMax = 1f - (float)settings.valleyStrengthMax;
        }

        private protected override int ChunksInRegion { get; }

        private protected override double NoiseExpansion { get; }

        public static Rivers? Create(ICoreServerAPI api, Assembly mod)
        {
            Type rivers = Need(mod, "Rivers.RiversApi");
            if (rivers.GetProperty("TurnOffGeneration", Any)?.GetValue(null) is true)
                return null;

            object valleyNoise = rivers.GetField("valleyNoise", Any)?.GetValue(null) ?? throw new MissingFieldException("RiversApi", "valleyNoise");
            object instance = rivers.GetProperty("Instance", Any)?.GetValue(null) ?? throw new MissingMemberException("RiversApi", "Instance");
            LandformVariant landform = (LandformVariant)((dynamic)instance).CreateRiverVariant();
            return new Rivers(api, mod, Config(mod, "Rivers.RiverConfig"), valleyNoise, landform);
        }

        private protected override object? GameRegion(int regionX, int regionZ)
        {
            dynamic? region = this.gameRegions?[(regionX, regionZ)];
            return region?.IsValueCreated == true ? region!.Value : null;
        }

        private protected override double Openness(double noise)
            => this.strengthMin + ((this.strengthMax - this.strengthMin) * ((noise + 1.0) / 2.0));

        private protected override object MakeRegion(int regionX, int regionZ)
        {
            string file = $"{regionX}_{regionZ}.bin";
            string saved = Path.Combine(GamePaths.DataPath, "RiverCache", this.api.World.SavegameIdentifier, file);
            DirectoryInfo own = Directory.CreateTempSubdirectory("terrainsampler-rivers-");
            try
            {
                if (File.Exists(saved))
                    File.Copy(saved, Path.Combine(own.FullName, file));

                // Path.Combine with a rooted path is that path, so the region keeps its file in the folder given here.
                return Activator.CreateInstance(this.region, StandInApi.Create(this.api, own.FullName), regionX, regionZ)!;
            }
            finally
            {
                own.Delete(recursive: true);
            }
        }

        private protected override Func<int, int, (double Distance, double Bank)>? Nearest(object region, int chunkX, int chunkZ)
        {
            dynamic rivers = region;
            dynamic segments = rivers.GetSegmentsNearChunk(chunkX, chunkZ);
            if (segments.Length == 0)
                return null;

            dynamic start = rivers.GlobalRegionStart;
            double startX = start.X, startZ = start.Y;
            return (x, z) =>
            {
                dynamic sample = this.generator.SampleRiver(segments, x - startX, z - startZ);
                return ((double)sample.riverDistance, (double)sample.bankFactor);
            };
        }
    }

    /// <summary>RiverGen 1, by which Rivers was replaced.</summary>
    private sealed class RiverGen : RiverTerrain
    {
        private const int ChunkSize = 32;

        private readonly ICoreServerAPI api;
        private readonly Type plate;
        private readonly Type segment;
        private readonly dynamic generator;
        private readonly Func<dynamic, dynamic, dynamic, double> distanceToLine;

        private RiverGen(ICoreServerAPI api, Assembly mod, object config, object valleyNoise, LandformVariant landform)
            : base(api, config, valleyNoise, landform)
        {
            dynamic settings = config;
            this.api = api;
            this.plate = Need(mod, "RiverGen.TectonicPlate");
            this.segment = Need(mod, "RiverGen.RiverSegment");
            this.generator = Activator.CreateInstance(Need(mod, "RiverGen.RiverGenerator"), api)!;
            this.ChunksInRegion = (int)settings.zoneSize * (int)settings.zonesInPlate / ChunkSize;
            this.distanceToLine = Need(mod, "RiverGen.RiverMath").GetMethod("DistanceToLine", Any)!
                .CreateDelegate<Func<Vintagestory.API.MathTools.Vec2d, Vintagestory.API.MathTools.Vec2d, Vintagestory.API.MathTools.Vec2d, double>>() is { } distance
                ? (point, from, to) => distance(point, from, to)
                : throw new MissingMethodException("RiverMath", "DistanceToLine");
        }

        private protected override int ChunksInRegion { get; }

        private protected override double NoiseExpansion => 2.0;

        public static RiverGen Create(ICoreServerAPI api, Assembly mod, LandformsWorldProperty landforms)
        {
            ModSystem terra = api.ModLoader.GetModSystem("RiverGen.NewGenTerra") ?? throw new TypeLoadException("RiverGen.NewGenTerra");
            object valleyNoise = terra.GetType().GetField("valleyNoise", Any)?.GetValue(terra) ?? throw new MissingFieldException("NewGenTerra", "valleyNoise");
            LandformVariant landform = landforms.LandFormsByIndex.First(variant => variant.Code.Path == "riverlandform");

            // Its GenTerra moves this landform's key positions and then asks LandformVariant to work them out again, but looks
            // for a public method and vanilla's is private, so nothing happens: the landform stays as its asset has it.
            return new RiverGen(api, mod, Config(mod, "RiverGen.RiverConfig"), valleyNoise, landform);
        }

        private protected override double Openness(double noise) => (noise + 1.0) / 2.0;

        // The game's object cache is a plain dictionary its worldgen thread adds to; a look that fails only costs the time to
        // make the region again.
        private protected override object? GameRegion(int regionX, int regionZ)
        {
            try
            {
                return this.api.ObjectCache.TryGetValue($"{regionX}+{regionZ}", out object? region) && region?.GetType() == this.plate ? region : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private protected override object MakeRegion(int regionX, int regionZ)
            => Activator.CreateInstance(this.plate, StandInApi.Create(this.api, this.api.World.SavegameIdentifier), regionX, regionZ)!;

        private protected override Func<int, int, (double Distance, double Bank)>? Nearest(object region, int chunkX, int chunkZ)
        {
            // The rivers its GenTerra takes for a chunk: first by the chunk's middle, then by its corners. Which are taken
            // decides where a river ends, so this follows it.
            dynamic rivers = region;
            double left = chunkX % this.ChunksInRegion * ChunkSize, top = chunkZ % this.ChunksInRegion * ChunkSize;
            Vintagestory.API.MathTools.Vec2d middle = new(left + (ChunkSize / 2), top + (ChunkSize / 2));
            List<object> near = [];
            foreach (dynamic river in rivers.rivers)
            {
                if (middle.DistanceTo((Vintagestory.API.MathTools.Vec2d)river.startPos) > (double)river.radius)
                    continue;

                foreach (dynamic node in river.nodes)
                {
                    if (!(this.distanceToLine(middle, node.startPos, node.endPos) < this.ValleyWidth + 512.0))
                        continue;

                    foreach (dynamic part in node.segments)
                    {
                        if (this.distanceToLine(middle, part.startPos, part.endPos) < this.ValleyWidth + (double)part.riverNode.startSize + 128.0)
                            near.Add((object)part);
                    }
                }
            }

            if (near.Count == 0)
                return null;

            Array all = Array.CreateInstance(this.segment, near.Count);
            for (int i = 0; i < near.Count; i++)
                all.SetValue(near[i], i);

            dynamic valid = Activator.CreateInstance(typeof(List<>).MakeGenericType(this.segment))!;
            const double far = ChunkSize - 1;
            foreach ((double x, double z) in new[] { (0.0, 0.0), (far, 0.0), (0.0, far), (far, far) })
                this.generator.ValidateSegments((dynamic)all, this.ValleyWidth, left + x, top + z, valid);

            dynamic taken = valid.ToArray();
            if (taken.Length == 0)
                return null;

            return (x, z) =>
            {
                dynamic sample = this.generator.SampleRiver(taken, left + (x % ChunkSize), top + (z % ChunkSize));
                return ((double)sample.riverDistance, (double)sample.bankFactor);
            };
        }
    }

    /// <summary>
    /// The game's API as a river region sees it: the same but for <c>GenMaps</c>, which has an ocean generator of the
    /// sampler's own, and for the save's identifier, which names the folder Rivers keeps its regions in.
    /// </summary>
    public class StandInApi : DispatchProxy
    {
        private object target = null!;
        private GenMaps maps = null!;
        private string saveFolder = null!;

        internal static ICoreServerAPI Create(ICoreServerAPI api, string saveFolder)
        {
            GenMaps game = api.ModLoader.GetModSystem<GenMaps>();
            GenMaps maps = new()
            {
                noiseSizeOcean = api.WorldManager.RegionSize / TerraGenConfig.oceanMapScale,
                oceanGen = GenMapsSubstitutions.SamplerGenMaps.MakeOceanLayer(api, game),
            };
            return (ICoreServerAPI)Wrap(typeof(ICoreServerAPI), api, maps, saveFolder);
        }

        private static object Wrap(Type type, object target, GenMaps maps, string saveFolder)
        {
            StandInApi proxy = (StandInApi)DispatchProxy.Create(type, typeof(StandInApi));
            proxy.target = target;
            proxy.maps = maps;
            proxy.saveFolder = saveFolder;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_SavegameIdentifier")
                return this.saveFolder;

            if (method.Name == "GetModSystem" && method.IsGenericMethod && method.GetGenericArguments()[0] == typeof(GenMaps))
                return this.maps;

            try
            {
                object? result = method.Invoke(this.target, args);
                return result != null && method.Name is "get_ModLoader" or "get_World" ? Wrap(method.ReturnType, result!, this.maps, this.saveFolder) : result;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
