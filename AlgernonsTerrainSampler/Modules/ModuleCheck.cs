#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Vintagestory.API.Datastructures;
using Vintagestory.ServerMods;

namespace AlgernonsTerrainSampler.Modules;

/// <summary>
/// Tests a module's answers against the rules every module keeps (<see cref="WorldTerrain"/>), without a running game: for
/// the unit tests of whoever writes one, and behind <c>/terrainsampler modulecheck</c>. Whether the answers are the world's
/// land is another question, which only generated chunks can answer (<see cref="WorldCheck"/>).
/// </summary>
/// <example>
/// <code>
/// IReadOnlyList&lt;ModuleCheck.Finding&gt; findings = ModuleCheck.Run(new HillsTerrain(seed: 1), new ModuleCheck.World());
/// Assert.DoesNotContain(findings, finding => finding.Result == ModuleCheck.Result.Failed);
/// </code>
/// </example>
public static class ModuleCheck
{
    private const int Threads = 4;

    /// <summary>Above these a finding is a warning: a tile is 16,641 columns, and players wait for hundreds of them.</summary>
    private const double SlowMicroseconds = 100;
    private const double MuchGarbage = 256;

    public enum Result
    {
        Passed,
        Warning,
        Failed,
    }

    /// <summary>What one check came to.</summary>
    public sealed record Finding(Result Result, string Check, string Detail)
    {
        public override string ToString() => $"{this.Result}: {this.Check}: {this.Detail}";
    }

    /// <summary>The world the module is asked about: the size of an ordinary one unless told otherwise.</summary>
    public sealed record World(int MapSizeX = 1024000, int MapSizeY = 256, int MapSizeZ = 1024000, int RegionSize = 512)
    {
        /// <summary>The columns round which it is asked; by default the middle of the map, two far places and its corners.</summary>
        public IReadOnlyList<(int X, int Z)>? Around { get; init; }
    }

    /// <summary>Every check that fits the parts the module has.</summary>
    public static IReadOnlyList<Finding> Run(WorldTerrain terrain, World world)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        ArgumentNullException.ThrowIfNull(world);
        List<Finding> findings = [];
        CheckFingerprint(terrain, findings);
        if (Asks(terrain))
            CheckColumns(terrain, world, findings);
        if (terrain is IPaintsMaps painter)
            CheckPainting(painter, world, findings);
        if (findings.Count == 1 && !terrain.KnowsTheLand && terrain is not (IChangesGenTerra or IMakesMaps))
            findings.Add(new(Result.Failed, "parts", "it has none of the parts a mod can have in a world's land, and does not say that the land is the game's"));
        return findings;
    }

    private static bool Asks(WorldTerrain terrain) => terrain is IBuildsLand or IReshapesLand or INamesRock or ICutsRivers or ISamplesColumns;

    private static void CheckFingerprint(WorldTerrain terrain, List<Finding> findings)
    {
        string first = terrain.Fingerprint, second = terrain.Fingerprint;
        findings.Add(string.IsNullOrWhiteSpace(first) ? new(Result.Failed, "fingerprint", "it is empty")
            : first != second ? new(Result.Failed, "fingerprint", $"it changed from one look to the next, from \"{first}\" to \"{second}\"")
            : new(Result.Passed, "fingerprint", first.Length > 80 ? first[..80] + "..." : first));
    }

    // All that a module says of one column.
    private readonly record struct Answer(int Height, int Reshaped, string? Rock, RiverColumn River, int Shore, TerrainColumnSample? Whole);

    private static Answer Ask(WorldTerrain terrain, int x, int z)
    {
        const int Plain = 130;
        TerrainColumnSample? whole = (terrain as ISamplesColumns)?.Sample(x, z);
        int height = (terrain as IBuildsLand)?.Height(x, z) ?? (terrain as ISamplesColumns)?.Height(x, z) ?? Plain;
        int reshaped = (terrain as IReshapesLand)?.Reshape(x, z, height) ?? height;
        string? rock = (terrain as INamesRock)?.TopRock(x, z, reshaped);
        if (terrain is not ICutsRivers rivers)
            return new(height, reshaped, rock, default, reshaped, whole);

        RiverColumn river = rivers.ForChunk(x / Mapping.CHUNK_SIZE, z / Mapping.CHUNK_SIZE).At(x, z);
        return new(height, reshaped, rock, river, rivers.Shore(river, x, z, height), whole);
    }

    private static void CheckColumns(WorldTerrain terrain, World world, List<Finding> findings)
    {
        (int X, int Z)[] columns = [.. Columns(world)];
        Answer[] answers = new Answer[columns.Length];
        int at = 0;
        try
        {
            for (; at < columns.Length; at++)
                answers[at] = Ask(terrain, columns[at].X, columns[at].Z);
        }
        catch (Exception ex)
        {
            findings.Add(new(Result.Failed, "every column", $"it threw at {Place(columns[at])}: {ex.Message}"));
            return;
        }

        findings.Add(new(Result.Passed, "every column", string.Create(CultureInfo.InvariantCulture, $"answers for all {columns.Length} asked, the corners of the map among them")));

        int bad = Array.FindIndex(answers, answer => answer.Height < 1 || answer.Height > world.MapSizeY - 2 || answer.Shore < 1 || answer.Shore > world.MapSizeY - 2);
        findings.Add(bad >= 0
            ? new(Result.Failed, "heights", $"{answers[bad].Shore} at {Place(columns[bad])} is not between 1 and {world.MapSizeY - 2}")
            : new(Result.Passed, "heights", string.Create(CultureInfo.InvariantCulture, $"from {answers.Min(a => a.Shore)} to {answers.Max(a => a.Shore)}")));

        // Another order, so that anything carried from one column to the next shows.
        int[] order = [.. Enumerable.Range(0, columns.Length)];
        new Random(1).Shuffle(order);
        int differs = Array.FindIndex(order, i => !Ask(terrain, columns[i].X, columns[i].Z).Equals(answers[i]));
        findings.Add(differs >= 0
            ? new(Result.Failed, "any order", $"{Place(columns[order[differs]])} gave another answer when the columns were asked in another order")
            : new(Result.Passed, "any order", "the same answers in another order"));

        if (terrain.AnyThread)
            CheckThreads(terrain, columns, answers, findings);
        else
            findings.Add(new(Result.Warning, "any thread", "it may only be asked on the server's main thread, so far terrain comes in slowly: some ten tiles a minute"));

        CheckCost(terrain, columns, findings);
    }

    private static void CheckThreads(WorldTerrain terrain, (int X, int Z)[] columns, Answer[] answers, List<Finding> findings)
    {
        string? wrong = null;
        using Barrier together = new(Threads);
        Thread[] threads = [.. Enumerable.Range(0, Threads).Select(n => new Thread(() =>
        {
            int[] order = [.. Enumerable.Range(0, columns.Length)];
            new Random(n + 2).Shuffle(order);
            together.SignalAndWait();
            foreach (int i in order)
            {
                if (Volatile.Read(ref wrong) != null)
                    return;

                try
                {
                    if (!Ask(terrain, columns[i].X, columns[i].Z).Equals(answers[i]))
                        _ = Interlocked.CompareExchange(ref wrong, $"{Place(columns[i])} gave another answer while {Threads} threads asked at once", null);
                }
                catch (Exception ex)
                {
                    _ = Interlocked.CompareExchange(ref wrong, $"it threw at {Place(columns[i])} while {Threads} threads asked at once: {ex.Message}", null);
                }
            }
        }))];
        foreach (Thread thread in threads)
            thread.Start();
        foreach (Thread thread in threads)
            thread.Join();
        findings.Add(wrong != null ? new(Result.Failed, "any thread", wrong) : new(Result.Passed, "any thread", $"the same answers to {Threads} threads at once"));
    }

    // In the order a tile has them, once everything it keeps is made.
    private static void CheckCost(WorldTerrain terrain, (int X, int Z)[] columns, List<Finding> findings)
    {
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch timer = Stopwatch.StartNew();
        foreach ((int x, int z) in columns)
            _ = Ask(terrain, x, z);
        double microseconds = timer.Elapsed.TotalMicroseconds / columns.Length;
        double garbage = (double)(GC.GetAllocatedBytesForCurrentThread() - bytes) / columns.Length;
        findings.Add(new(
            microseconds > SlowMicroseconds ? Result.Warning : Result.Passed,
            "speed",
            string.Create(CultureInfo.InvariantCulture, $"{microseconds:F1} microseconds a column, {microseconds * 16641 / 1e6:F2} s a tile{(microseconds > SlowMicroseconds ? $"; under {SlowMicroseconds:F0} is good" : "")}")));
        findings.Add(new(
            garbage > MuchGarbage ? Result.Warning : Result.Passed,
            "garbage",
            string.Create(CultureInfo.InvariantCulture, $"{garbage:F0} bytes a column{(garbage > MuchGarbage ? $"; under {MuchGarbage:F0} is good, because the whole server stops while it is cleared up" : "")}")));
    }

    private static void CheckPainting(IPaintsMaps painter, World world, List<Finding> findings)
    {
        (int X, int Z) middle = (world.MapSizeX / 2 / world.RegionSize, world.MapSizeZ / 2 / world.RegionSize);
        foreach (RegionMapKind kind in Enum.GetValues<RegionMapKind>())
        {
            foreach ((int x, int z) in ((int, int)[])[middle, (middle.X + 5, middle.Z - 3), (0, 0)])
            {
                IntDataMap2D first = Blank(kind, world.RegionSize), second = Blank(kind, world.RegionSize);
                int size = first.Size, length = first.Data.Length;
                try
                {
                    painter.Paint(kind, first, x, z);
                    painter.Paint(kind, second, x, z);
                }
                catch (Exception ex)
                {
                    findings.Add(new(Result.Failed, "painting", $"it threw at the {Name(kind)} map of region {x}, {z}: {ex.Message}"));
                    return;
                }

                if (first.Size != size || first.Data.Length != length)
                {
                    findings.Add(new(Result.Failed, "painting", $"it gave the {Name(kind)} map of region {x}, {z} another size"));
                    return;
                }

                if (!first.Data.AsSpan().SequenceEqual(second.Data))
                {
                    findings.Add(new(Result.Failed, "painting", $"the {Name(kind)} map of region {x}, {z} came out differently the second time"));
                    return;
                }
            }
        }

        findings.Add(new(Result.Passed, "painting", "every map the same twice"));
    }

    // A map of the size and padding the region has, with nothing but zeros in it.
    private static IntDataMap2D Blank(RegionMapKind kind, int regionSize)
    {
        (int scale, int padding) = kind switch
        {
            RegionMapKind.Climate => (TerraGenConfig.climateMapScale, 2),
            RegionMapKind.Upheaval => (TerraGenConfig.climateMapScale, 3),
            RegionMapKind.Ocean => (TerraGenConfig.oceanMapScale, 5),
            RegionMapKind.Landform => (TerraGenConfig.landformMapScale, TerraGenConfig.landformMapPadding),
            RegionMapKind.Provinces => (TerraGenConfig.geoProvMapScale, TerraGenConfig.geoProvMapPadding),
            RegionMapKind.Forest => (TerraGenConfig.forestMapScale, 0),
            _ => (TerraGenConfig.shrubMapScale, 0),
        };
        bool density = kind is RegionMapKind.Forest or RegionMapKind.Shrubs;
        int size = (regionSize / scale) + (density ? 1 : 2 * padding);
        return new IntDataMap2D { Data = new int[size * size], Size = size, TopLeftPadding = padding, BottomRightPadding = density ? 1 : padding };
    }

    // Squares of columns, close together and a few blocks apart, and the corners of the map.
    private static IEnumerable<(int X, int Z)> Columns(World world)
    {
        const int Side = 24;
        int middleX = world.MapSizeX / 2, middleZ = world.MapSizeZ / 2;
        IReadOnlyList<(int X, int Z)> places = world.Around ?? [(middleX, middleZ), (middleX + (world.MapSizeX / 9), middleZ), (middleX - (world.MapSizeX / 7), middleZ + (world.MapSizeZ / 5))];
        foreach ((int px, int pz) in places)
        {
            foreach (int step in (int[])[1, 13])
            {
                for (int z = 0; z < Side; z++)
                {
                    for (int x = 0; x < Side; x++)
                        yield return (Math.Clamp(px + (x * step), 0, world.MapSizeX - 1), Math.Clamp(pz + (z * step), 0, world.MapSizeZ - 1));
                }
            }
        }

        yield return (0, 0);
        yield return (world.MapSizeX - 1, 0);
        yield return (0, world.MapSizeZ - 1);
        yield return (world.MapSizeX - 1, world.MapSizeZ - 1);
    }

    private static string Name(RegionMapKind kind) => kind.ToString().ToLowerInvariant();

    private static string Place((int X, int Z) column) => string.Create(CultureInfo.InvariantCulture, $"column {column.X}, {column.Z}");
}
