using Fako;
using Xunit;

namespace Fako.Tests;

/// <summary>ChangelogParser（WPF に依存しない純粋な行パース）の検証。</summary>
public class ChangelogParserTests
{
    [Fact]
    public void Heading_IsClassifiedByLevel()
    {
        var rows = ChangelogParser.Parse("# タイトル風見出し2\n## 見出し2\n### 見出し3");

        Assert.Equal(2, rows.Count);
        Assert.Equal(ChangelogRowKind.Heading2, rows[0].Kind);
        Assert.Equal("見出し2", rows[0].Text);
        Assert.Equal(ChangelogRowKind.Heading3, rows[1].Kind);
        Assert.Equal("見出し3", rows[1].Text);
    }

    [Fact]
    public void Heading1_AfterTitle_IsKept()
    {
        var row = Assert.Single(ChangelogParser.Parse("# ドキュメントタイトル\n# 2番目の見出し1"));

        Assert.Equal(ChangelogRowKind.Heading1, row.Kind);
        Assert.Equal("2番目の見出し1", row.Text);
    }

    [Fact]
    public void Bullet_StripsPrefix()
    {
        var rows = ChangelogParser.Parse("- 項目A\n- 項目B");

        Assert.All(rows, r => Assert.Equal(ChangelogRowKind.Bullet, r.Kind));
        Assert.Equal("項目A", rows[0].Text);
        Assert.Equal("項目B", rows[1].Text);
    }

    [Fact]
    public void BlankLine_BecomesSpacer()
    {
        var rows = ChangelogParser.Parse("段落1\n\n段落2");

        Assert.Equal(3, rows.Count);
        Assert.Equal(ChangelogRowKind.Spacer, rows[1].Kind);
        Assert.Equal(string.Empty, rows[1].Text);
    }

    [Fact]
    public void DocumentTitle_IsSkipped()
    {
        var row = Assert.Single(ChangelogParser.Parse("# Fako 変更履歴\n## v1.3.1"));

        Assert.Equal(ChangelogRowKind.Heading2, row.Kind);
        Assert.Equal("v1.3.1", row.Text);
    }

    [Fact]
    public void PlainText_BecomesParagraph()
    {
        var row = Assert.Single(ChangelogParser.Parse("ただの段落です"));

        Assert.Equal(ChangelogRowKind.Paragraph, row.Kind);
        Assert.Equal("ただの段落です", row.Text);
    }

    [Fact]
    public void Crlf_AndTrailingSpaces_AreTrimmed()
    {
        var rows = ChangelogParser.Parse("## 見出し \r\n- 項目 \r\n\r\n");

        Assert.Equal(3, rows.Count);
        Assert.Equal(("見出し", ChangelogRowKind.Heading2), (rows[0].Text, rows[0].Kind));
        Assert.Equal(("項目", ChangelogRowKind.Bullet), (rows[1].Text, rows[1].Kind));
        Assert.Equal(ChangelogRowKind.Spacer, rows[2].Kind);
    }

    [Fact]
    public void TrailingNewline_DoesNotAddExtraSpacer()
    {
        // 末尾の改行は実在しない空行なので、余分な Spacer を生成しない
        Assert.Single(ChangelogParser.Parse("段落1\n"));
        Assert.Equal(2, ChangelogParser.Parse("段落1\r\n段落2\r\n").Count);
    }

    [Fact]
    public void RealChangelogShape_ParsesIntoExpectedKinds()
    {
        // CHANGELOG.md と同じ構造（タイトル＋バージョン見出し＋節見出し＋箇条書き）の通し確認
        var markdown = string.Join('\n',
            "# Fako 変更履歴",
            "",
            "## v1.3.1 (2026-12-01)",
            "",
            "### 改善",
            "- フェンスのメニューを統一",
            "- 性能を改善",
            "");

        var rows = ChangelogParser.Parse(markdown);

        Assert.Equal(
        [
            ChangelogRowKind.Spacer,
            ChangelogRowKind.Heading2,
            ChangelogRowKind.Spacer,
            ChangelogRowKind.Heading3,
            ChangelogRowKind.Bullet,
            ChangelogRowKind.Bullet,
        ], rows.Select(r => r.Kind));
    }
}
