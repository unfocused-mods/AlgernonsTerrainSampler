#nullable enable
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace AlgernonsTerrainSampler;

/// <summary>
/// Which mod builds this world's land. A mod that builds it in place of vanilla's <c>GenTerra</c>, or over it, and that
/// the sampler does not know, would have every sample wrong; it is better to say so than to draw a world that is not there.
/// </summary>
internal static class TerrainMakers
{
    // Mods that ask the sampler for its heights and put their own in their place, by the patches they make to it.
    private static readonly string[] answerForTheSampler = ["terraloom.algernonsterrainsampler-integration", "vsterraindiffusion.terrainsampler"];

    // Mods that build the land over vanilla's, which nothing in the handlers gives away.
    private static readonly string[] buildOverVanillas = ["IWantRealisticWorlds.Core.ColumnBuilder"];

    /// <summary>The name of a mod whose land the sampler cannot sample, or null when it knows whose land it is.</summary>
    public static string? Unknown(ICoreServerAPI api, TerrainSamplerMod mod)
    {
        if (mod.WatershedsLoaded || mod.GenTerra?.Rivers != null || mod.GenTerra?.Alpine != null || mod.GenTerra?.Earth != null || mod.GenTerra?.Maps?.Realistic != null || AnsweredByAnother())
            return null;

        List<ChunkColumnGenerationDelegate>? handlers = api.Event.GetRegisteredWorldGenHandlers("standard")?.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain];
        if (handlers == null)
            return null;

        Type[] makers = [.. handlers.Select(handler => handler.Target?.GetType() ?? handler.Method.DeclaringType).OfType<Type>()];
        Type? over = makers.FirstOrDefault(maker => buildOverVanillas.Contains(maker.FullName));
        if (over != null)
            return NameOf(over);
        if (makers.Contains(typeof(GenTerra)) || EarthTerrain.IsIdle(api))
            return null;

        // Whoever comes first builds the land; the rest dress it.
        Type? first = makers.FirstOrDefault(maker => maker.Assembly != typeof(GenTerra).Assembly);
        return first == null ? "a mod" : NameOf(first);

        string NameOf(Type type)
            => api.ModLoader.Mods.FirstOrDefault(m => m.Systems.Any(system => system.GetType().Assembly == type.Assembly))?.Info?.Name ?? type.Assembly.GetName().Name ?? "a mod";
    }

    private static bool AnsweredByAnother()
    {
        MethodInfo? sample = AccessTools.Method(typeof(TerrainSamplerGenTerra), nameof(TerrainSamplerGenTerra.SampleColumn), [typeof(WorldMapCoordinate), typeof(int?)]);
        return sample != null && Harmony.GetPatchInfo(sample)?.Prefixes.Any(patch => answerForTheSampler.Contains(patch.owner)) == true;
    }
}
