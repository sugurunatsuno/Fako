using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// 「存在しない項目のタグを整理」（<see cref="TagCleanupPlanner"/>）のテスト。
/// <para>
/// 対象にするのは不在を確認できた <see cref="TagPathStatus.Missing"/> だけで、
/// 接続できない <see cref="TagPathStatus.Unknown"/> は外さない（実在する可能性があるため）。
/// 確認ダイアログの後にもう一度選別し、その間に戻ってきた／切れたものを落とす。
/// 保存は最新のタグストアに対して行い、実際にタグが付いているものだけを外す。
/// </para>
/// </summary>
public sealed class TagCleanupPlannerTests
{
    private const string GoneA = @"C:\Docs\gone-a.txt";
    private const string GoneB = @"C:\Docs\gone-b.txt";
    private const string Alive = @"C:\Docs\alive.txt";
    private const string Locked = @"C:\locked\denied.txt";
    private const string Share = @"\\nas\share\a.txt";

    private static Func<string, TagPathStatus> Statuses(params (string Path, TagPathStatus Status)[] entries)
    {
        var map = new Dictionary<string, TagPathStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, status) in entries) map[path] = status;
        return path => map.TryGetValue(path, out var status) ? status : TagPathStatus.Missing;
    }

    // ------------------------------------------------------------------
    // 対象の選別（Missing のみ）
    // ------------------------------------------------------------------

    [Fact]
    public void SelectTargets_TakesOnlyConfirmedMissing()
    {
        var targets = TagCleanupPlanner.SelectTargets(
            new[] { Alive, GoneA, Locked, Share, GoneB },
            Statuses(
                (Alive, TagPathStatus.Present),
                (Locked, TagPathStatus.Unknown),
                (Share, TagPathStatus.Unknown)));

        // アクセス拒否・切断は「存在しない」ではないので対象にしない
        Assert.Equal(new[] { GoneA, GoneB }, targets.ToArray());
    }

    [Fact]
    public void SelectTargets_WhenEverythingIsUnreachable_IsEmpty()
    {
        var targets = TagCleanupPlanner.SelectTargets(
            new[] { Locked, Share },
            _ => TagPathStatus.Unknown);

        // 対象 0 件。件数表示も Missing だけで数えるので「0 件」になる
        Assert.Empty(targets);
    }

    [Fact]
    public void SelectTargets_IsStableForRepeatedMissing()
    {
        var probe = Statuses((GoneA, TagPathStatus.Missing));

        Assert.Equal(new[] { GoneA }, TagCleanupPlanner.SelectTargets(new[] { GoneA }, probe).ToArray());
        Assert.Equal(new[] { GoneA }, TagCleanupPlanner.SelectTargets(new[] { GoneA }, probe).ToArray());
    }

    [Fact]
    public void SelectTargets_PreservesOriginalOrder()
    {
        var targets = TagCleanupPlanner.SelectTargets(
            new[] { GoneB, Alive, GoneA }, Statuses((Alive, TagPathStatus.Present)));

        Assert.Equal(new[] { GoneB, GoneA }, targets.ToArray());
    }

    // ------------------------------------------------------------------
    // 確認後の再判定
    // ------------------------------------------------------------------

    [Fact]
    public void RecheckAfterConfirmation_DropsPathsThatCameBackOrBecameUnreachable()
    {
        var probeBefore = Statuses();   // すべて Missing
        var candidates = TagCleanupPlanner.SelectTargets(new[] { Alive, GoneA, Locked, GoneB }, probeBefore);
        Assert.Equal(4, candidates.Count);

        // 確認ダイアログの間に、Alive は戻ってきて、Locked はアクセスできなくなった
        var probeAfter = Statuses(
            (Alive, TagPathStatus.Present),
            (Locked, TagPathStatus.Unknown));
        var confirmed = TagCleanupPlanner.SelectTargets(candidates, probeAfter);

        Assert.Equal(new[] { GoneA, GoneB }, confirmed.ToArray());
    }

    [Fact]
    public void RecheckAfterConfirmation_WhenNothingIsMissingAnymore_IsEmpty()
    {
        var candidates = TagCleanupPlanner.SelectTargets(new[] { GoneA }, Statuses());

        var confirmed = TagCleanupPlanner.SelectTargets(
            candidates,
            Statuses((GoneA, TagPathStatus.Present)));

        Assert.Empty(confirmed);
    }

    // ------------------------------------------------------------------
    // 最新ストアからの解除（ファイルシステムには触らない）
    // ------------------------------------------------------------------

    private static RustyfilesTagStore StoreWithTag(params string[] paths)
    {
        var store = new RustyfilesTagStore
        {
            Defs = new List<RustyfilesTagDef>
            {
                new() { Id = 1, Name = "Work", Color = "#FF0000" },
                new() { Id = 2, Name = "Later", Color = "#00FF00" },
            },
            NextId = 3,
        };
        foreach (var path in paths)
        {
            store.Items.Add(new RustyfilesTaggedItem { Path = path, Tags = new List<int> { 1 } });
        }
        return store;
    }

    [Fact]
    public void RemoveTag_RemovesOnlyPathsThatActuallyHaveTheTag()
    {
        var store = StoreWithTag(GoneA, Alive);
        store.Items.Add(new RustyfilesTaggedItem { Path = GoneB, Tags = new List<int> { 2 } });

        // GoneB は別のタグしか付いていない（確認の間に外された等）。件数にも数えない
        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA, GoneB }, tagId: 1);

        Assert.Equal(1, removed);
        Assert.DoesNotContain(store.Items, i => i.Tags.Contains(1) && i.Path.Contains("gone-a", StringComparison.OrdinalIgnoreCase));
        // 別のタグは残す
        Assert.Contains(store.Items, i => i.Tags.Contains(2));
    }

    [Fact]
    public void RemoveTag_WhenTheTagWasAlreadyRemovedExternally_RemovesNothing()
    {
        var store = StoreWithTag(Alive);

        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA }, tagId: 1);

        Assert.Equal(0, removed);
        Assert.Single(store.Items);
    }

    [Fact]
    public void RemoveTag_KeepsOtherTagsOnTheSamePath()
    {
        var store = StoreWithTag(GoneA);
        store.Items.Single().Tags.Add(2);

        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA }, tagId: 1);

        Assert.Equal(1, removed);
        // タグが 1 つも無くなった item だけが消える（他のタグが残る item は残す）
        Assert.Contains(store.Items, i => i.Tags.Contains(2));
        Assert.DoesNotContain(store.Items, i => i.Tags.Contains(1));
    }

    [Fact]
    public void RemoveTag_MatchesPathsRegardlessOfNotation()
    {
        var store = StoreWithTag(@"C:\Docs\gone-a.txt");

        // 大文字小文字・末尾の区切りの違いは同じファイルとして扱う（TagPath.Key と同じ規則）
        int removed = TagCleanupPlanner.RemoveTag(store, new[] { @"c:\docs\GONE-A.TXT" }, tagId: 1);

        Assert.Equal(1, removed);
        Assert.DoesNotContain(store.Items, i => i.Tags.Contains(1));
    }

    [Fact]
    public void RemoveTag_WithDuplicateKeys_UsesFirstItemPerLookup()
    {
        var store = StoreWithTag();
        var first = new RustyfilesTaggedItem { Path = GoneA, Tags = new List<int> { 2 } };
        var second = new RustyfilesTaggedItem { Path = @"c:\docs\GONE-A.TXT", Tags = new List<int> { 1 } };
        store.Items.Add(first);
        store.Items.Add(second);

        // GetTagsForPath / SetTag と同じく先頭の item だけを見るので 2 番目は外れない
        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA }, tagId: 1);

        Assert.Equal(0, removed);
        Assert.Equal(new[] { 2 }, first.Tags);
        Assert.Equal(new[] { 1 }, second.Tags);
    }

    [Fact]
    public void RemoveTag_AfterRemovingDuplicateKeyItem_FindsTheNextDuplicate()
    {
        var store = StoreWithTag();
        var first = new RustyfilesTaggedItem { Path = GoneA, Tags = new List<int> { 1 } };
        var second = new RustyfilesTaggedItem { Path = GoneA + "\\", Tags = new List<int> { 1 } };
        store.Items.Add(first);
        store.Items.Add(second);

        // 同じパスが 2 回来たとき、2 回目は残っている重複 item に当たる
        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA, GoneA }, tagId: 1);

        Assert.Equal(2, removed);
        Assert.Empty(store.Items);
    }

    [Fact]
    public void RemoveTag_IgnoresTagIdsWithoutADefinition()
    {
        var store = StoreWithTag(GoneA);
        store.Defs.Clear();

        // GetTagsForPath は Defs に無い id を返さないため、付与だけ残っていても外さない
        int removed = TagCleanupPlanner.RemoveTag(store, new[] { GoneA }, tagId: 1);

        Assert.Equal(0, removed);
        Assert.Single(store.Items);
        Assert.Equal(new[] { 1 }, store.Items.Single().Tags);
    }

    [Fact]
    public void RemoveTag_IgnoresEmptyPaths()
    {
        var store = StoreWithTag(GoneA);

        int removed = TagCleanupPlanner.RemoveTag(store, new[] { "", null!, GoneA }, tagId: 1);

        Assert.Equal(1, removed);
        Assert.Empty(store.Items);
    }
}
