using System.IO;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace Fako.Models;

/// <summary>デスクトップの項目を、ルールに従ってショートカット型フェンスへ振り分ける。</summary>
internal static class RuleEngine
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    private static readonly Dictionary<FileCategory, string[]> CategoryExtensions = new()
    {
        [FileCategory.Image] = new[] { "jpg", "jpeg", "png", "gif", "bmp", "webp", "heic", "heif", "tif", "tiff", "svg", "ico", "avif" },
        [FileCategory.Document] = new[] { "pdf", "doc", "docx", "xls", "xlsx", "xlsm", "ppt", "pptx", "txt", "csv", "md", "rtf", "odt", "ods", "odp", "one", "accdb", "mdb" },
        [FileCategory.Archive] = new[] { "zip", "7z", "rar", "lzh", "tar", "gz", "tgz", "bz2", "xz", "cab", "iso" },
        [FileCategory.Program] = new[] { "exe", "msi", "msix", "appx", "bat", "cmd", "ps1", "vbs", "jar", "com" },
        [FileCategory.Video] = new[] { "mp4", "mov", "avi", "mkv", "wmv", "webm", "m4v", "mpg", "mpeg" },
        [FileCategory.Audio] = new[] { "mp3", "wav", "m4a", "aac", "flac", "ogg", "wma" },
    };

    public static string CategoryLabel(FileCategory c) => c switch
    {
        FileCategory.Folder => "フォルダー",
        FileCategory.Shortcut => "ショートカット",
        FileCategory.Image => "画像",
        FileCategory.Document => "ドキュメント（PDF・Office・テキスト）",
        FileCategory.Archive => "圧縮ファイル",
        FileCategory.Program => "プログラム・スクリプト",
        FileCategory.Video => "動画",
        FileCategory.Audio => "音声",
        _ => c.ToString(),
    };

    public static string KindLabel(RuleKind k) => k switch
    {
        RuleKind.Extension => "拡張子",
        RuleKind.NamePattern => "名前（ワイルドカード）",
        RuleKind.Category => "種類",
        RuleKind.Regex => "名前（正規表現）",
        _ => k.ToString(),
    };

    /// <summary>条件の書き方が正しいか。正しくなければ理由を返す。</summary>
    public static string? Validate(SortRule rule)
    {
        switch (rule.Kind)
        {
            case RuleKind.Extension or RuleKind.NamePattern when SplitPatterns(rule.Pattern).Length == 0:
                return "条件が空です";
            case RuleKind.Category when !Enum.TryParse<FileCategory>(rule.Pattern, out _):
                return "種類を選んでください";
            case RuleKind.Regex:
                if (string.IsNullOrWhiteSpace(rule.Pattern)) return "条件が空です";
                try { _ = new Regex(rule.Pattern); }
                catch (ArgumentException ex) { return "正規表現が正しくありません: " + ex.Message; }
                break;
        }
        return null;
    }

    public static bool Matches(SortRule rule, string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        // 実体の種類が要るのは Extension / Category だけ。名前・正規表現の判定では照会しない。
        bool isFolder = (rule.Kind is RuleKind.Extension or RuleKind.Category) && Directory.Exists(path);
        return Matches(rule, name, isFolder);
    }

    private static bool Matches(SortRule rule, string name, bool isFolder)
    {
        var ext = isFolder ? "" : Path.GetExtension(name).TrimStart('.');

        switch (rule.Kind)
        {
            case RuleKind.Extension:
                return !isFolder && SplitPatterns(rule.Pattern)
                    .Any(p => Cmp.Equals(p.TrimStart('*').TrimStart('.'), ext));

            case RuleKind.NamePattern:
                return SplitPatterns(rule.Pattern)
                    .Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));

            case RuleKind.Category:
                if (!Enum.TryParse<FileCategory>(rule.Pattern, out var cat)) return false;
                return CategoryMatches(cat, ext, isFolder);

            case RuleKind.Regex:
                try { return Regex.IsMatch(name, rule.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)); }
                catch (Exception) { return false; }

            default:
                return false;
        }
    }

    private static bool CategoryMatches(FileCategory cat, string ext, bool isFolder) => cat switch
    {
        FileCategory.Folder => isFolder,
        FileCategory.Shortcut => !isFolder && (Cmp.Equals(ext, "lnk") || Cmp.Equals(ext, "url")),
        _ => !isFolder && CategoryExtensions.TryGetValue(cat, out var exts) && exts.Contains(ext, Cmp),
    };

    private static string[] SplitPatterns(string pattern) =>
        pattern.Split(new[] { ',', ';', ' ', '、', '　' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Apply 用に 1 回だけ前処理したルール。パターンの分割・正規表現のコンパイル・
    /// カテゴリの解析をパスごとに繰り返さない。
    /// </summary>
    private sealed class PreparedRule
    {
        public required SortRule Rule { get; init; }
        public required FenceConfig Fence { get; init; }
        /// <summary>Extension は <c>*</c> と <c>.</c> を除いた形、NamePattern はそのまま。</summary>
        public string[] Patterns { get; init; } = [];
        public Regex? CompiledRegex { get; init; }
        public FileCategory? Category { get; init; }

        /// <summary>判定に「実体がフォルダーか」の filesystem 照会が必要か。</summary>
        public bool NeedsFolder => Rule.Kind is RuleKind.Extension or RuleKind.Category;

        public bool Matches(string name, string ext, bool isFolder) => Rule.Kind switch
        {
            RuleKind.Extension => !isFolder && Patterns.Contains(ext, Cmp),
            RuleKind.NamePattern => Patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true)),
            RuleKind.Category => Category is { } cat && CategoryMatches(cat, ext, isFolder),
            RuleKind.Regex => RegexMatches(name),
            _ => false,
        };

        private bool RegexMatches(string name)
        {
            if (CompiledRegex is null) return false;
            try { return CompiledRegex.IsMatch(name); }
            catch (RegexMatchTimeoutException) { return false; }
        }
    }

    private static List<PreparedRule> PrepareRules(AppConfig config, IReadOnlyList<FenceConfig> pages)
    {
        var prepared = new List<PreparedRule>();
        foreach (var rule in config.Rules)
        {
            if (!rule.Enabled || Validate(rule) is not null) continue;

            var fence = pages.FirstOrDefault(f => f.Id == rule.TargetFenceId && f.Mode == FenceMode.Shortcuts);
            if (fence is null) continue;

            Regex? regex = null;
            if (rule.Kind == RuleKind.Regex)
            {
                try { regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)); }
                catch (ArgumentException) { continue; }
            }

            FileCategory? category = null;
            if (rule.Kind == RuleKind.Category && Enum.TryParse<FileCategory>(rule.Pattern, out var cat))
                category = cat;

            var patterns = rule.Kind is RuleKind.Extension or RuleKind.NamePattern
                ? SplitPatterns(rule.Pattern)
                : [];
            if (rule.Kind == RuleKind.Extension)
                patterns = patterns.Select(p => p.TrimStart('*').TrimStart('.')).ToArray();

            prepared.Add(new PreparedRule
            {
                Rule = rule,
                Fence = fence,
                Patterns = patterns,
                CompiledRegex = regex,
                Category = category,
            });
        }
        return prepared;
    }

    /// <summary>
    /// どのフェンスにも入っていないデスクトップ項目にルールを当て、該当フェンスへ追加する。
    /// </summary>
    /// <returns>(振り分けたパス, 振り分け先フェンス Id) の一覧。</returns>
    public static List<(string Path, string FenceId)> Apply(AppConfig config)
    {
        var moved = new List<(string, string)>();
        if (!config.AutoSortEnabled) return moved;

        var pages = config.AllPages().ToList();
        var rules = PrepareRules(config, pages);
        if (rules.Count == 0) return moved;

        var fenced = pages.Where(f => f.Mode == FenceMode.Shortcuts).SelectMany(f => f.Items).ToHashSet(Cmp);
        var excluded = config.RuleExclusions.ToHashSet(Cmp);
        // 「フォルダーかどうか」が要るルールが 1 つも無ければ stat そのものを省く。
        bool anyNeedsFolder = rules.Any(r => r.NeedsFolder);

        foreach (var path in FolderListing.List(FolderListing.UserDesktop, FolderListing.CommonDesktop))
        {
            if (fenced.Contains(path) || excluded.Contains(path)) continue;

            var name = Path.GetFileName(path.TrimEnd('\\'));
            // stat は 1 パスにつき 1 回だけ（ルールの数だけ繰り返さない）。
            bool isFolder = anyNeedsFolder && Directory.Exists(path);
            var ext = isFolder ? "" : Path.GetExtension(name).TrimStart('.');

            foreach (var prepared in rules)
            {
                if (!prepared.Matches(name, ext, isFolder)) continue;
                prepared.Fence.Items.Add(path);
                fenced.Add(path);
                moved.Add((path, prepared.Fence.Id));
                break; // 最初に当てはまったルールだけ
            }
        }

        // 消えたファイルの除外記録は掃除する
        config.RuleExclusions.RemoveAll(p => !File.Exists(p) && !Directory.Exists(p));
        return moved;
    }
}
