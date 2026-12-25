#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace AlgernonsTerrainSampler.Modules;

/// <summary>
/// Compares what the sampler answers with the chunks the world has generated: the test that a mod is followed rightly.
/// Behind <c>/terrainsampler heightcheck</c> and the headless check in <c>tools/worldcheck</c>.
/// </summary>
public static class WorldCheck
{
    /// <summary>How the heights of some chunks compare. An error is the sampled height less the world's.</summary>
    public sealed record Heights(int Chunks, int Columns, int Exact, int WithinOne, int WithinThree, int Worst, double Mean, double Bias, (int X, int Z) WorstAt)
    {
        /// <summary>A module is good from 99 of 100 columns within a block: caves that open to the sky, and the few things worldgen does by chance, are the rest.</summary>
        public bool Good => this.Columns > 0 && this.WithinOne >= this.Columns * 0.99;

        public override string ToString() => this.Columns == 0
            ? "no generated chunks to compare with"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{this.Chunks} chunks, {this.Columns} columns: {100.0 * this.Exact / this.Columns:F2} % exact, {100.0 * this.WithinOne / this.Columns:F2} % within 1 block, {100.0 * this.WithinThree / this.Columns:F2} % within 3; mean error {this.Mean:F3}, bias {this.Bias:F3}, worst {this.Worst} at {this.WorstAt.X}, {this.WorstAt.Z}");
    }

    /// <summary>The heights of these chunk columns, those of them that are generated, against <paramref name="sampled"/>. On the main thread.</summary>
    public static Heights CompareHeights(ICoreServerAPI api, System.Func<int, int, int> sampled, IEnumerable<(int X, int Z)> chunks)
    {
        const int Size = Mapping.CHUNK_SIZE;
        int seen = 0, columns = 0, exact = 0, one = 0, three = 0, worst = 0;
        long sum = 0, signed = 0;
        (int X, int Z) worstAt = default;
        foreach ((int cx, int cz) in chunks)
        {
            if (api.WorldManager.GetMapChunk(cx, cz) is not { WorldGenTerrainHeightMap: { } heights } chunk || chunk.CurrentPass < EnumWorldGenPass.Vegetation)
                continue;

            seen++;
            for (int at = 0; at < Size * Size; at++)
            {
                int x = (cx * Size) + (at % Size), z = (cz * Size) + (at / Size);
                int error = sampled(x, z) - heights[at], off = Math.Abs(error);
                columns++;
                sum += off;
                signed += error;
                exact += off == 0 ? 1 : 0;
                one += off <= 1 ? 1 : 0;
                three += off <= 3 ? 1 : 0;
                if (off > worst)
                    (worst, worstAt) = (off, (x, z));
            }
        }

        return new Heights(seen, columns, exact, one, three, worst, columns == 0 ? 0 : (double)sum / columns, columns == 0 ? 0 : (double)signed / columns, worstAt);
    }

    /// <summary>How the rock at the top of some chunks compares.</summary>
    public sealed record Rocks(int Columns, int Right, string? WrongAt)
    {
        public override string ToString() => this.Columns == 0
            ? "no chunks that say their top rock"
            : string.Create(CultureInfo.InvariantCulture, $"{100.0 * this.Right / this.Columns:F2} % right of {this.Columns}{(this.WrongAt == null ? "" : "; for one, " + this.WrongAt)}");
    }

    /// <summary>The top rock of these chunk columns, those of them that are generated, against <paramref name="sampled"/>. On the main thread.</summary>
    public static Rocks CompareRocks(ICoreServerAPI api, System.Func<int, int, string> sampled, IEnumerable<(int X, int Z)> chunks)
    {
        const int Size = Mapping.CHUNK_SIZE;
        int columns = 0, right = 0;
        string? wrong = null;
        foreach ((int cx, int cz) in chunks)
        {
            if (api.WorldManager.GetMapChunk(cx, cz) is not { TopRockIdMap: { } rocks } chunk || chunk.CurrentPass < EnumWorldGenPass.Vegetation)
                continue;

            for (int at = 0; at < Size * Size; at++)
            {
                if (rocks[at] <= 0)
                    continue;

                int x = (cx * Size) + (at % Size), z = (cz * Size) + (at / Size);
                string there = api.World.Blocks[rocks[at]].Code?.ToString() ?? "", answer = sampled(x, z);
                columns++;
                if (answer == there)
                    right++;
                else
                    wrong ??= string.Create(CultureInfo.InvariantCulture, $"{answer} for {there} at {x}, {z}");
            }
        }

        return new Rocks(columns, right, wrong);
    }

    /// <summary>The chunk columns within <paramref name="radius"/> of one.</summary>
    public static IEnumerable<(int X, int Z)> Around(int chunkX, int chunkZ, int radius)
        => from z in Enumerable.Range(chunkZ - radius, (2 * radius) + 1)
           from x in Enumerable.Range(chunkX - radius, (2 * radius) + 1)
           select (x, z);
}
