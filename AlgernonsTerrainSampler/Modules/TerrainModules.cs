#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AlgernonsTerrainSampler.Supported;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace AlgernonsTerrainSampler.Modules;

/// <summary>
/// The modules the sampler has: its own (<see cref="SupportedMods"/>) and the ones other mods register. On the server.
/// </summary>
/// <example>
/// <code>
/// public override void StartServerSide(ICoreServerAPI api)
///     => api.ModLoader.GetModSystem&lt;TerrainModules&gt;().Register(new ExampleHillsModule());
/// </code>
/// </example>
public sealed class TerrainModules : ModSystem
{
    private readonly List<TerrainModule> modules = [];
    private ICoreServerAPI? api;
    private bool closedToMore;

    /// <summary>The modules at work in the world; none until its generators start.</summary>
    internal RunningModules Running { get; private set; } = RunningModules.None;

    /// <summary>The mods followed in the world, with what answers for each; none until its generators start.</summary>
    public IReadOnlyList<(string Name, WorldTerrain Terrain)> Followed => this.Running.All;

    /// <summary>What a module does to its world, in words.</summary>
    public static string Describe(WorldTerrain terrain) => RunningModules.PartsOf(terrain);

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    // Before anything that registers a module. Registering works earlier too: the list is there from the start.
    public override double ExecuteOrder() => 0;

    public override void StartServerSide(ICoreServerAPI api) => this.api = api;

    /// <summary>
    /// Adds a module. It takes the place of one of the same name, the sampler's own included. To be done before the world's
    /// generators start, so in a mod system's start.
    /// </summary>
    public void Register(TerrainModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (string.IsNullOrWhiteSpace(module.Name))
            throw new ArgumentException("A terrain module needs a name.", nameof(module));
        if (this.closedToMore)
            throw new InvalidOperationException($"The terrain module {module.Name} came too late: register it in StartServerSide, before the world is loaded.");

        _ = this.modules.RemoveAll(other => SameName(other, module));
        this.modules.Add(module);
    }

    /// <summary>
    /// The short way, for a mod that builds the land and does not want to refer to the sampler's assembly: every type here is
    /// the game's or .NET's, so it can be called through <c>dynamic</c>. docs/modules.md, "Without a reference".
    /// </summary>
    /// <param name="name">The mod's name as players know it.</param>
    /// <param name="fingerprint">Called as the world generators start: all that the answers depend on besides the world's own settings (<see cref="WorldTerrain.Fingerprint"/>), or null when the mod does not build this world.</param>
    /// <param name="height">The ground's height at a column (<see cref="IBuildsLand.Height"/>).</param>
    /// <param name="topRock">The rock at the top of a column of this height, or null for the game's (<see cref="INamesRock"/>).</param>
    /// <param name="anyThread">Whether both may be called from several threads at once (<see cref="WorldTerrain.AnyThread"/>).</param>
    /// <param name="gameRaisesSeaFloor">Whether the game raises a dry sea floor over these heights (<see cref="IBuildsLand.GameRaisesSeaFloor"/>).</param>
    public void RegisterLand(
        string name,
        System.Func<ICoreServerAPI, string?> fingerprint,
        System.Func<int, int, int> height,
        System.Func<int, int, int, string?>? topRock = null,
        bool anyThread = false,
        bool gameRaisesSeaFloor = true)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        ArgumentNullException.ThrowIfNull(height);
        this.Register(new LandByDelegates(name, fingerprint, height, topRock, anyThread, gameRaisesSeaFloor));
    }

    /// <summary>The world is loaded and no generator has started.</summary>
    internal void BeforeGenerators()
    {
        this.closedToMore = true;
        foreach (TerrainModule own in SupportedMods.Modules().Where(own => !this.modules.Any(other => SameName(other, own))).ToArray())
            this.modules.Add(own);
        this.modules.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        foreach (TerrainModule module in this.modules)
        {
            try
            {
                module.BeforeGenerators(new ModuleWorld(this.api!, module.Name));
            }
            catch (Exception ex)
            {
                this.api!.Logger.Warning("AlgernonsTerrainSampler: the module for {0} failed before the world's generators started: {1}", module.Name, ex);
            }
        }
    }

    /// <summary>The world's generators start: asks every module what its mod does here, and puts the answers in place.</summary>
    /// <returns>The modules that were at work before, for the caller to dispose once nothing reads them.</returns>
    internal RunningModules Open()
    {
        ICoreServerAPI api = this.api!;
        List<(string Name, WorldTerrain Terrain)> opened = [];
        List<string> unknown = [];
        foreach (TerrainModule module in this.modules)
        {
            try
            {
                if (module.Open(new ModuleWorld(api, module.Name)) is not { } terrain)
                    continue;

                if (string.IsNullOrEmpty(terrain.Fingerprint))
                    throw new InvalidOperationException("its fingerprint is empty");
                opened.Add((module.Name, terrain));
            }
            catch (Exception ex)
            {
                unknown.Add(module.Name);
                api.Logger.Warning("AlgernonsTerrainSampler: this version of {0} is not one the sampler knows, so it cannot tell this world's land: {1}", module.Name, ex);
            }
        }

        RunningModules before = this.Running;
        this.Running = new RunningModules(opened, unknown, message => api.Logger.Warning("AlgernonsTerrainSampler: {0}", message));
        return before;
    }

    /// <summary>Every world generator has started, and the chunk threads have not.</summary>
    internal void Settled()
    {
        foreach ((string name, WorldTerrain terrain) in this.Running.All)
        {
            terrain.Settled();
            this.api!.Logger.Notification("AlgernonsTerrainSampler: {0} is followed: it {1}.", name, RunningModules.PartsOf(terrain));
        }
    }

    internal static void DisposeOf(RunningModules running)
    {
        foreach ((_, WorldTerrain terrain) in running.All)
            terrain.Dispose();
    }

    public override void Dispose()
    {
        RunningModules last = this.Running;
        this.Running = RunningModules.None;
        DisposeOf(last);
        foreach (TerrainModule module in this.modules)
            module.Close();
        this.modules.Clear();
        this.api = null;
        base.Dispose();
    }

    private static bool SameName(TerrainModule a, TerrainModule b) => string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    private sealed class LandByDelegates(
        string name,
        System.Func<ICoreServerAPI, string?> fingerprint,
        System.Func<int, int, int> height,
        System.Func<int, int, int, string?>? topRock,
        bool anyThread,
        bool gameRaisesSeaFloor) : TerrainModule
    {
        public override string Name => name;

        public override WorldTerrain? Open(ModuleWorld world)
        {
            if (fingerprint(world.Api) is not { } print)
                return null;

            return topRock == null ? new Land(print, height, anyThread, gameRaisesSeaFloor) : new LandWithRock(print, height, topRock, anyThread, gameRaisesSeaFloor);
        }

        private class Land(string print, System.Func<int, int, int> height, bool anyThread, bool gameRaisesSeaFloor) : WorldTerrain, IBuildsLand
        {
            public override string Fingerprint => print;

            public override bool AnyThread => anyThread;

            public bool GameRaisesSeaFloor => gameRaisesSeaFloor;

            public int Height(int worldX, int worldZ) => height(worldX, worldZ);
        }

        private sealed class LandWithRock(string print, System.Func<int, int, int> height, System.Func<int, int, int, string?> topRock, bool anyThread, bool gameRaisesSeaFloor)
            : Land(print, height, anyThread, gameRaisesSeaFloor), INamesRock
        {
            public string? TopRock(int worldX, int worldZ, int height) => topRock(worldX, worldZ, height);
        }
    }
}
