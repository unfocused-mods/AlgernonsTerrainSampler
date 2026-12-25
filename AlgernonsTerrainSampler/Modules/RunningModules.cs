#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Datastructures;

namespace AlgernonsTerrainSampler.Modules;

/// <summary>
/// The modules at work in the world, sorted by the parts they have in it. Made whole and never changed, so any thread can
/// read it: when the world's generators are started anew there is another.
/// </summary>
internal sealed class RunningModules
{
    public static readonly RunningModules None = new([], [], null);

    /// <param name="opened">The modules with something to do in this world, in their order.</param>
    /// <param name="unknown">The names of the mods whose module could not make sense of them.</param>
    /// <param name="warn">Told of two modules that want the same thing.</param>
    public RunningModules(IReadOnlyList<(string Name, WorldTerrain Terrain)> opened, IReadOnlyList<string> unknown, Action<string>? warn)
    {
        this.All = opened;
        this.Unknown = unknown;
        this.Land = Only<IBuildsLand>("build this world's land");
        this.Rivers = Only<ICutsRivers>("cut this world's rivers");
        this.GenTerra = Only<IChangesGenTerra>("change the game's generator");
        this.Columns = Only<ISamplesColumns>("answer for whole columns");
        this.Maps = Only<IMakesMaps>("make this world's maps");
        this.Reshapers = [.. opened.Select(module => module.Terrain).OfType<IReshapesLand>()];
        this.Painters = [.. opened.Select(module => module.Terrain).OfType<IPaintsMaps>()];
        this.Rocks = [.. opened.Select(module => module.Terrain).OfType<INamesRock>()];

        T? Only<T>(string what)
            where T : class
        {
            (string Name, WorldTerrain Terrain)[] can = [.. opened.Where(module => module.Terrain is T)];
            if (can.Length > 1)
                warn?.Invoke($"{string.Join(" and ", can.Select(module => module.Name))} all {what}. {can[0].Name} is followed, and the land may not be the world's.");
            return can.Length == 0 ? null : can[0].Terrain as T;
        }
    }

    public IReadOnlyList<(string Name, WorldTerrain Terrain)> All { get; }

    public IReadOnlyList<string> Unknown { get; }

    public IBuildsLand? Land { get; }

    public ICutsRivers? Rivers { get; }

    public IChangesGenTerra? GenTerra { get; }

    public ISamplesColumns? Columns { get; }

    public IMakesMaps? Maps { get; }

    public IReshapesLand[] Reshapers { get; }

    public IPaintsMaps[] Painters { get; }

    public INamesRock[] Rocks { get; }

    /// <summary>Whether a module answers for whoever builds the land in the game's place.</summary>
    public bool KnowTheLand => this.All.Any(module => module.Terrain.KnowsTheLand);

    /// <summary>The names of the modules that may only be asked on the main thread.</summary>
    public IReadOnlyList<string> MainThreadOnly => [.. this.All.Where(module => !module.Terrain.AnyThread).Select(module => module.Name)];

    /// <summary>The name of the module this is a part of.</summary>
    public string NameOf(object part) => this.All.FirstOrDefault(module => ReferenceEquals(module.Terrain, part)).Name ?? "a module";

    /// <summary>Each module and all its answers depend on, for the tile cache's identity.</summary>
    public string Fingerprint
        => string.Concat(this.All.Select(module => string.Create(CultureInfo.InvariantCulture, $"{module.Name.Length}:{module.Name}={module.Terrain.Fingerprint.Length}:{module.Terrain.Fingerprint};")));

    /// <summary>Has every module that paints do so, in order.</summary>
    public void Paint(RegionMapKind kind, IntDataMap2D map, int regionX, int regionZ)
    {
        foreach (IPaintsMaps painter in this.Painters)
            painter.Paint(kind, map, regionX, regionZ);
    }

    /// <summary>What a module does here, in words, for the log and the <c>modules</c> command.</summary>
    public static string PartsOf(WorldTerrain terrain)
    {
        List<string> parts = [];
        void Say<T>(string what)
        {
            if (terrain is T)
                parts.Add(what);
        }

        Say<ISamplesColumns>("answers for whole columns");
        Say<IBuildsLand>("builds the land");
        Say<ICutsRivers>("cuts rivers");
        Say<IChangesGenTerra>("changes the game's generator");
        Say<IReshapesLand>("reshapes the land");
        Say<IMakesMaps>("makes the region maps");
        Say<IPaintsMaps>("paints the region maps");
        Say<INamesRock>("names the rock");
        return parts.Count == 0 ? "leaves this world's land to the game" : string.Join(", ", parts);
    }
}
