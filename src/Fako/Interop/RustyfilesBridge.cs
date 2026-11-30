using System.Diagnostics;
using System.IO;
using System.Text;
using Fako.Models;

namespace Fako.Interop;

/// <summary>
/// Rustyfiles（%APPDATA%\rustyfiles / %LOCALAPPDATA%\rustyfiles）との連携ブリッジ。
/// settings.toml・tags.json の読み書きと、Rustyfiles プロセスの起動を担う。
/// </summary>
internal static class RustyfilesBridge
{
    private static readonly object Gate = new();
    private static DateTime _settingsStamp;
    private static RustyfilesSettings? _settingsCache;
    private static string? _lastSettingsFailure;
    private static DateTime _tagsStamp;
    private static RustyfilesTagStore? _tagsCache;
    private static bool _tagsUnreadable;
    private static string? _lastTagsFailure;

    // Rustyfiles が settings.toml / tags.json を書き込んでいる最中に読むと、共有違反や途中までの内容になる。
    // 数回だけ短く待って読み直す（体感を損なわない範囲に留める）。
    private const int ReadAttempts = 3;
    private static readonly int[] ReadDelaysMs = { 20, 45 };

    /// <summary>テスト用: settings.toml のパスを差し替える（null で実際の %APPDATA% に戻す）。</summary>
    internal static string? SettingsPathOverride { get; set; }

    /// <summary>テスト用: tags.json のパスを差し替える（null で実際の %APPDATA% に戻す）。</summary>
    internal static string? TagsPathOverride { get; set; }

    /// <summary>%APPDATA%\rustyfiles（Rustyfiles の設定・タグの置き場所）。</summary>
    public static string RoamingDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rustyfiles");

    public static string LocalDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rustyfiles");

    public static string SettingsPath => SettingsPathOverride ?? Path.Combine(RoamingDir, "settings.toml");

    /// <summary>tags.json のパス（テスト時は差し替え）。</summary>
    public static string TagsPath => TagsPathOverride ?? Path.Combine(RoamingDir, "tags.json");

    /// <summary>
    /// tags.json が存在するが読めない（壊れている）状態か。true の間は <see cref="SaveTags"/> が
    /// 書き込みを拒否する。直近の <see cref="LoadTags"/> の結果を返す。
    /// </summary>
    public static bool TagsUnreadable
    {
        get { lock (Gate) return _tagsUnreadable; }
    }

    /// <summary>インストール済みの rustyfiles.exe パス。見つからなければ null。</summary>
    public static string? FindExecutable()
    {
        string current = Path.Combine(LocalDir, "current", "rustyfiles.exe");
        if (File.Exists(current)) return current;
        string root = Path.Combine(LocalDir, "rustyfiles.exe");
        if (File.Exists(root)) return root;
        return null;
    }

    public static bool IsInstalled => FindExecutable() is not null || Directory.Exists(RoamingDir);

    /// <summary>settings.toml を読み込む（更新日時が変わっていなければキャッシュを返す）。</summary>
    public static RustyfilesSettings LoadSettings()
    {
        lock (Gate)
        {
            var path = SettingsPath;
            if (!File.Exists(path))
            {
                // ファイルが無いときだけ新規に既定値を返す
                _settingsCache ??= new RustyfilesSettings();
                return _settingsCache;
            }

            var stamp = File.GetLastWriteTimeUtc(path);
            if (_settingsCache is not null && stamp == _settingsStamp)
                return _settingsCache;

            if (!TryReadSharedText(path, out var text, out var readFailure))
            {
                ReportSettingsFailure(path, stamp, readFailure);
                _settingsCache ??= new RustyfilesSettings();
                return _settingsCache;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                // Rustyfiles がまだ何も書いていない初期状態。ここだけは既定値で置き換えてよい
                _settingsCache = new RustyfilesSettings();
                _settingsStamp = stamp;
                _lastSettingsFailure = null;
                return _settingsCache;
            }

            if (!RustyfilesSettings.TryParseToml(text, out var settings, out var parseFailure))
            {
                // 途中まで読めた内容で既定値に置き換えない。_settingsStamp は更新せず次回再試行する
                _settingsCache ??= new RustyfilesSettings();
                ReportSettingsFailure(path, stamp, parseFailure);
                return _settingsCache;
            }

            _settingsCache = settings;
            _settingsStamp = stamp;
            _lastSettingsFailure = null;
            return _settingsCache;
        }
    }

    /// <summary>
    /// settings.toml / tags.json を読む。書き込み中は共有違反になることがあるため、少し待って数回再試行する。
    /// 読み取りには FileShare.ReadWrite を付け、書き込み中の排他を避ける。
    /// </summary>
    private static bool TryReadSharedText(string path, out string text, out string? failure)
    {
        text = "";
        failure = null;
        for (int attempt = 0; attempt < ReadAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = ex.Message;
                if (attempt < ReadAttempts - 1)
                    Thread.Sleep(ReadDelaysMs[Math.Min(attempt, ReadDelaysMs.Length - 1)]);
            }
        }
        return false;
    }

    /// <summary>
    /// 読み取り失敗を記録する。同じ失敗（更新日時＋理由）が続く間はログを 1 回に抑えつつ、
    /// 次回の呼び出しでは再試行させる（_settingsStamp は更新しない）。
    /// </summary>
    private static void ReportSettingsFailure(string path, DateTime stamp, string? reason)
    {
        var signature = $"{stamp.Ticks}|{reason}";
        if (string.Equals(_lastSettingsFailure, signature, StringComparison.Ordinal)) return;
        _lastSettingsFailure = signature;
        Log.Info($"警告: Rustyfiles の settings.toml を読み取れないため、前回の設定を保持します: {reason} ({path})");
    }

    /// <summary>
    /// tags.json を読み込む。ファイルが無ければ「タグ定義なし」を返す
    /// （Rustyfiles は最初にタグを付けたときに自ら作るので、こちらからは作らない）。
    /// <para>
    /// 返るインスタンスはキャッシュと共有されるため、<b>書き換えてはいけない</b>（copy-on-write）。
    /// 変更したいときは <see cref="LoadTagsSnapshot"/> で複製し、保存に成功したら
    /// <see cref="SaveTags"/> にキャッシュを差し替えさせる。列挙（<c>GetPathsForTag</c> 等）は
    /// 公開中のインスタンスをそのまま読んでよい（一度公開したインスタンスは変更されないため）。
    /// </para>
    /// </summary>
    public static RustyfilesTagStore LoadTags()
    {
        // キャッシュ・stamp・読み取り可否の遷移はすべてこのロック内で行う（途中まで読めた内容で
        // 上書きしないため）。ファイル読み取りは共有違反時の短い再試行を含むが、通常は数 ms で終わる。
        lock (Gate)
        {
            var path = TagsPath;
            if (!File.Exists(path))
            {
                // 不在＝タグ無し。既定タグを捏造せず、読むだけでファイルも作らない。
                // Rustyfiles が作り次第すぐ読めるよう、キャッシュは持たない
                _tagsCache = null;
                _tagsStamp = default;
                _tagsUnreadable = false;
                _lastTagsFailure = null;
                return RustyfilesTagStore.Empty();
            }

            var stamp = File.GetLastWriteTimeUtc(path);
            if (_tagsCache is not null && !_tagsUnreadable && stamp == _tagsStamp)
                return _tagsCache;

            if (!TryReadSharedText(path, out var text, out var readFailure))
            {
                // 書き込み中の共有違反など。直前まで読めていた内容は保持し、次回読み直す
                ReportTagsFailure(path, stamp, readFailure);
                _tagsUnreadable = true;
                _tagsCache ??= RustyfilesTagStore.Empty();
                _tagsStamp = default;
                return _tagsCache;
            }

            if (!RustyfilesTagStore.TryParseJson(text, out var store, out var parseFailure))
            {
                // 壊れたファイルは上書きしない（読み取り専用）。_tagsStamp は更新せず、次回も読み直す
                ReportTagsFailure(path, stamp, parseFailure);
                _tagsUnreadable = true;
                _tagsCache = RustyfilesTagStore.Empty();
                _tagsStamp = default;
                return _tagsCache;
            }

            _tagsCache = store;
            _tagsStamp = stamp;
            _tagsUnreadable = false;
            _lastTagsFailure = null;
            return _tagsCache;
        }
    }

    /// <summary>
    /// 公開中のタグストアの独立した複製を返す（copy-on-write 用）。
    /// 内容を変更して保存する場合や、背景スレッドで参照する場合はこちらを使う。
    /// 公開中のインスタンスは変更されないので、複製の作成そのものはロックを必要としない
    /// （ロックを持つのは <see cref="LoadTags"/> のキャッシュ読み出しの間だけ）。
    /// </summary>
    internal static RustyfilesTagStore LoadTagsSnapshot() => LoadTags().Clone();

    /// <summary>
    /// tags.json を原子的に保存する。壊れている（読み取れない）ファイルは上書きせず false を返す。
    /// 書き込み前に next_id を「既存の最大 id + 1」へ揃える（引数のストアもその値になる）。
    /// <para>
    /// 成功すると引数のインスタンスがそのままキャッシュとして公開される。以後そのインスタンスを
    /// 書き換えると別スレッドの列挙とぶつかるので、呼び出し側は保存後にもう触らないこと
    /// （変更したいときは <see cref="LoadTagsSnapshot"/> で複製を取り直す）。
    /// </para>
    /// </summary>
    public static bool SaveTags(RustyfilesTagStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        lock (Gate)
        {
            var path = TagsPath;

            // 読めない tags.json を上書きするとユーザーのタグが消える。読めると確認できるまで書かない
            if (_tagsUnreadable)
            {
                ReportTagsFailure(path, default, "読み取り専用のため書き込みを中止しました");
                return false;
            }
            if (File.Exists(path) && !IsExistingTagsFileHealthy(path))
                return false;

            try
            {
                store.NormalizeNextId();
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, store.ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, path, overwrite: true);
                _tagsCache = store;
                _tagsStamp = File.GetLastWriteTimeUtc(path);
                _tagsUnreadable = false;
                _lastTagsFailure = null;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Rustyfiles の tags.json を保存できません", ex);
                return false;
            }
        }
    }

    /// <summary>既存の tags.json が読める（＝上書きしてよい）ことを確認する。</summary>
    private static bool IsExistingTagsFileHealthy(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (!TryReadSharedText(path, out var text, out var readFailure))
        {
            _tagsUnreadable = true;
            ReportTagsFailure(path, stamp, readFailure);
            return false;
        }
        if (RustyfilesTagStore.TryParseJson(text, out _, out var parseFailure)) return true;
        _tagsUnreadable = true;
        ReportTagsFailure(path, stamp, parseFailure);
        return false;
    }

    /// <summary>
    /// tags.json の読み取り・解析失敗を記録する。同じ失敗（更新日時＋理由）が続く間はログを 1 回に抑える。
    /// </summary>
    private static void ReportTagsFailure(string path, DateTime stamp, string? reason)
    {
        var signature = $"{stamp.Ticks}|{reason}";
        if (string.Equals(_lastTagsFailure, signature, StringComparison.Ordinal)) return;
        _lastTagsFailure = signature;
        Log.Info(
            $"警告: Rustyfiles の tags.json を読み取れないため、タグ無しとして扱い上書きしません" +
            $"（ユーザーのタグを保護）: {reason} ({path})");
    }

    public static void InvalidateTagsCache()
    {
        lock (Gate)
        {
            _tagsCache = null;
            _tagsStamp = default;
            _tagsUnreadable = false;
            _lastTagsFailure = null;
        }
    }

    public static void InvalidateSettingsCache()
    {
        lock (Gate) { _settingsCache = null; _settingsStamp = default; _lastSettingsFailure = null; }
    }

    /// <summary>
    /// 指定パスに付いている Rustyfiles タグ一覧を返す。読み取りだけなので公開中のインスタンスを
    /// そのまま使う（copy-on-write により、公開後のインスタンスは別スレッドから書き換わらない）。
    /// 同じ塊（フォルダー 1 回分など）で多数のパスを引く場合は、<paramref name="snapshot"/> に
    /// 1 回だけ取った <see cref="LoadTagsSnapshot"/> を渡すと、呼び出しごとの読み出しを省ける。
    /// </summary>
    /// <param name="snapshot">呼び出し側で 1 回だけ取ったタグストアの複製（省略時は公開中のストア）。</param>
    public static List<RustyfilesTagDef> GetTagsForPath(string path, RustyfilesTagStore? snapshot = null) =>
        (snapshot ?? LoadTags()).GetTagsForPath(path);

    /// <summary>
    /// 指定パスにタグを付与／解除して保存する（保存できなければ false）。
    /// 公開中のインスタンスは書き換えず、複製を変更してから保存する（copy-on-write）。
    /// </summary>
    public static bool ToggleTag(IEnumerable<string> paths, int tagId, bool assign)
    {
        // LoadTags の戻り値はキャッシュと共有されていて、一覧の列挙（Task.Run 上）が同時に読む。
        // ここで直接 SetTag すると列挙中に List が変わり、一覧の更新が例外で止まる。
        var store = LoadTagsSnapshot();
        bool changed = false;
        foreach (var p in paths)
        {
            if (store.SetTag(p, tagId, assign)) changed = true;
        }
        if (!changed) return false;

        // Gate は Monitor（再入可能）なので、SaveTags が同じスレッドでロックを取り直しても止まらない。
        if (SaveTags(store)) return true;

        // 書き込めなかった。公開中のキャッシュには手を付けていないので、変更した複製を捨てるだけでよい
        // （ディスクは読めた内容のまま＝読み取り専用の扱いを維持する）。
        return false;
    }

    /// <summary>Rustyfiles でフォルダー（またはファイルの親フォルダー）を開く。</summary>
    public static bool OpenInRustyfiles(string path, bool newWindow = false)
    {
        var exe = FindExecutable();
        if (exe is null)
        {
            ShellActions.OpenLocation(path);
            return false;
        }
        var target = Directory.Exists(path) ? path : (Path.GetDirectoryName(path) ?? path);
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            if (newWindow) psi.ArgumentList.Add("--new-window");
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Rustyfiles を起動できません: {target}", ex);
            return false;
        }
    }

    /// <summary>Rustyfiles の設定に従ってターミナルを開く。</summary>
    public static void OpenTerminal(string directory)
    {
        var dir = Directory.Exists(directory) ? directory : (Path.GetDirectoryName(directory) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var settings = LoadSettings();
        try
        {
            if (!string.IsNullOrWhiteSpace(settings.TerminalPath) && File.Exists(settings.TerminalPath))
            {
                Process.Start(new ProcessStartInfo(settings.TerminalPath)
                {
                    WorkingDirectory = dir,
                    UseShellExecute = true,
                });
                return;
            }
            // Windows Terminal (wt.exe) を優先、無ければ PowerShell / cmd
            Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{dir}\"") { UseShellExecute = true });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("powershell.exe") { WorkingDirectory = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Error($"ターミナルを開けません: {dir}", ex);
            }
        }
    }

    /// <summary>Rustyfiles の設定にあるエディタで開く。</summary>
    public static bool OpenInEditor(string path)
    {
        var editor = LoadSettings().TextEditorPath;
        if (string.IsNullOrWhiteSpace(editor) || !File.Exists(editor)) return false;
        try
        {
            var psi = new ProcessStartInfo(editor) { UseShellExecute = false };
            psi.ArgumentList.Add(path);
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"エディタを起動できません: {editor}", ex);
            return false;
        }
    }

    /// <summary>Rustyfiles のサイズ表記設定（binary_prefixes / decimal_sizes）に合わせてフォーマットする。</summary>
    public static string FormatSize(long bytes, RustyfilesSettings? settings = null)
    {
        settings ??= LoadSettings();
        double unit = settings.DecimalSizes ? 1000.0 : 1024.0;
        string[] suffixes = settings.BinaryPrefixes && !settings.DecimalSizes
            ? new[] { "B", "KiB", "MiB", "GiB", "TiB" }
            : new[] { "B", "KB", "MB", "GB", "TB" };

        double value = bytes;
        int i = 0;
        while (value >= unit && i < suffixes.Length - 1)
        {
            value /= unit;
            i++;
        }
        return i == 0 ? $"{bytes:N0} B" : $"{value:0.#} {suffixes[i]}";
    }

    /// <summary>Rustyfiles の外観設定を FenceStyle に反映する。</summary>
    public static FenceStyle CreateRustyfilesStyle(bool darkMode)
    {
        var s = LoadSettings();
        // background_opacity (0.0 - 1.0) をフェンス背景の不透明度へマッピング（見やすさのため下限 0x78）
        byte alpha = (byte)Math.Clamp((int)Math.Round(0x78 + s.BackgroundOpacity * 0x70), 0x78, 0xEC);
        string bg = darkMode ? $"#{alpha:X2}1C1E22" : $"#{alpha:X2}F3F4F6";
        string titleBg = darkMode ? "#18FFFFFF" : "#14000000";
        string fg = darkMode ? "#FFF3F4F6" : "#FF18181B";
        string border = !string.IsNullOrWhiteSpace(s.AccentColor)
            ? s.AccentColor
            : (darkMode ? "#2EFFFFFF" : "#28000000");

        return new FenceStyle
        {
            Background = bg,
            TitleBackground = titleBg,
            TitleForeground = fg,
            TitleFontSize = 12.5,
            TitleBold = true,
            TitleAlignment = TitleAlign.Left,
            BorderColor = border,
            BorderThickness = 1,
            CornerRadius = 10,
            TextColor = fg,
            ItemFontSize = s.CompactItems ? 11.5 : 12.5,
            TextShadow = darkMode,
        };
    }
}
