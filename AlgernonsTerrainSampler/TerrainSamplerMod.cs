using System;
using System.Threading;
using AlgernonsTerrainSampler.GenMapsSubstitutions;
using AlgernonsTerrainSampler.Modules;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace AlgernonsTerrainSampler;

public class TerrainSamplerMod : ModSystem
{
    public static TerrainSamplerMod Instance { get; private set; }

    public TerrainSamplerGenTerra GenTerra { get; private set; }

    /// <summary>Vanilla's rock strata for any column, or null when there are none for this world (the server log says why).</summary>
    public RockStrataSampler Rocks => this.genMaps?.Rocks;

    /// <summary>
    /// Whether Watersheds is there and answers for the land. For mods made for earlier versions, which read it; the sampler
    /// itself goes by the parts a mod's module has (<see cref="Modules.RunningModules"/>).
    /// </summary>
    public bool WatershedsLoaded => !this.columnsFailed && this.modules?.Running.Columns is Supported.Watersheds.WatershedsTerrain;

    // The module that answers for whole columns, unless it has thrown in an ordinary call: then it is not asked again, and the
    // strict path refuses to answer, so that a tile cache never mixes its heights with the sampler's own.
    private ISamplesColumns Columns => this.columnsFailed ? null : this.modules?.Running.Columns;

    private volatile bool columnsFailed;
    private TerrainModules modules;
    private ICoreServerAPI serverAPI;
    private SamplerGenMaps genMaps;
    private bool disposed;

    // Top rock failures logged so far: the first with its stack trace, then a count now and then, never one per sample.
    private int rockFailures;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override double ExecuteOrder() => 0.01;

    public override void StartServerSide(ICoreServerAPI api)
    {
        Instance = this;
        this.serverAPI = api;

        api.Event.ServerRunPhase(EnumServerRunPhase.WorldReady, this.OnWorldReady);

        // The game runs WorldReady before its world generators start, then starts them, then RunGame, then its chunk
        // threads. This system's RunGame comes before the tile service's (its ExecuteOrder is lower).
        api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, this.OnRunGame);
    }

    private void OnWorldReady()
    {
        // Its map generators, made when the world generator starts (after this) and settled when the game runs.
        this.genMaps = this.serverAPI.ModLoader.GetModSystem<SamplerGenMaps>();

        this.GenTerra = this.serverAPI.ModLoader.GetModSystem<TerrainSamplerGenTerra>();

        GenMaps basegameGenMaps = this.serverAPI.ModLoader.GetModSystem<GenMaps>();
        if (this.GenTerra != null && basegameGenMaps != null)
            this.GenTerra.BasegameGenMaps = basegameGenMaps;

        this.modules = this.serverAPI.ModLoader.GetModSystem<TerrainModules>();
        this.modules.BeforeGenerators();

        TerrainSamplerCommand command = new(this);
        _ = this.serverAPI.ChatCommands
            .Create("terrainsampler")
            .WithDescription("Terrain Sampler commands")
            .RequiresPrivilege(Privilege.chat)
            .BeginSubCommand("columnheight")
                .WithDescription("Get the terrain height at your current position")
                .RequiresPrivilege(Privilege.chat)
                .HandleWith(command.CmdColumnHeight)
            .EndSubCommand()
            .BeginSubCommand("samplecolumn")
                .WithDescription("Get a detailed terrain column sample at your current position")
                .RequiresPrivilege(Privilege.chat)
                .HandleWith(command.CmdSampleColumn)
            .EndSubCommand()
            .BeginSubCommand("rockcheck")
                .WithDescription("Compare the sampled top rock with the generated chunks round you (radius in chunks, default 4, at most 8)")
                .RequiresPrivilege(Privilege.controlserver)
                .WithArgs(this.serverAPI.ChatCommands.Parsers.OptionalInt("radius", 4))
                .HandleWith(command.CmdRockCheck)
            .EndSubCommand()
            .BeginSubCommand("mapcheck")
                .WithDescription("Compare the sampler's own climate, upheaval, ocean, landform, forest and shrub maps with the world's for the generated map regions round you (radius in regions, default 1, at most 4)")
                .RequiresPrivilege(Privilege.controlserver)
                .WithArgs(this.serverAPI.ChatCommands.Parsers.OptionalInt("radius", 1))
                .HandleWith(command.CmdMapCheck)
            .EndSubCommand()
            .BeginSubCommand("modules")
                .WithDescription("List the terrain mods the sampler follows in this world, and what each does to the land")
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(command.CmdModules)
            .EndSubCommand()
            .BeginSubCommand("heightcheck")
                .WithDescription("Compare the sampled heights with the generated chunks round you (radius in chunks, default 4, at most 8)")
                .RequiresPrivilege(Privilege.controlserver)
                .WithArgs(this.serverAPI.ChatCommands.Parsers.OptionalInt("radius", 4))
                .HandleWith(command.CmdHeightCheck)
            .EndSubCommand()
            .BeginSubCommand("modulecheck")
                .WithDescription("Check that every followed terrain mod's module keeps the rules: the same answers in any order and on any thread, and what they cost. Takes some seconds")
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(command.CmdModuleCheck)
            .EndSubCommand()
            .BeginSubCommand("tiles")
                .WithDescription("Show the terrain tile service's state: its cache, its queue and its clients")
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(_ => TextCommandResult.Success(Tiles.TerrainTileSystem.ServerInstance?.Describe() ?? "The terrain tile service is not loaded."))
            .EndSubCommand()
            .BeginSubCommand("tilefetch")
                .WithDescription("Make the square of terrain tiles round you (or spawn), and report how long they took: a manual prewarm. The radius is capped so the square fits MaxWantedTiles")
                .RequiresPrivilege(Privilege.controlserver)
                .WithArgs(this.serverAPI.ChatCommands.Parsers.OptionalInt("step", 4), this.serverAPI.ChatCommands.Parsers.OptionalInt("radius", 1))
                .HandleWith(args => Tiles.TerrainTileSystem.ServerInstance?.ServerFetch(args) ?? TextCommandResult.Error("The terrain tile service is not loaded."))
            .EndSubCommand()
#if DEBUG
            .BeginSubCommand("columninfo")
                .WithDescription("Get debug information about the terrain generation that went into generating the block column at your current position")
                .RequiresPrivilege(Privilege.chat)
                .HandleWith(command.CmdBlockColumnTerrainHeightInfo)
            .EndSubCommand()
#endif
            ;
    }

    // Every mod's world generator has started, and the game's chunk threads have not: the generators are settled here,
    // once, before the tile service starts sampling (SamplerGenMaps).
    private void OnRunGame()
    {
        if (this.genMaps == null)
            return;

        this.modules.Settled();

        // A mod with a sampler of its own weighs the landforms of every column with the game's code.
        if (Terrain.LandformWeights.Settle() && this.modules.Running.Columns != null)
            Terrain.LandformWeights.AnswerForTheGame();
        this.genMaps.Settle();
        if (this.genMaps.IsReady)
            this.serverAPI.Logger.Notification("AlgernonsTerrainSampler: {0}", this.genMaps.Describe());
    }

    /// <summary>
    /// Gets the terrain height at the specified world coordinate.
    /// Where a mod has a sampler of its own (Watersheds does, with coastal effects etc) that is asked; otherwise our own.
    /// </summary>
    public int GetBlockColumnHeight(int worldX, int worldZ)
        => this.GetBlockColumnHeight(new WorldMapCoordinate(worldX, worldZ));

    /// <inheritdoc cref="GetBlockColumnHeight(int, int)"/>
    public int GetBlockColumnHeight(WorldMapCoordinate worldCoordinate)
    {
        if (this.GenTerra == null)
            return TerraGenConfig.seaLevel;

        if (this.ColumnHeight(worldCoordinate, rethrow: false) is { } height)
            return height;

        try
        {
            return this.GenTerra.GetBlockColumnHeight(worldCoordinate);
        }
        catch (Exception)
        {
            return TerraGenConfig.seaLevel;
        }
    }

    /// <summary>
    /// Samples terrain height and worldgen map data at the specified world coordinate.
    /// Where a mod has a sampler of its own, as Watersheds does, that is asked.
    /// <see cref="TerrainColumnSample.TopRock"/> is left empty, as it was before 2.0.0; <see cref="SampleColumnWithTopRock(int, int)"/>
    /// adds it, at the cost of the rock strata.
    /// </summary>
    public TerrainColumnSample SampleColumn(int worldX, int worldZ)
        => this.SampleColumn(new WorldMapCoordinate(worldX, worldZ));

    /// <inheritdoc cref="SampleColumn(int, int)"/>
    public TerrainColumnSample SampleColumn(WorldMapCoordinate worldCoordinate)
    {
        if (this.GenTerra == null)
            return new TerrainColumnSample { Height = TerraGenConfig.seaLevel };

        if (this.WholeColumn(worldCoordinate, rethrow: false) is { } whole)
            return whole;

        int? heightOverride = this.ColumnHeight(worldCoordinate, rethrow: false);

        try
        {
            return heightOverride is { } height ? this.GenTerra.SampleColumn(worldCoordinate, height) : this.GenTerra.SampleColumn(worldCoordinate);
        }
        catch (Exception)
        {
            return new TerrainColumnSample { Height = heightOverride ?? TerraGenConfig.seaLevel };
        }
    }

    /// <summary>
    /// <see cref="SampleColumn(int, int)"/> with <see cref="TerrainColumnSample.TopRock"/>: the rock at the top of the
    /// column, from vanilla's rock strata. Empty where the world has none the sampler knows, or the rock could not be
    /// worked out.
    /// </summary>
    public TerrainColumnSample SampleColumnWithTopRock(int worldX, int worldZ)
        => this.SampleColumnWithTopRock(new WorldMapCoordinate(worldX, worldZ));

    /// <inheritdoc cref="SampleColumnWithTopRock(int, int)"/>
    public TerrainColumnSample SampleColumnWithTopRock(WorldMapCoordinate worldCoordinate)
        => this.WithRock(this.SampleColumn(worldCoordinate), worldCoordinate, rethrow: false);

    /// <summary>
    /// The rock at the top of the column, as <see cref="TerrainColumnSample.TopRock"/> has it, for a column of terrain
    /// height <paramref name="height"/>; empty when the world's strata are not vanilla's.
    /// </summary>
    public string GetTopRock(int worldX, int worldZ, int height)
        => this.Rocks?.TopRock(worldX, worldZ, height) ?? "";

    private TerrainColumnSample WithRock(TerrainColumnSample sample, WorldMapCoordinate worldCoordinate, bool rethrow)
    {
        try
        {
            foreach (INamesRock module in this.modules?.Running.Rocks ?? [])
            {
                if (module.TopRock(worldCoordinate.X, worldCoordinate.Z, sample.Height) is { } named)
                    return sample with { TopRock = named };
            }

            RockStrataSampler rocks = this.Rocks;
            if (rocks == null)
                return sample;

            return sample with { TopRock = rocks.TopRock(worldCoordinate.X, worldCoordinate.Z, sample.Height) };
        }
        catch (Exception ex) when (!rethrow)
        {
            int failures = Interlocked.Increment(ref this.rockFailures);
            if (failures == 1)
                this.serverAPI?.Logger.Warning("AlgernonsTerrainSampler: the top rock could not be worked out at {0}; further failures are counted, not logged: {1}", worldCoordinate, ex);
            else if (failures % 10000 == 0)
                this.serverAPI?.Logger.Warning("AlgernonsTerrainSampler: the top rock could not be worked out {0} times, the last at {1}: {2}", failures, worldCoordinate, ex.Message);

            return sample;
        }
    }

    /// <summary>
    /// <see cref="SampleColumnWithTopRock(WorldMapCoordinate)"/> without its fallbacks: a failure throws rather than
    /// answering sea level or no rock, and so does a mod's own sampler that has failed since the world started. Anything that
    /// keeps samples, such as the tile cache, must use this, or one bad moment becomes flat ground for good.
    /// </summary>
    public TerrainColumnSample SampleColumnOrThrow(WorldMapCoordinate worldCoordinate)
    {
        TerrainSamplerGenTerra genTerra = this.GenTerra ?? throw new InvalidOperationException("The terrain sampler has not started.");
        if (this.columnsFailed)
            throw new InvalidOperationException($"{this.ColumnsName} failed earlier and is no longer asked; restart the server to sample again.");

        if (this.WholeColumn(worldCoordinate, rethrow: true) is { } whole)
            return this.WithRock(whole, worldCoordinate, rethrow: true);

        return this.WithRock(this.ColumnHeight(worldCoordinate, rethrow: true) is { } height
            ? genTerra.SampleColumn(worldCoordinate, height)
            : genTerra.SampleColumn(worldCoordinate), worldCoordinate, rethrow: true);
    }

    // Everything of a column from the module that answers for whole ones; null without one, or when it has only heights.
    private TerrainColumnSample? WholeColumn(WorldMapCoordinate at, bool rethrow)
    {
        // Read once: another thread's failure may take it away meanwhile.
        ISamplesColumns columns = this.Columns;
        try
        {
            return columns?.Sample(at.X, at.Z);
        }
        catch (Exception ex) when (!rethrow)
        {
            this.GiveUpColumns(ex);
            return null;
        }
    }

    // The height alone from that module; null without one.
    private int? ColumnHeight(WorldMapCoordinate at, bool rethrow)
    {
        ISamplesColumns columns = this.Columns;
        try
        {
            return columns?.Height(at.X, at.Z);
        }
        catch (Exception ex) when (!rethrow)
        {
            this.GiveUpColumns(ex);
            return null;
        }
    }

    private string ColumnsName => this.modules?.Running is { Columns: { } columns } running ? running.NameOf(columns) : "A mod's own sampler";

    // Once, to keep the log readable.
    private void GiveUpColumns(Exception ex)
    {
        if (this.columnsFailed)
            return;

        this.columnsFailed = true;
        this.serverAPI?.Logger.Warning(
            "AlgernonsTerrainSampler: {0} threw an exception when it was asked for a column. The sampler answers by itself from now on, " +
            "and its answers may not be the world's terrain. {1}",
            this.ColumnsName,
            ex);
    }

    public override void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        Instance = null;
        this.serverAPI = null;
        this.GenTerra = null;
        this.genMaps = null;
        this.modules = null;
        Terrain.LandformWeights.Remove();
        Mapping.ThreadSafeRegionCache.Dispose();
        Terrain.TerrainGenerationLib.Outdate();
        base.Dispose();
    }
}
