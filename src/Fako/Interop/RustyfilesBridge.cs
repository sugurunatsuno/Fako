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

    // Rustyfiles が settings.toml を書き込んでいる最中に読むと、共有違反や途中までの内容になる。
    // 数回だけ短く待って読み直す（体感を損なわない範囲に留める）。
    private const int SettingsReadAttempts = 3;
    private static readonly int[] SettingsReadDelaysMs = { 20, 45 };

    /// <summary>テスト用: settings.toml のパスを差し替える（null で実際の %APPDATA% に戻す）。</summary>
    internal static string? SettingsPathOverride { get; set; }

    public static string RoamingDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rustyfiles");

    public static string LocalDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rustyfiles");

    public static string SettingsPath => SettingsPathOverride ?? Path.Combine(RoamingDir, "settings.toml");
    public static string TagsPath => Path.Combine(RoamingDir, "tags.json");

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

            if (!TryReadSettingsText(path, out var text, out var readFailure))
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
    /// settings.toml を読む。書き込み中は共有違反になることがあるため、少し待って数回再試行する。
    /// 読み取りには FileShare.ReadWrite を付け、書き込み中の排他を避ける。
    /// </summary>
    private static bool TryReadSettingsText(string path, out string text, out string? failure)
    {
        text = "";
        failure = null;
        for (int attempt = 0; attempt < SettingsReadAttempts; attempt++)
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
                if (attempt < SettingsReadAttempts - 1)
                    Thread.Sleep(SettingsReadDelaysMs[Math.Min(attempt, SettingsReadDelaysMs.Length - 1)]);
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

    /// <summary>tags.json を読み込む（存在しなければ標準タグ定義を返す）。</summary>
    public static RustyfilesTagStore LoadTags()
    {
        lock (Gate)
        {
            var path = TagsPath;
            if (!File.Exists(path))
            {
                _tagsCache ??= RustyfilesTagStore.CreateDefault();
                return _tagsCache;
            }
            var stamp = File.GetLastWriteTimeUtc(path);
            if (_tagsCache is not null && stamp == _tagsStamp)
                return _tagsCache;
            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                _tagsCache = RustyfilesTagStore.ParseJson(text);
                _tagsStamp = stamp;
            }
            catch (Exception ex)
            {
                Log.Error("Rustyfiles の tags.json を読み込めません", ex);
                _tagsCache ??= RustyfilesTagStore.CreateDefault();
            }
            return _tagsCache;
        }
    }

    /// <summary>tags.json を原子的に保存する。</summary>
    public static void SaveTags(RustyfilesTagStore store)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(RoamingDir);
                var path = TagsPath;
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, store.ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, path, overwrite: true);
                _tagsCache = store;
                _tagsStamp = File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex)
            {
                Log.Error("Rustyfiles の tags.json を保存できません", ex);
            }
        }
    }

    public static void InvalidateTagsCache()
    {
        lock (Gate) { _tagsCache = null; _tagsStamp = default; }
    }

    public static void InvalidateSettingsCache()
    {
        lock (Gate) { _settingsCache = null; _settingsStamp = default; _lastSettingsFailure = null; }
    }

    /// <summary>指定パスに付いている Rustyfiles タグ一覧を返す。</summary>
    public static List<RustyfilesTagDef> GetTagsForPath(string path) =>
        LoadTags().GetTagsForPath(path);

    /// <summary>指定パスにタグを付与／解除して保存する。</summary>
    public static bool ToggleTag(IEnumerable<string> paths, int tagId, bool assign)
    {
        var store = LoadTags();
        bool changed = false;
        foreach (var p in paths)
        {
            if (store.SetTag(p, tagId, assign)) changed = true;
        }
        if (changed) SaveTags(store);
        return changed;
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
