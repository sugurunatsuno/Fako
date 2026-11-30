using Fako.Interop;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

public sealed class RustyfilesIntegrationTests
{
    [Fact]
    public void ParseToml_ReadsSettingsColumnsAndMenu()
    {
        const string toml = """
            # Sample Rustyfiles settings.toml
            theme = "dark"
            accent_color = "#3B82F6"
            background_opacity = 0.35
            compact_items = true
            show_extensions = false
            folders_first = true
            files_first = false
            binary_prefixes = true
            decimal_sizes = false
            text_editor_path = 'C:\Tools\Code.exe'

            [columns]
            created = true
            modified = true
            kind = false
            size = true
            tags = true
            sync = false
            git = true
            git_author = true
            name_width = 250
            order = [
                "tags",
                "size",
                "modified",
            ]
            widths = [
                160,
                140,
                130,
                95,
            ]
            extra_widths = [110, 85, 90]

            [menu]
            compress = false
            copy_path = true
            open_in_new_tab = true
            tags = true
            terminal = false
            shell_submenu = true
            """;

        var s = RustyfilesSettings.ParseToml(toml);
        Assert.Equal("dark", s.Theme);
        Assert.Equal("#3B82F6", s.AccentColor);
        Assert.Equal(0.35, s.BackgroundOpacity, 3);
        Assert.True(s.CompactItems);
        Assert.False(s.ShowExtensions);
        Assert.True(s.BinaryPrefixes);
        Assert.Equal(@"C:\Tools\Code.exe", s.TextEditorPath);

        Assert.True(s.Columns.Created);
        Assert.False(s.Columns.Kind);
        Assert.True(s.Columns.GitAuthor);
        Assert.Equal(250, s.Columns.NameWidth);
        Assert.Equal(new[] { "tags", "size", "modified" }, s.Columns.Order);
        Assert.Equal(new[] { 160.0, 140.0, 130.0, 95.0 }, s.Columns.Widths);

        Assert.False(s.Menu.Compress);
        Assert.True(s.Menu.CopyPath);
        Assert.False(s.Menu.Terminal);
        Assert.True(s.Menu.ShellSubmenu);
    }

    [Fact]
    public void DetailColumns_FromRustyfilesAndNormalize_RespectOrderAndKeepNameFirst()
    {
        var rf = new RustyfilesColumnSettings
        {
            Modified = true,
            Created = true,
            Kind = false,
            Size = true,
            Tags = true,
            Order = new List<string> { "tags", "size" },
            Widths = new List<double> { 150, 145, 130, 95 },
            ExtraWidths = new List<double> { 125, 80, 90 },
        };

        var cols = DetailColumnConfig.FromRustyfiles(rf);
        Assert.Equal(DetailColumnId.Name, cols[0].Id);
        Assert.True(cols[0].Visible);
        Assert.Equal(DetailColumnId.Tags, cols[1].Id);
        Assert.Equal(125, cols[1].Width);
        Assert.Equal(DetailColumnId.Size, cols[2].Id);
        Assert.Equal(95, cols[2].Width);
        Assert.False(cols.First(c => c.Id == DetailColumnId.Kind).Visible);

        // Normalize moves Name back to index 0, forces Name visible, and backfills missing columns
        var partial = new List<DetailColumnConfig>
        {
            new() { Id = DetailColumnId.Size, Visible = true, Width = 10 }, // clamped to 40
            new() { Id = DetailColumnId.Name, Visible = false, Width = 300 },
        };
        var normalized = DetailColumnConfig.Normalize(partial, rf);
        Assert.Equal(DetailColumnId.Name, normalized[0].Id);
        Assert.True(normalized[0].Visible);
        Assert.Equal(DetailColumnId.Size, normalized[1].Id);
        Assert.Equal(40, normalized[1].Width);
        Assert.Equal(Enum.GetValues<DetailColumnId>().Length, normalized.Count);
    }

    [Fact]
    public void TagStore_AssignRemoveAndRoundTripJson()
    {
        // 既定タグは捏造しない（Rustyfiles がタグを作るまで tags.json は存在しない）ため、空から始める
        var store = RustyfilesTagStore.Empty();
        var work = store.AddTagDef("Work", "#14B8A6")!;
        var home = store.AddTagDef("Home", "#22C55E")!;
        Assert.Equal(1, work.Id);
        Assert.Equal(2, home.Id);
        Assert.Equal(3, store.NextId);

        const string fileA = @"C:\Docs\plan.md";
        const string fileB = @"C:\Docs\notes.txt";
        Assert.True(store.SetTag(fileA, work.Id, assign: true));
        Assert.True(store.SetTag(fileA, home.Id, assign: true));
        Assert.True(store.SetTag(fileB, work.Id, assign: true));
        Assert.False(store.SetTag(fileA, work.Id, assign: true)); // duplicate no-op

        var json = store.ToJson();
        var reloaded = RustyfilesTagStore.ParseJson(json);

        var workPaths = reloaded.GetPathsForTag(work.Id);
        Assert.Equal(2, workPaths.Count);
        Assert.Contains(fileA, workPaths);
        Assert.Contains(fileB, workPaths);

        var tagsA = reloaded.GetTagsForPath(fileA);
        Assert.Equal(2, tagsA.Count);

        Assert.True(reloaded.SetTag(fileA, work.Id, assign: false));
        Assert.Single(reloaded.GetTagsForPath(fileA));
    }

    [Fact]
    public void SingleInstanceIpc_ParsesAddPortalArg()
    {
        Assert.Equal(@"C:\Users\sugur\Downloads",
            SingleInstanceIpc.ParseAddPortalArg(new[] { "--add-portal", @"C:\Users\sugur\Downloads" }));
        Assert.Null(SingleInstanceIpc.ParseAddPortalArg(new[] { "--other" }));
        Assert.Null(SingleInstanceIpc.ParseAddPortalArg(Array.Empty<string>()));
    }

    [Fact]
    public void FormatSize_RespectsBinaryAndDecimalSettings()
    {
        var standard = new RustyfilesSettings { BinaryPrefixes = false, DecimalSizes = false };
        var binary = new RustyfilesSettings { BinaryPrefixes = true, DecimalSizes = false };
        var dec = new RustyfilesSettings { BinaryPrefixes = false, DecimalSizes = true };

        Assert.Equal("1 KB", RustyfilesBridge.FormatSize(1024, standard));
        Assert.Equal("1 KiB", RustyfilesBridge.FormatSize(1024, binary));
        Assert.Equal("1 KB", RustyfilesBridge.FormatSize(1000, dec));
    }
}
