using Fako.Models;
using Xunit;

namespace Fako.Tests;

public sealed class ListingCollectionTests
{
    private static FenceItem Item(string path, string name, long size = 1, DateTime? modified = null) =>
        new(path, name, true, false, "テキスト", size, modified ?? DateTime.MinValue, null);

    [Fact]
    public void Apply_keeps_identical_items_at_their_positions()
    {
        var a = Item(@"C:\a.txt", "a");
        var b = Item(@"C:\b.txt", "b");
        var list = new ListingCollection();
        list.Apply([a, b]);

        var changed = list.Apply([a, b]);

        Assert.Equal(0, changed);
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
    }

    [Fact]
    public void Apply_treats_a_relisted_item_with_the_same_content_as_unchanged()
    {
        var a = Item(@"C:\a.txt", "a");
        var b = Item(@"C:\b.txt", "b");
        var list = new ListingCollection();
        list.Apply([a, b]);

        // 一覧の再取得は毎回新しいインスタンスを作る
        var changed = list.Apply([Item(@"C:\a.txt", "a"), Item(@"C:\b.txt", "b")]);

        Assert.Equal(0, changed);
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
    }

    [Fact]
    public void Apply_replaces_only_the_item_that_changed()
    {
        var a = Item(@"C:\a.txt", "a");
        var b = Item(@"C:\b.txt", "b");
        var list = new ListingCollection();
        list.Apply([a, b]);
        var newer = Item(@"C:\b.txt", "b", size: 42);

        var changed = list.Apply([Item(@"C:\a.txt", "a"), newer]);

        Assert.Equal(1, changed);
        Assert.Same(a, list[0]);
        Assert.Same(newer, list[1]);
    }

    [Fact]
    public void Apply_keeps_a_loaded_icon_when_the_content_is_unchanged()
    {
        var a = Item(@"C:\a.txt", "a");
        var list = new ListingCollection();
        list.Apply([a]);
        var withIcon = new FenceItem(a.Path, a.Name, a.Exists, a.IsFolder, a.TypeName, a.Size, a.Modified, null);
        list.Replace(0, withIcon);

        var changed = list.Apply([Item(@"C:\a.txt", "a")]);

        Assert.Equal(0, changed);
        Assert.Same(withIcon, list[0]);
    }

    [Fact]
    public void Apply_inserts_new_item_in_place()
    {
        var a = Item(@"C:\a.txt", "a");
        var b = Item(@"C:\b.txt", "b");
        var c = Item(@"C:\c.txt", "c");
        var list = new ListingCollection();
        list.Apply([a, c]);

        list.Apply([a, b, c]);

        Assert.Equal([a, b, c], list);
    }

    [Fact]
    public void Apply_removes_deleted_items()
    {
        var a = Item(@"C:\a.txt", "a");
        var b = Item(@"C:\b.txt", "b");
        var list = new ListingCollection();
        list.Apply([a, b]);

        var changed = list.Apply([a]);

        Assert.Equal(1, changed);
        Assert.Equal([a], list);
    }

    [Fact]
    public void Apply_raises_a_single_replace_event_for_an_icon()
    {
        var a = Item(@"C:\a.txt", "a");
        var list = new ListingCollection();
        list.Apply([a]);
        var events = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);

        list.Replace(0, new FenceItem(a.Path, a.Name, a.Exists, a.IsFolder, a.TypeName, a.Size, a.Modified, null));

        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Replace], events);
    }

    [Fact]
    public void Replace_ignores_out_of_range_and_identical_items()
    {
        var a = Item(@"C:\a.txt", "a");
        var list = new ListingCollection();
        list.Apply([a]);

        Assert.False(list.Replace(5, a));
        Assert.False(list.Replace(-1, a));
        Assert.False(list.Replace(0, a));
    }
}
