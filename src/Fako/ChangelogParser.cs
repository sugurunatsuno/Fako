namespace Fako;

/// <summary>CHANGELOG.md の 1 行を表す種別。</summary>
internal enum ChangelogRowKind
{
    Heading1,
    Heading2,
    Heading3,
    Bullet,
    Paragraph,
    Spacer,
}

/// <summary>パース結果の 1 行。Kind に応じた WPF 要素はウィンドウ側で生成する。</summary>
/// <param name="Kind">行種別。</param>
/// <param name="Text">記法の接頭辞（"#" や "- "）を除いた本文。Spacer では空文字列。</param>
internal sealed record ChangelogRow(ChangelogRowKind Kind, string Text);

/// <summary>
/// 軽量なマークダウンを行のリストに変換する純粋関数（WPF に依存しないので単体テスト可能）。
/// 対応記法は #/##/### 見出し、"- " 箇条書き、通常段落のみ。
/// 太字・コード・ネスト箇条書きは未対応（記号がそのまま表示される）。
/// ドキュメントタイトル（最初の "# " 行）はウィンドウの固定ヘッダーと二重表示になるためスキップする。
/// </summary>
internal static class ChangelogParser
{
    public static IReadOnlyList<ChangelogRow> Parse(string markdown)
    {
        var rows = new List<ChangelogRow>();
        var titleSkipped = false;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r').TrimEnd();
            if (line.Length == 0)
            {
                rows.Add(new ChangelogRow(ChangelogRowKind.Spacer, string.Empty));
                continue;
            }
            // 最初の "# " 行だけがドキュメントタイトル。それ以降の "# " は通常の見出しとして扱う
            if (!titleSkipped && line.StartsWith("# ", StringComparison.Ordinal))
            {
                titleSkipped = true;
                continue;
            }
            if (line.StartsWith("### ", StringComparison.Ordinal)) rows.Add(new ChangelogRow(ChangelogRowKind.Heading3, line[4..]));
            else if (line.StartsWith("## ", StringComparison.Ordinal)) rows.Add(new ChangelogRow(ChangelogRowKind.Heading2, line[3..]));
            else if (line.StartsWith("# ", StringComparison.Ordinal)) rows.Add(new ChangelogRow(ChangelogRowKind.Heading1, line[2..]));
            else if (line.StartsWith("- ", StringComparison.Ordinal)) rows.Add(new ChangelogRow(ChangelogRowKind.Bullet, line[2..]));
            else rows.Add(new ChangelogRow(ChangelogRowKind.Paragraph, line));
        }
        return rows;
    }
}
