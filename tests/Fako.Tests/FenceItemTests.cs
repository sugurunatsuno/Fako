using System.Reflection;
using System.Windows.Media;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// <see cref="FenceItem.WithIcon"/> の退行防止テスト。
/// <para>
/// アイコンの遅延読み込みは以前 <c>new FenceItem(...)</c> で項目を作り直していたため、
/// タグ・Git・作成日時などが落ちていた（詳細表示のタグ列がアイコン読み込み後に空になる）。
/// <see cref="FenceItem"/> にフィールドを足したときも取りこぼさないよう、引き継ぎを個別に確認し、
/// さらに公開プロパティを総当たりして固定する。
/// </para>
/// </summary>
public sealed class FenceItemTests
{
    private static readonly IReadOnlyList<RustyfilesTagDef> Tags = new[]
    {
        new RustyfilesTagDef { Id = 1, Name = "赤", Color = "#EF4444" },
        new RustyfilesTagDef { Id = 2, Name = "青", Color = "#3B82F6" },
    };

    /// <summary>全フィールドに「既定値ではない目印」を入れた項目。</summary>
    private static FenceItem CreateItem(ImageSource? icon = null) => new(
        @"C:\Docs\plan.md",
        "plan.md",
        exists: true,
        isFolder: false,
        typeName: "Markdown ファイル",
        size: 1234,
        modified: new DateTime(2026, 1, 2, 3, 4, 5),
        icon,
        created: new DateTime(2025, 12, 31, 23, 59, 58),
        tags: Tags,
        syncStatus: "同期済み",
        gitStatus: "変更あり",
        gitMessage: "件名を直した",
        gitAuthor: "作者",
        gitDate: "2026-01-02",
        gitHash: "abc1234",
        iconPx: 192);

    [Fact]
    public void WithIcon_ReplacesOnlyTheIcon()
    {
        var before = new DrawingImage();
        var after = new DrawingImage();
        var item = CreateItem(before);

        var updated = item.WithIcon(after);

        // 新しいインスタンスのアイコンだけが差し替わり、元のインスタンスは変わらない
        Assert.NotSame(item, updated);
        Assert.Same(after, updated.Icon);
        Assert.Same(before, item.Icon);
    }

    [Fact]
    public void WithIcon_CarriesEveryOtherField()
    {
        var item = CreateItem(new DrawingImage());

        var updated = item.WithIcon(new DrawingImage());

        Assert.Equal(@"C:\Docs\plan.md", updated.Path);
        Assert.Equal("plan.md", updated.Name);
        Assert.True(updated.Exists);
        Assert.False(updated.IsFolder);
        Assert.Equal("Markdown ファイル", updated.TypeName);
        Assert.Equal(1234, updated.Size);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), updated.Modified);
        Assert.Equal(new DateTime(2025, 12, 31, 23, 59, 58), updated.Created);
        Assert.Same(item.Tags, updated.Tags);
        Assert.Equal(new[] { "赤", "青" }, updated.Tags.Select(t => t.Name));
        Assert.Equal("同期済み", updated.SyncStatus);
        Assert.Equal("変更あり", updated.GitStatus);
        Assert.Equal("件名を直した", updated.GitMessage);
        Assert.Equal("作者", updated.GitAuthor);
        Assert.Equal("2026-01-02", updated.GitDate);
        Assert.Equal("abc1234", updated.GitHash);
        Assert.Equal(192, updated.IconPx);
    }

    [Fact]
    public void WithIcon_RecordsTheIconSize()
    {
        var item = CreateItem(new DrawingImage());

        var updated = item.WithIcon(new DrawingImage(), 64);

        Assert.Equal(64, updated.IconPx);
        // サイズを渡さない差し替えは、元の取得サイズを引き継ぐ。
        Assert.Equal(64, updated.WithIcon(new DrawingImage()).IconPx);
    }

    /// <summary>
    /// 公開プロパティを総当たりして、<see cref="FenceItem.Icon"/> 以外がすべて同じであることを確かめる。
    /// 新しいプロパティを足したときに WithIcon の引き継ぎ漏れがあれば、このテストが落ちる。
    /// </summary>
    [Fact]
    public void WithIcon_CarriesEveryPublicProperty()
    {
        var item = CreateItem(new DrawingImage());
        var updated = item.WithIcon(new DrawingImage());

        var properties = typeof(FenceItem)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.Name != nameof(FenceItem.Icon))
            .ToArray();

        Assert.NotEmpty(properties);
        foreach (var property in properties)
        {
            Assert.True(
                Equals(property.GetValue(item), property.GetValue(updated)),
                $"{property.Name} が WithIcon で引き継がれていません（元: {property.GetValue(item)} / 後: {property.GetValue(updated)}）");
        }
        // 比較したプロパティに Icon が混ざっていないこと（総当たりの対象を間違えていない確認）
        Assert.DoesNotContain(properties, p => p.Name == nameof(FenceItem.Icon));
    }
}
