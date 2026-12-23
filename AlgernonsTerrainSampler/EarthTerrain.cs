#nullable enable
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using Vintagestory.API.Server;
using ModSystem = Vintagestory.API.Common.ModSystem;

namespace AlgernonsTerrainSampler;

/// <summary>
/// The land of the Earth mod, which builds a world from maps of the real one in vanilla <c>GenTerra</c>'s place. The
/// sampler asks the mod's own model for a column's height; world generation asks it on several threads at once.
/// </summary>
/// <remarks>
/// Rivers and lakes are settled with the columns round them a chunk at a time, so a column with water near it is asked
/// for with its chunk. The mod can fetch finer heights for the land it generates. The sampler never has it fetch
/// any: until they are there it gets the coarser ones the mod has itself.
/// </remarks>
public sealed class EarthTerrain : IDisposable
{
    private const int Size = Mapping.CHUNK_SIZE;
    private const int Settled = int.MinValue;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private readonly int highest;
    private readonly Func<int, int, int> single;
    private readonly Action<int, int, int[]> chunk;
    private readonly ThreadLocal<(int X, int Z, int[] Tops)> last = new(() => (int.MinValue, 0, new int[Size * Size]));

    private EarthTerrain(ICoreServerAPI api, ModSystem core, object model)
    {
        Assembly mod = core.GetType().Assembly;
        this.highest = api.WorldManager.MapSizeY - 2;

        Type store = Need(mod.GetType("EarthMap.Core.ColumnStore"), "ColumnStore");
        MethodInfo near = Need(store.GetMethod("Near", Any, [model.GetType(), typeof(double), typeof(double)]), "ColumnStore.Near");
        ConstantExpression land = Expression.Constant(model, model.GetType());
        ParameterExpression x = Expression.Parameter(typeof(int)), z = Expression.Parameter(typeof(int));
        ParameterExpression column = Expression.Variable(near.ReturnType);
        Expression water = Expression.Field(column, "Water");
        Expression inland = Expression.OrElse(Is(water, 2), Is(water, 3));
        Expression byWater = Expression.OrElse(Expression.OrElse(Expression.Field(column, "River"), Expression.Field(column, "NearRiver")), inland);
        this.single = Expression.Lambda<Func<int, int, int>>(
            Expression.Block(
                [column],
                Expression.Assign(column, Expression.Call(near, land, Expression.Convert(x, typeof(double)), Expression.Convert(z, typeof(double)))),
                Expression.Condition(byWater, Expression.Constant(Settled), Expression.Field(column, "Top"))),
            x, z).Compile();

        Type settler = Need(mod.GetType("EarthMap.ChunkSettler"), "ChunkSettler");
        object own = Activator.CreateInstance(settler, Any, null, [model], null)!;
        MethodInfo settle = Need(settler.GetMethod("Settle", Any), "ChunkSettler.Settle");
        MethodInfo scratch = Need(settler.GetMethod("NewScratch", Any), "ChunkSettler.NewScratch");
        MethodInfo index = Need(settler.GetMethod("Own", Any), "ChunkSettler.Own");
        ConstantExpression settling = Expression.Constant(own, settler);
        ParameterExpression columns = Expression.Variable(scratch.ReturnType), i = Expression.Variable(typeof(int));
        ParameterExpression tops = Expression.Parameter(typeof(int[]));
        LabelTarget done = Expression.Label();
        this.chunk = Expression.Lambda<Action<int, int, int[]>>(
            Expression.Block(
                [columns, i],
                Expression.Assign(columns, Expression.Call(settling, scratch)),
                Expression.Call(settling, settle, x, z, columns),
                Expression.Loop(
                    Expression.Block(
                        Expression.IfThen(Expression.GreaterThanOrEqual(i, Expression.Constant(Size * Size)), Expression.Break(done)),
                        Expression.Assign(
                            Expression.ArrayAccess(tops, i),
                            Expression.Field(
                                Expression.ArrayAccess(columns, Expression.Call(settling, index, Expression.Modulo(i, Expression.Constant(Size)), Expression.Divide(i, Expression.Constant(Size)))),
                                "Top")),
                        Expression.PreIncrementAssign(i)),
                    done)),
            x, z, tops).Compile();

        this.Fingerprint = $"{mod.GetName().Name}{core.Mod.Info.Version} {FinerSquares(api, mod)}";

        static Expression Is(Expression value, byte kind) => Expression.Equal(value, Expression.Constant(kind));
    }

    /// <summary>The mod and how many squares of finer heights it has, for the tile cache's identity.</summary>
    public string Fingerprint { get; }

    /// <summary>For this world, or null when it is not one of Earth's.</summary>
    public static EarthTerrain? TryCreate(ICoreServerAPI api)
    {
        ModSystem? core = Core(api);
        if (core == null || !IsOn(core))
            return null;

        try
        {
            EarthTerrain terrain = new(api, core, Need(core.GetType().GetProperty("Model", Any)?.GetValue(core), "Model"));
            _ = terrain.Height(api.WorldManager.MapSizeX / 2, api.WorldManager.MapSizeZ / 2);
            return terrain;
        }
        catch (Exception ex)
        {
            api.Logger.Warning("AlgernonsTerrainSampler: this version of Earth is not one the sampler knows: {0}", ex);
            return null;
        }
    }

    /// <summary>Whether the mod is there and leaves this world's land to the game: it only builds worlds made as its own.</summary>
    public static bool IsIdle(ICoreServerAPI api) => Core(api) is { } core && !IsOn(core);

    /// <summary>The height of the ground at a column.</summary>
    public int Height(int worldX, int worldZ)
    {
        int top = this.single(worldX, worldZ);
        if (top == Settled)
        {
            (int chunkX, int chunkZ) = (worldX / Size, worldZ / Size);
            (int X, int Z, int[] Tops) at = this.last.Value;
            if (at.X != chunkX || at.Z != chunkZ)
            {
                // Named only once it is whole: a failure half way must not leave a chunk that looks done.
                this.last.Value = (int.MinValue, 0, at.Tops);
                this.chunk(chunkX, chunkZ, at.Tops);
                this.last.Value = at = (chunkX, chunkZ, at.Tops);
            }

            top = at.Tops[(worldZ % Size * Size) + (worldX % Size)];
        }

        return Math.Clamp(top, 1, this.highest);
    }

    public void Dispose() => this.last.Dispose();

    private static ModSystem? Core(ICoreServerAPI api)
        => api.ModLoader.Systems.FirstOrDefault(system => system.GetType().FullName == "EarthMap.EarthMapSystem");

    private static bool IsOn(ModSystem core)
    {
        object? settings = core.GetType().GetProperty("Params", Any)?.GetValue(core) ?? core.GetType().GetField("Params", Any)?.GetValue(core);
        return settings != null && (settings.GetType().GetProperty("Enabled", Any)?.GetValue(settings) ?? settings.GetType().GetField("Enabled", Any)?.GetValue(settings)) is true;
    }

    // Tiles made before a square of finer heights came would stay coarse, so they are not used again after a restart with more.
    private static string FinerSquares(ICoreServerAPI api, Assembly mod)
    {
        ModSystem? elevation = api.ModLoader.Systems.FirstOrDefault(system => system.GetType().Assembly == mod && system.GetType().Name == "EarthElevationSystem");
        if (elevation?.GetType().GetProperty("WorldUses", Any)?.GetValue(elevation) is not true)
            return "built in";
        return elevation.GetType().GetMethod("Census", Any)?.Invoke(elevation, null) is System.Runtime.CompilerServices.ITuple { Length: > 1 } squares ? $"{squares[1]}" : "";
    }

    private static T Need<T>(T? value, string name)
        where T : class
        => value ?? throw new MissingMemberException("Earth", name);
}
