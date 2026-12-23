#nullable enable
using System;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace AlgernonsTerrainSampler;

/// <summary>
/// What Terra Prety changes in the height arithmetic of vanilla's <c>GenTerra</c>, for the sampler to do the same. Its map
/// generators need nothing here: <see cref="GenMapsSubstitutions.SamplerGenMaps"/> follows those as it does any mod's.
/// </summary>
/// <remarks>
/// Terra Prety patches methods, so none of this shows in a generator's type or output:
/// <list type="bullet">
/// <item>the land is made as for a world 64 blocks lower: the noise scale, the octave count and the ocean's depth;</item>
/// <item>a region's upheaval map is replaced by the uplift its landform layer works out for its mountain ranges, at the
/// landform map's scale and padding, and is added to the height distortion as it is, without vanilla's noise;</item>
/// <item>the sea floor of dry places is not raised.</item>
/// </list>
/// The landforms' own thresholds need nothing: the sampler loads them through <c>LandformVariant.Init</c>, which is patched.
/// </remarks>
public sealed class TerraPretyCompatibility
{
    private const string ModSystemType = "TerraPrety.TerraPretyModSystem";
    private const string LandformLayerType = "TerraPrety.LandformHeights.MapLayerLandformsSmooth";
    private const string LandformNoiseType = "TerraPrety.LandformHeights.LandformHeightNoise";

    private readonly Type landformLayer;
    private readonly FieldInfo upliftValues;

    private TerraPretyCompatibility(int loweredBy, Type landformLayer, FieldInfo upliftValues)
    {
        this.LoweredBy = loweredBy;
        this.landformLayer = landformLayer;
        this.upliftValues = upliftValues;
    }

    /// <summary>How many blocks lower the world is for the terrain's arithmetic.</summary>
    public int LoweredBy { get; }

    /// <summary>For this world, or null without Terra Prety, or with one that does not have what is read here.</summary>
    public static TerraPretyCompatibility? TryCreate(ICoreServerAPI api)
    {
        ModSystem? system = api.ModLoader.GetModSystem(ModSystemType);
        if (system == null)
            return null;

        Assembly assembly = system.GetType().Assembly;
        object? loweredBy = system.GetType().GetField("NumBlocksLowerWorldBy", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        Type? landformLayer = assembly.GetType(LandformLayerType);
        FieldInfo? upliftValues = assembly.GetType(LandformNoiseType)?.GetField("upliftMapValues", BindingFlags.Public | BindingFlags.Static);
        if (loweredBy is int blocks && landformLayer != null && upliftValues?.FieldType == typeof(int[]))
            return new TerraPretyCompatibility(blocks, landformLayer, upliftValues);

        api.Logger.Warning(
            "AlgernonsTerrainSampler: this version of Terra Prety ({0}) is not one the sampler knows, so its heights will not match the world's.",
            api.ModLoader.GetMod("terraprety")?.Info?.Version ?? "unknown");
        return null;
    }

    /// <summary>The upheaval maps Terra Prety gives its regions, from its landform layer; null if that is another layer.</summary>
    public MapLayerBase? UpliftLayer(MapLayerBase? landforms)
        => landforms?.GetType() == this.landformLayer ? new Uplift(landforms, this.upliftValues) : null;

    /// <summary>
    /// The uplift of a region: a by-product of generating its landform map, which Terra Prety leaves in a static field of
    /// the generating thread. Used under the landform generator's lock, as the layer behind it is.
    /// </summary>
    private sealed class Uplift(MapLayerBase landforms, FieldInfo values) : MapLayerBase(0)
    {
        public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
        {
            landforms.GenLayer(xCoord, zCoord, sizeX, sizeZ);
            return (int[])((int[])values.GetValue(null)!).Clone();
        }
    }
}
