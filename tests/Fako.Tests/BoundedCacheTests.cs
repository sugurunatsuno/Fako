using Fako.Interop;
using Xunit;

namespace Fako.Tests;

public class BoundedCacheTests
{
    [Fact]
    public void WeightLimitEvictsLeastRecentlyUsedAcrossSizes()
    {
        var cache = new BoundedCache<(string, int), int>(10, 100);
        long generation = cache.Generation;
        cache.SetIfCurrent(generation, ("a", 32), 1, 10);
        cache.SetIfCurrent(generation, ("a", 64), 2, 60);
        Assert.True(cache.TryGetValue(("a", 32), out _));
        cache.SetIfCurrent(generation, ("b", 48), 3, 40);
        Assert.False(cache.TryGetValue(("a", 64), out _));
        Assert.True(cache.TryGetValue(("a", 32), out _));
        Assert.True(cache.TryGetValue(("b", 48), out _));
    }

    [Fact]
    public void ReplacementAccountsOnlyForNewWeightAndRejectsOversizedValue()
    {
        var cache = new BoundedCache<string, string>(10, 100, StringComparer.OrdinalIgnoreCase);
        var g = cache.Generation;
        cache.SetIfCurrent(g, "FILE", "big", 90);
        cache.SetIfCurrent(g, "file", "small", 10);
        cache.SetIfCurrent(g, "other", "big", 90);
        Assert.True(cache.TryGetValue("FILE", out var value));
        Assert.Equal("small", value);
        cache.SetIfCurrent(g, "file", "oversized", 101);
        Assert.False(cache.TryGetValue("file", out _));
        Assert.True(cache.TryGetValue("other", out _));
    }

    [Fact]
    public void CountLimitBoundsMetadataAndNegativeCacheEntries()
    {
        var cache = new BoundedCache<int, object?>(2, 100);
        for (int i = 0; i < 20; i++) cache.SetIfCurrent(cache.Generation, i, null);
        Assert.False(cache.TryGetValue(17, out _));
        Assert.True(cache.TryGetValue(18, out var value));
        Assert.Null(value);
        Assert.True(cache.TryGetValue(19, out _));
    }

    [Fact]
    public void InvalidationRemovesEverySizeButNotUnrelatedKeys()
    {
        var cache = new BoundedCache<(string Path, int Size), string>(10, 10);
        var generation = cache.Generation;
        cache.SetIfCurrent(generation, ("a", 32), "small");
        cache.SetIfCurrent(generation, ("A", 256), "big");
        cache.SetIfCurrent(generation, ("b", 32), "keep");
        cache.InvalidateWhere(key => StringComparer.OrdinalIgnoreCase.Equals(key.Path, "a"));
        Assert.False(cache.TryGetValue(("a", 32), out _));
        Assert.False(cache.TryGetValue(("A", 256), out _));
        Assert.True(cache.TryGetValue(("b", 32), out _));
    }

    [Fact]
    public async Task InvalidationDropsInFlightMissEvenWhenKeyWasNotCached()
    {
        var cache = new BoundedCache<int, string>(8, 8);
        cache.SetIfCurrent(cache.Generation, 2, "keep");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = Task.Run(async () =>
        {
            long generation = cache.Generation;
            started.SetResult();
            await resume.Task;
            cache.SetIfCurrent(generation, 1, "stale");
        });
        await started.Task;
        cache.InvalidateWhere(key => key == 1);
        cache.SetIfCurrent(cache.Generation, 1, "fresh");
        resume.SetResult();
        await loader;
        Assert.True(cache.TryGetValue(1, out var value));
        Assert.Equal("fresh", value);
        Assert.True(cache.TryGetValue(2, out _));
    }
}
