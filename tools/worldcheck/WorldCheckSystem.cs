using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AlgernonsTerrainSampler;
using AlgernonsTerrainSampler.Modules;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace SamplerWorldCheck;

/// <summary>
/// On a server with no players: has four squares of chunks made, compares the sampler with every column of them, runs each
/// module past the rules, and stops the server. What it finds goes to the log, marked <c>[worldcheck]</c>.
/// </summary>
/// <remarks>
/// <c>SAMPLER_WORLDCHECK_DUMP=file</c> writes the sampler's answers for a spread of columns as well, all of each, one line a
/// column: two builds of the sampler that should not differ are compared by it.
/// </remarks>
public sealed class WorldCheckSystem : ModSystem
{
    private const int TimeoutMs = 10 * 60 * 1000;

    // In chunks from the middle of the map, far enough apart for each to have another landform and climate.
    private static readonly (string Name, int X, int Z)[] Squares = [("middle", 0, 0), ("east", 80, 0), ("south", 0, 80), ("north-west", -80, -80)];

    private ICoreServerAPI api = null!;
    private (string Name, (int X, int Z)[] Chunks)[] squares = [];
    private long started;
    private long listener;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api)
    {
        this.api = api;
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, this.Begin);
    }

    private void Log(string line) => this.api.Logger.Notification("[worldcheck] {0}", line);

    private void Begin()
    {
        IWorldManagerAPI world = this.api.WorldManager;
        int radius = int.TryParse(Environment.GetEnvironmentVariable("SAMPLER_WORLDCHECK_RADIUS"), CultureInfo.InvariantCulture, out int asked) ? asked : 2;
        this.Log(string.Create(CultureInfo.InvariantCulture, $"game {GameVersion.OverallVersion}, seed {world.Seed}, map {world.MapSizeX} x {world.MapSizeY} x {world.MapSizeZ}, sampler {this.api.ModLoader.GetMod("algernonsterrainsampler").Info.Version}"));
        int middleX = world.MapSizeX / 2 / GlobalConstants.ChunkSize, middleZ = world.MapSizeZ / 2 / GlobalConstants.ChunkSize;
        this.squares = [.. Squares.Select(square => (square.Name, WorldCheck.Around(middleX + square.X, middleZ + square.Z, radius).ToArray()))];
        foreach ((int x, int z) in this.squares.SelectMany(square => square.Chunks))
            world.LoadChunkColumnPriority(x, z, new ChunkLoadOptions { KeepLoaded = true });

        this.started = Environment.TickCount64;
        this.listener = this.api.Event.RegisterGameTickListener(_ => this.Poll(), 500);
    }

    private void Poll()
    {
        (int X, int Z)[] all = [.. this.squares.SelectMany(square => square.Chunks)];
        int done = all.Count(chunk => this.api.WorldManager.GetMapChunk(chunk.X, chunk.Z)?.CurrentPass == EnumWorldGenPass.Done);
        bool late = Environment.TickCount64 - this.started > TimeoutMs;
        if (done < all.Length && !late)
            return;

        this.api.Event.UnregisterGameTickListener(this.listener);
        this.Log(string.Create(CultureInfo.InvariantCulture, $"{done} of {all.Length} chunk columns made in {(Environment.TickCount64 - this.started) / 1000} s{(late ? ", which is all there was time for" : "")}"));
        try
        {
            this.Compare();
        }
        catch (Exception ex)
        {
            this.Log($"FAILED: {ex}");
        }

        this.api.Server.ShutDown();
    }

    private void Compare()
    {
        TerrainSamplerMod sampler = this.api.ModLoader.GetModSystem<TerrainSamplerMod>();
        bool good = true;
        foreach ((string name, WorldTerrain terrain) in this.api.ModLoader.GetModSystem<TerrainModules>().Followed)
        {
            this.Log($"{name}: {TerrainModules.Describe(terrain)}");
            foreach (ModuleCheck.Finding finding in ModuleCheck.Run(terrain, this.World()))
            {
                good &= finding.Result != ModuleCheck.Result.Failed;
                this.Log($"  {finding}");
            }
        }

        foreach ((string name, (int X, int Z)[] chunks) in this.squares)
        {
            WorldCheck.Heights heights = WorldCheck.CompareHeights(this.api, (x, z) => sampler.SampleColumnOrThrow(new WorldMapCoordinate(x, z)).Height, chunks);
            WorldCheck.Rocks rocks = WorldCheck.CompareRocks(this.api, (x, z) => sampler.SampleColumnOrThrow(new WorldMapCoordinate(x, z)).TopRock, chunks);
            good &= heights.Good;
            this.Log($"{name}: heights: {heights}");
            this.Log($"{name}: top rock: {rocks}");
        }

        this.WriteColumns(sampler);
        if (Environment.GetEnvironmentVariable("SAMPLER_WORLDCHECK_DUMP") is { Length: > 0 } file)
            this.Dump(sampler, file);
        this.Log(good ? "RESULT: good" : "RESULT: not good");
    }

    // Every column with both heights, to look into an error by.
    private void WriteColumns(TerrainSamplerMod sampler)
    {
        string file = Path.Combine(GamePaths.DataPath, "columns.csv");
        using StreamWriter to = new(file);
        to.WriteLine("square,x,z,sampled,world");
        foreach ((string name, (int X, int Z)[] chunks) in this.squares)
        {
            foreach ((int cx, int cz) in chunks)
            {
                if (this.api.WorldManager.GetMapChunk(cx, cz)?.WorldGenTerrainHeightMap is not { } heights)
                    continue;

                for (int at = 0; at < heights.Length; at++)
                {
                    int x = (cx * GlobalConstants.ChunkSize) + (at % GlobalConstants.ChunkSize), z = (cz * GlobalConstants.ChunkSize) + (at / GlobalConstants.ChunkSize);
                    to.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name},{x},{z},{sampler.SampleColumnOrThrow(new WorldMapCoordinate(x, z)).Height},{heights[at]}"));
                }
            }
        }
    }

    private ModuleCheck.World World()
    {
        IWorldManagerAPI world = this.api.WorldManager;
        return new ModuleCheck.World(world.MapSizeX, world.MapSizeY, world.MapSizeZ, world.RegionSize);
    }

    private void Dump(TerrainSamplerMod sampler, string file)
    {
        IWorldManagerAPI world = this.api.WorldManager;
        using StreamWriter to = new(file);
        foreach ((int dx, int dz, int step) in ((int, int, int)[])[(0, 0, 1), (2000, -3000, 7), (0, 0, 97), (-61000, 40000, 97)])
        {
            for (int z = 0; z < 130; z++)
            {
                for (int x = 0; x < 130; x++)
                {
                    int wx = (world.MapSizeX / 2) + dx + (x * step), wz = (world.MapSizeZ / 2) + dz + (z * step);
                    to.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{wx} {wz} {sampler.SampleColumnWithTopRock(wx, wz)}"));
                }
            }
        }

        this.Log($"answers written to {file}");
    }
}
