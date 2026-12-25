#nullable enable
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace AlgernonsTerrainSampler.Modules;

/// <summary>
/// Which mod builds this world's land. A mod that builds it in place of vanilla's <c>GenTerra</c>, or over it, and that
/// the sampler does not know, would have every sample wrong; it is better to say so than to draw a world that is not there.
/// </summary>
internal static class LandMakers
{
    // Mods that ask the sampler for its heights and put their own in their place, by the patches they make to it.
    private static readonly string[] answerForTheSampler = ["terraloom.algernonsterrainsampler-integration", "vsterraindiffusion.terrainsampler"];

    /// <summary>The name of a mod whose land the sampler cannot sample, or null when it knows whose land it is.</summary>
    public static string? Unknown(ICoreServerAPI api, RunningModules modules)
    {
        // Whoever answers in the sampler's place answers for all of it.
        if (AnsweredByAnother())
            return null;

        // A mod the sampler has a module for, and that the module could not make sense of or that there was no room for.
        if (modules.Unknown.Count > 0)
            return modules.Unknown[0];

        if (modules.KnowTheLand)
            return null;

        List<ChunkColumnGenerationDelegate>? handlers = api.Event.GetRegisteredWorldGenHandlers("standard")?.OnChunkColumnGen[(int)EnumWorldGenPass.Terrain];
        if (handlers == null)
            return null;

        Type[] makers = [.. handlers.Select(handler => handler.Target?.GetType() ?? handler.Method.DeclaringType).OfType<Type>()];
        if (makers.Contains(typeof(GenTerra)))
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
