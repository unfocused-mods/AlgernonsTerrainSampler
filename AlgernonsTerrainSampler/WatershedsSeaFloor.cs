using HarmonyLib;
using System;
using System.Linq;
using System.Reflection;

namespace AlgernonsTerrainSampler;

/// <summary>
/// Watersheds' own column sampler raises a dry sea floor by the rainfall at the sea floor. The game, and Watersheds'
/// world generation, ask for it at the water's surface, so in dry seas its answer is up to twenty blocks too high.
///
/// This leaves that step out of Watersheds' answers to this sampler, which then does it as the game does. Watersheds uses
/// the same method to decide where its streams run, so it is only left out on a thread that is asking for a sample here:
/// changing it for good would change the world.
/// </summary>
internal static class WatershedsSeaFloor
{
    private const string HarmonyId = "algernonsterrainsampler.watersheds";
    private const string TypeName = "Watersheds.WorldGen.Terrain.TerrainGenerationLib";

    [ThreadStatic]
    private static bool left;

    private static Harmony harmony;

    /// <summary>Whether Watersheds' answers can be had without its sea floor step.</summary>
    public static bool Active => harmony != null;

    public static void Install(Assembly watersheds)
    {
        MethodInfo[] steps = [.. (watersheds.GetType(TypeName)?.GetMethods(BindingFlags.Public | BindingFlags.Static) ?? [])
            .Where(m => m.Name is "ApplySeaLevelRiseAdjustment" or "ApplySeaLevelRiseAdjustmentWithClimate")
            .Where(m => m.ReturnType == typeof(int) && m.GetParameters().Any(p => p.Name == "baseHeight" && p.ParameterType == typeof(int)))];
        if (steps.Length != 2)
            throw new MissingMethodException(TypeName, "ApplySeaLevelRiseAdjustment");

        Harmony patches = new(HarmonyId);
        foreach (MethodInfo step in steps)
            _ = patches.Patch(step, prefix: new HarmonyMethod(typeof(WatershedsSeaFloor), nameof(LeaveOut)));
        harmony = patches;
    }

    public static void Remove()
    {
        harmony?.UnpatchAll(HarmonyId);
        harmony = null;
    }

    /// <summary>Calls Watersheds with its sea floor step left out.</summary>
    public static T Without<T>(Func<T> sample)
    {
        left = Active;
        try
        {
            return sample();
        }
        finally
        {
            left = false;
        }
    }

    /// <summary>
    /// Watersheds' height for a column with the erosion of its slopes but none of its streams: those depend on what has been
    /// generated around them already. Null when this version of Watersheds has no such method.
    /// </summary>
    public static Func<object, int> ErodedHeight(object genTerra)
    {
        MethodInfo method = genTerra.GetType().GetMethod("CalculateColumnHeightWithStreamEffects", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        ParameterInfo[] parameters = method?.GetParameters();
        if (parameters == null || method.ReturnType != typeof(int) || parameters.Length < 2 || parameters.Skip(1).Any(p => p.ParameterType != typeof(float)))
            return null;

        return coordinate =>
        {
            object[] arguments = new object[parameters.Length];
            Array.Fill(arguments, 0f);
            arguments[0] = coordinate;
            return (int)method.Invoke(genTerra, arguments);
        };
    }

    private static bool LeaveOut(int baseHeight, ref int __result)
    {
        if (!left)
            return true;

        __result = baseHeight;
        return false;
    }
}
