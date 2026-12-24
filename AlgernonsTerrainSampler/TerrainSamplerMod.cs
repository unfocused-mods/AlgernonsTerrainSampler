using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using AlgernonsTerrainSampler.GenMapsSubstitutions;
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

    public bool WatershedsLoaded { get; private set; }

    /// <summary>
    /// Whether this version of Watersheds may be sampled from several threads at once: whether it has what its own worker
    /// threads rely on for the same samples (<see cref="WatershedsThreads"/>). Known when the game runs.
    /// </summary>
    public bool WatershedsOnAnyThread { get; private set; }

    /// <summary>Whether Watersheds' detailed column sampler was found and is still in use.</summary>
    public bool WatershedsDetailedSampling => this.WatershedsLoaded && this.watershedsColumn != null;

    // What the sampler delegated to when the world started. The strict path refuses to answer once either has turned
    // itself off after an error, so a tile cache never mixes Watersheds' heights with the sampler's own.
    private bool watershedsAtStart;
    private bool watershedsDetailedAtStart;

    private ICoreServerAPI serverAPI;
    private SamplerGenMaps genMaps;
    private bool disposed;

    // Top rock failures logged so far: the first with its stack trace, then a count now and then, never one per sample.
    private int rockFailures;

    // Watersheds' own answers for a column: its height without its streams, with the erosion where this version has it, and
    // everything else a sample holds.
    private System.Func<int, int, int> watershedsHeight;
    private System.Func<int, int, int> watershedsErodedHeight;
    private System.Func<int, int, TerrainColumnSample> watershedsColumn;
    private WatershedsRivers watershedsRivers;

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

        if (this.serverAPI.ModLoader.Mods.Any(m => m.Info?.ModID == "watersheds"))
            this.TryReflectWatersheds();

        this.watershedsAtStart = this.WatershedsLoaded;
        this.watershedsDetailedAtStart = this.WatershedsDetailedSampling;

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

        if (this.WatershedsOnAnyThread && !WatershedsThreads.SeparateClimateNoise(this.genMaps.WatershedsGenMaps))
        {
            this.WatershedsOnAnyThread = false;
            this.serverAPI.Logger.Warning("AlgernonsTerrainSampler: this version of Watersheds has map generators the sampler does not know, so it is sampled on the main thread, slowly.");
        }

        if (Terrain.LandformWeights.Settle() && this.WatershedsLoaded)
            Terrain.LandformWeights.AnswerForTheGame();
        this.genMaps.Settle();
        if (this.genMaps.IsReady)
            this.serverAPI.Logger.Notification("AlgernonsTerrainSampler: {0}", this.genMaps.Describe());
    }

    /// <summary>
    /// Gets the terrain height at the specified world coordinate.
    /// If Watersheds is loaded, delegates to it's sampling (which includes coastal effects etc)
    /// Otherwise uses our own terrain sampler.
    /// </summary>
    public int GetBlockColumnHeight(int worldX, int worldZ)
        => this.GetBlockColumnHeight(new WorldMapCoordinate(worldX, worldZ));

    /// <inheritdoc cref="GetBlockColumnHeight(int, int)"/>
    public int GetBlockColumnHeight(WorldMapCoordinate worldCoordinate)
    {
        if (this.GenTerra == null)
            return TerraGenConfig.seaLevel;

        if (this.WatershedsLoaded && (this.watershedsErodedHeight ?? this.watershedsHeight) is { } sampleHeight)
        {
            try
            {
                return this.FinishWatersheds(worldCoordinate, WatershedsSeaFloor.Without(sampleHeight, worldCoordinate.X, worldCoordinate.Z));
            }
            catch (Exception ex)
            {
                // Disable to avoid log spam
                this.WatershedsLoaded = false;

                this.serverAPI.Logger.Warning(
                    "AlgernonsTerrainSampler: Watersheds height sample failed. Falling back to use the normal sampler. " +
                    "Your terrain samples may be inconsistent with the actual terrain. {0}",
                    ex);
            }
        }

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
    /// If Watersheds is loaded, we delegate to watersheds' sampler.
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

        if (this.TrySampleWatershedsColumn(worldCoordinate, rethrow: false, out TerrainColumnSample watershedsSample))
            return watershedsSample;

        int? heightOverride = this.SampleWatershedsHeight(worldCoordinate, rethrow: false);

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
        if (this.GenTerra?.Alpine != null)
            return sample with { TopRock = AlpineTerrain.Rock };

        RockStrataSampler rocks = this.Rocks;
        if (rocks == null)
            return sample;

        try
        {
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
    /// answering sea level or no rock, and so does a Watersheds delegation that has turned itself off since the world
    /// started. Anything that keeps samples, such as the tile cache, must use this, or one bad moment becomes flat ground
    /// for good.
    /// </summary>
    internal TerrainColumnSample SampleColumnOrThrow(WorldMapCoordinate worldCoordinate)
    {
        TerrainSamplerGenTerra genTerra = this.GenTerra ?? throw new InvalidOperationException("The terrain sampler has not started.");
        if (this.WatershedsLoaded != this.watershedsAtStart || this.WatershedsDetailedSampling != this.watershedsDetailedAtStart)
            throw new InvalidOperationException("Watersheds delegation changed after an error; restart the server to sample again.");

        if (this.TrySampleWatershedsColumn(worldCoordinate, rethrow: true, out TerrainColumnSample watershedsSample))
            return this.WithRock(watershedsSample, worldCoordinate, rethrow: true);

        return this.WithRock(this.SampleWatershedsHeight(worldCoordinate, rethrow: true) is { } height
            ? genTerra.SampleColumn(worldCoordinate, height)
            : genTerra.SampleColumn(worldCoordinate), worldCoordinate, rethrow: true);
    }

    // Terra Prety takes the step out of the game, and Watersheds leaves it out with it.
    private int RaiseSeaFloor(WorldMapCoordinate worldCoordinate, int height)
        => WatershedsSeaFloor.Active && this.GenTerra is { Maps.IsReady: true, TerraPrety: null } genTerra
            ? genTerra.RaiseSeaFloor(worldCoordinate, height)
            : height;

    // What the world generator still does to a height Watersheds has just answered: a river's bed is cut, or a dry sea floor raised.
    private int FinishWatersheds(WorldMapCoordinate worldCoordinate, int height)
        => this.watershedsRivers?.HeightInChannel(worldCoordinate.X, worldCoordinate.Z) ?? this.RaiseSeaFloor(worldCoordinate, height);

    private bool TrySampleWatershedsColumn(WorldMapCoordinate worldCoordinate, bool rethrow, out TerrainColumnSample sample)
    {
        sample = default;

        // Each read once: another thread's failure may take them away meanwhile.
        System.Func<int, int, TerrainColumnSample> column = this.watershedsColumn;
        System.Func<int, int, int> erodedHeight = this.watershedsErodedHeight;
        if (!this.WatershedsLoaded || column == null)
            return false;

        try
        {
            sample = WatershedsSeaFloor.Without(column, worldCoordinate.X, worldCoordinate.Z);
            int height = erodedHeight == null ? sample.Height : WatershedsSeaFloor.Without(erodedHeight, worldCoordinate.X, worldCoordinate.Z);
            sample = sample with { Height = this.FinishWatersheds(worldCoordinate, height) };
            return true;
        }
        catch (Exception ex) when (!rethrow)
        {
            this.watershedsColumn = null;

            this.serverAPI.Logger.Warning(
                "AlgernonsTerrainSampler: Watersheds' detailed sampler threw an exception. Falling back to just the height sampler. " +
                "You wont get climate, rainfall, forest opacity etc. {0}",
                ex);
            return false;
        }
    }

    private int? SampleWatershedsHeight(WorldMapCoordinate worldCoordinate, bool rethrow)
    {
        System.Func<int, int, int> height = this.watershedsErodedHeight ?? this.watershedsHeight;
        if (!this.WatershedsLoaded || height == null)
            return null;

        try
        {
            return this.FinishWatersheds(worldCoordinate, WatershedsSeaFloor.Without(height, worldCoordinate.X, worldCoordinate.Z));
        }
        catch (Exception ex) when (!rethrow)
        {
            // Disable to avoid log spam
            this.WatershedsLoaded = false;

            this.serverAPI.Logger.Warning(
                "AlgernonsTerrainSampler: Watershed's height sampler threw an exception. Falling back to use the normal sampler. " +
                "Your terrain samples may be inconsistent with the actual terrain. {0}",
                ex);
            return null;
        }
    }

    private void TryReflectWatersheds()
    {
        const string typeName = "Watersheds.WorldGen.Terrain.WatershedsGenTerra";
        const string heightMethodName = "GetPreWatershedsBlockColumnHeight";
        const string sampleMethodName = "SamplePreWatershedsColumn";
        string failure;

        try
        {
            Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(typeName)).FirstOrDefault(t => t != null);
            MethodInfo heightMethod = type?.GetMethod(heightMethodName, BindingFlags.Public | BindingFlags.Instance);
            MethodInfo columnMethod = type?.GetMethod(sampleMethodName, BindingFlags.Public | BindingFlags.Instance);
            object genTerra = type == null ? null : this.serverAPI.ModLoader.Systems.FirstOrDefault(s => s.GetType() == type);

            if (type == null)
            {
                failure = $"type '{typeName}' not found";
            }
            else if (heightMethod == null)
            {
                failure = $"method '{heightMethodName}' missing";
            }
            else if (genTerra == null)
            {
                failure = "no watershedsGenTerraInstance";
            }
            else
            {
                this.watershedsHeight = WatershedsCalls.Height(genTerra, heightMethod);
                this.watershedsColumn = columnMethod == null ? null : WatershedsCalls.Column(genTerra, columnMethod);
                this.WatershedsLoaded = true;
                this.WatershedsOnAnyThread = WatershedsThreads.Safe(type.Assembly);
                this.watershedsErodedHeight = WatershedsSeaFloor.ErodedHeight(genTerra);
                try
                {
                    this.WatershedsOnAnyThread &= WatershedsThreads.GuardForests(type.Assembly);
                }
                catch (Exception ex)
                {
                    this.WatershedsOnAnyThread = false;
                    this.serverAPI.Logger.Warning(
                        "AlgernonsTerrainSampler: Watersheds' forest maps could not be kept apart from the samples, so it is sampled on the main thread, slowly. {0}", ex);
                }

                try
                {
                    if (!WatershedsSlopeSeed.Install(type.Assembly))
                        this.serverAPI.Logger.Warning("AlgernonsTerrainSampler: this version of Watersheds seeds its erosion in a way the sampler does not know, so far terrain may have to be made again each time the world is opened.");
                }
                catch (Exception ex)
                {
                    this.serverAPI.Logger.Warning(
                        "AlgernonsTerrainSampler: Watersheds' erosion could not be made the same each time the world is opened, so far terrain may have to be made again. {0}", ex);
                }

                try
                {
                    WatershedsSeaFloor.Install(type.Assembly);
                }
                catch (Exception ex)
                {
                    this.serverAPI.Logger.Warning(
                        "AlgernonsTerrainSampler: Watersheds' sea floor could not be corrected, so in dry seas it is sampled too high. {0}", ex);
                }

                try
                {
                    this.watershedsRivers = WatershedsRivers.TryCreate(this.serverAPI, type.Assembly);
                }
                catch (Exception ex)
                {
                    this.serverAPI.Logger.Warning(
                        "AlgernonsTerrainSampler: the rivers in Watersheds' land could not be corrected, so their beds are sampled some blocks too low. {0}", ex);
                }

                return;
            }
        }
        catch (Exception ex)
        {
            failure = ex.ToString();
        }

        this.serverAPI.Logger.Warning("AlgernonsTerrainSampler: Watersheds delegation disabled: {0}", failure);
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
        this.watershedsHeight = null;
        this.watershedsErodedHeight = null;
        this.watershedsColumn = null;
        this.WatershedsLoaded = false;
        this.WatershedsOnAnyThread = false;
        this.watershedsRivers?.Dispose();
        this.watershedsRivers = null;
        WatershedsSeaFloor.Remove();
        WatershedsSlopeSeed.Remove();
        WatershedsThreads.Remove();
        Terrain.LandformWeights.Remove();
        Mapping.ThreadSafeRegionCache.Dispose();
        Terrain.TerrainGenerationLib.Outdate();
        base.Dispose();
    }
}
