using AlgernonsTerrainSampler.Modules;
using Vintagestory.API.Datastructures;

namespace AlgernonsTerrainSampler.Tests;

/// <summary>The kit module authors test with: that it passes a good module and catches each kind of bad one.</summary>
public class ModuleCheckTests
{
    private static readonly ModuleCheck.World World = new();

    private static ModuleCheck.Finding Of(WorldTerrain terrain, string check) => ModuleCheck.Run(terrain, World).Single(finding => finding.Check == check);

    private sealed class Land(Func<int, int, int> height, string fingerprint = "land 1", bool anyThread = true) : WorldTerrain, IBuildsLand
    {
        public override string Fingerprint => fingerprint;

        public override bool AnyThread => anyThread;

        public int Height(int worldX, int worldZ) => height(worldX, worldZ);
    }

    private static int Smooth(int x, int z) => 120 + (x / 7 % 20) + (z / 9 % 13);

    [Fact]
    public void A_good_module_passes_every_check()
        => Assert.All(ModuleCheck.Run(new Land(Smooth), World), finding => Assert.True(finding.Result == ModuleCheck.Result.Passed, finding.ToString()));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void An_empty_fingerprint_fails(string fingerprint)
        => Assert.Equal(ModuleCheck.Result.Failed, Of(new Land(Smooth, fingerprint), "fingerprint").Result);

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    [InlineData(-3)]
    public void A_height_outside_the_world_fails(int height)
        => Assert.Equal(ModuleCheck.Result.Failed, Of(new Land((_, _) => height), "heights").Result);

    [Fact]
    public void An_exception_fails_and_says_where()
    {
        ModuleCheck.Finding finding = Of(new Land((x, z) => x == 0 && z == 0 ? throw new InvalidOperationException("no corner") : 120), "every column");
        Assert.Equal(ModuleCheck.Result.Failed, finding.Result);
        Assert.Contains("0, 0", finding.Detail);
        Assert.Contains("no corner", finding.Detail);
    }

    [Fact]
    public void Answers_that_go_by_what_was_asked_before_fail()
    {
        int last = 0;
        Land terrain = new((x, z) =>
        {
            int height = 120 + (last % 3);
            last = x;
            return height;
        }, anyThread: false);
        Assert.Equal(ModuleCheck.Result.Failed, Of(terrain, "any order").Result);
    }

    // One buffer for every thread: right as long as one thread asks at a time.
    [Fact]
    public void A_buffer_shared_between_threads_fails()
    {
        int[] shared = new int[2];
        Land terrain = new((x, z) =>
        {
            shared[0] = x;
            shared[1] = z;
            Thread.SpinWait(20);
            return Smooth(shared[0], shared[1]);
        });
        IReadOnlyList<ModuleCheck.Finding> findings = ModuleCheck.Run(terrain, World);
        Assert.Equal(ModuleCheck.Result.Passed, findings.Single(finding => finding.Check == "any order").Result);
        Assert.Equal(ModuleCheck.Result.Failed, findings.Single(finding => finding.Check == "any thread").Result);
    }

    [Fact]
    public void The_main_thread_only_is_a_warning_and_other_threads_are_not_tried()
    {
        int home = Environment.CurrentManagedThreadId;
        Land terrain = new((x, z) => Environment.CurrentManagedThreadId == home ? Smooth(x, z) : throw new InvalidOperationException("another thread"), anyThread: false);
        Assert.Equal(ModuleCheck.Result.Warning, Of(terrain, "any thread").Result);
    }

    [Fact]
    public void Much_garbage_is_a_warning()
        => Assert.Equal(ModuleCheck.Result.Warning, Of(new Land((x, z) => Smooth(x, z) + (new byte[4096].Length - 4096)), "garbage").Result);

    private sealed class Nothing : WorldTerrain
    {
        public override string Fingerprint => "nothing";
    }

    [Fact]
    public void A_module_with_no_part_fails()
        => Assert.Equal(ModuleCheck.Result.Failed, Of(new Nothing(), "parts").Result);

    private sealed class Painter(Action<IntDataMap2D, int> paint) : WorldTerrain, IPaintsMaps
    {
        private int asked;

        public override string Fingerprint => "painter";

        public void Paint(RegionMapKind kind, IntDataMap2D map, int regionX, int regionZ) => paint(map, this.asked++);
    }

    [Fact]
    public void Painting_the_same_twice_passes()
        => Assert.Equal(ModuleCheck.Result.Passed, Of(new Painter((map, _) => map.Data[3] = 7), "painting").Result);

    [Fact]
    public void Painting_that_changes_from_one_time_to_the_next_fails()
        => Assert.Equal(ModuleCheck.Result.Failed, Of(new Painter((map, asked) => map.Data[3] = asked), "painting").Result);

    [Fact]
    public void Painting_that_gives_the_map_another_size_fails()
        => Assert.Equal(ModuleCheck.Result.Failed, Of(new Painter((map, _) => map.Data = new int[4]), "painting").Result);
}
