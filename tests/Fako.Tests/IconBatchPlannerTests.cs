using Fako.Models;
using Xunit;

namespace Fako.Tests;

public sealed class IconBatchPlannerTests
{
    [Fact]
    public void Priority_indices_come_first_and_are_bounded_by_the_batch_size()
    {
        var fetched = new bool[100];

        var batch = IconBatchPlanner.Next(100, [5, 6, 7, 8, 9], fetched, batchSize: 3);

        Assert.Equal([5, 6, 7], batch);
    }

    [Fact]
    public void Fetched_and_duplicate_indices_are_skipped()
    {
        var fetched = new bool[20];
        fetched[1] = true;
        fetched[3] = true;

        var batch = IconBatchPlanner.Next(20, [1, 2, 3, 4, 4], fetched, batchSize: 10);

        Assert.Equal([2, 4], batch);
    }

    [Fact]
    public void Out_of_range_indices_are_ignored()
    {
        var fetched = new bool[5];

        var batch = IconBatchPlanner.Next(5, [-1, 5, 99, 2], fetched, batchSize: 10);

        Assert.Equal([2], batch);
    }

    [Fact]
    public void Returns_empty_when_everything_visible_is_fetched()
    {
        var fetched = new bool[10];
        Array.Fill(fetched, true);

        var batch = IconBatchPlanner.Next(10, [0, 1, 2], fetched, batchSize: 8);

        Assert.Empty(batch);
    }

    [Fact]
    public void Returns_empty_for_an_empty_list()
    {
        Assert.Empty(IconBatchPlanner.Next(0, [], [], batchSize: 8));
    }

    [Fact]
    public void Detail_style_visible_subset_maps_to_those_indices()
    {
        // Details 表示では実体化されている項目が飛び飛びになることがある
        var fetched = new bool[3000];

        var batch = IconBatchPlanner.Next(3000, [900, 901, 902], fetched, batchSize: 64);

        Assert.Equal([900, 901, 902], batch);
        Assert.All(batch, i => Assert.False(fetched[i]));
    }
}
