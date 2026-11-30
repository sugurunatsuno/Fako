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

    // 一時ファイルへの書き込みは成功したが置換に失敗したとき（Rustyfiles が tags.json を開いている等）の
    // 再試行回数と待ち時間。合計しても 100ms 程度なので、UI を止めたまま諦められる範囲に収める。
    private const int WriteAttempts = 3;
    private static readonly int[] WriteDelaysMs = { 25, 60 };

    // tags.json は BOM 無し UTF-8（Rustyfiles が書く形式に合わせる）
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
    public static string TagsPath => TagsPathOverride ?? Path.Combine(RoamingDir, WatcherPolicy.TagsFileName);

    /// <summary>
    /// tags.json が存在するが読めない（壊れている）状態か。true の間は <see cref="SaveTags"/> と
    /// <see cref="UpdateTags(Func{RustyfilesTagStore, bool})"/> が書き込みを拒否する。直近の読み込みの結果を返す。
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
    /// <para>
    /// ただし「読み込む→複製を変更→保存」はその間の外部更新（Rustyfiles や別ウィンドウ）を
    /// 打ち消す。付与・解除・タグ作成のような小さな変更は <see cref="UpdateTags(Func{RustyfilesTagStore, bool})"/>
    /// を使うこと（ロック内で読み直した最新の内容に変更を適用してから保存する）。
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
    /// <para>
    /// この API は「読み込んだストア全体を書き戻す」ため、読み込みから保存までの間に
    /// Rustyfiles（または別ウィンドウ）が付けたタグを打ち消す。新規の変更は
    /// <see cref="UpdateTags(Func{RustyfilesTagStore, bool})"/> を使うこと。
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

            store.NormalizeNextId();
            if (!TryWriteTagsAtomically(path, store, out _)) return false;

            PublishTags(store, ReadTagsStamp(path));
            return true;
        }
    }

    /// <summary>
    /// 操作ベースの更新（変更の有無を <paramref name="mutate"/> が返す版）。
    /// 契約は <see cref="UpdateTags{T}"/> と同じ。
    /// </summary>
    internal static bool UpdateTags(Func<RustyfilesTagStore, bool> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return UpdateTags<bool>(store => (mutate(store), true), out _);
    }

    /// <summary>
    /// tags.json を「操作」単位で更新する。<see cref="LoadTags"/> のキャッシュは使わず、ロック内で
    /// ディスクから読み直した最新の内容に <paramref name="mutate"/> を適用してから書き戻すので、
    /// 読み込み後に Rustyfiles（または別ウィンドウ）が付けたタグを打ち消さない（lost update の防止）。
    /// <para>
    /// 読めない・壊れている tags.json は上書きせず、何も書かずに false を返す
    /// （ユーザーのタグを守る。以後は <see cref="TagsUnreadable"/> が true になる）。
    /// 変更が無ければ書き込みもしない（更新日時も動かさない）。
    /// </para>
    /// <para>
    /// <paramref name="mutate"/> に渡るのは最新ストアの複製で、公開中のインスタンス
    /// （<see cref="LoadTags"/> の戻り値）は書き換えない（copy-on-write の維持）。
    /// </para>
    /// </summary>
    /// <typeparam name="T"><paramref name="mutate"/> が呼び出し側へ返す値の型（作成したタグ定義など）。</typeparam>
    /// <param name="mutate">最新ストアの複製を変更する操作。変更したとき Changed=true を返す。</param>
    /// <param name="result">変更を保存できたとき、<paramref name="mutate"/> が返した値。</param>
    /// <returns>
    /// 変更を保存できたとき true。変更が無かったときも true（書き込みはしない）。
    /// 読めない・壊れている・書き込めないときは false（既存のファイルは 1 バイトも変えない）。
    /// </returns>
    internal static bool UpdateTags<T>(Func<RustyfilesTagStore, (bool Changed, T Result)> mutate, out T result)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (Gate)
        {
            result = default!;
            var path = TagsPath;

            // キャッシュではなくディスクから読み直す。ここで読めない／壊れているなら何も書かない
            if (!TryReadLatestTags(path, out var latest, out var stamp))
                return false;

            // 公開中のインスタンスは列挙（背景スレッド）と共有されているので、必ず複製を変更する
            var working = latest.Clone();
            var (changed, value) = mutate(working);
            if (!changed)
            {
                // 変更なし。書き込みもしない（更新日時を動かさない）
                PublishTags(latest, stamp);
                result = value;
                return true;
            }

            working.NormalizeNextId();
            if (!TryWriteTagsAtomically(path, working, out _))
                return false;   // 一時ファイルは片付け済み。公開中のキャッシュも触らない

            PublishTags(working, ReadTagsStamp(path));
            result = value;
            return true;
        }
    }

    /// <summary>
    /// ロック内で tags.json をディスクから読み直す（キャッシュは使わない）。
    /// ファイルが無いときは「タグ定義なし」を返す（Rustyfiles が最初にタグを付けたときに作るので、
    /// こちらからは作らない）。読めない・解析できないときは false を返し、キャッシュの状態も
    /// <see cref="LoadTags"/> と同じ規則で「読み取り専用」に落として、以後の保存を拒否させる。
    /// </summary>
    private static bool TryReadLatestTags(string path, out RustyfilesTagStore store, out DateTime stamp)
    {
        stamp = default;
        if (!File.Exists(path))
        {
            store = RustyfilesTagStore.Empty();
            return true;
        }

        stamp = File.GetLastWriteTimeUtc(path);
        if (!TryReadSharedText(path, out var text, out var readFailure))
        {
            // 書き込み中の共有違反など。直前まで読めていた内容は保持し、次回読み直す
            _tagsUnreadable = true;
            _tagsStamp = default;
            ReportTagsFailure(path, stamp, readFailure);
            store = RustyfilesTagStore.Empty();
            return false;
        }
        if (!RustyfilesTagStore.TryParseJson(text, out store, out var parseFailure))
        {
            // 壊れたファイルは上書きしない（読み取り専用）。store は空が入っている
            _tagsUnreadable = true;
            _tagsCache = RustyfilesTagStore.Empty();
            _tagsStamp = default;
            ReportTagsFailure(path, stamp, parseFailure);
            return false;
        }
        return true;
    }

    /// <summary>読み書きに成功したストアをキャッシュとして公開する（copy-on-write の起点）。</summary>
    private static void PublishTags(RustyfilesTagStore store, DateTime stamp)
    {
        _tagsCache = store;
        _tagsStamp = stamp;
        _tagsUnreadable = false;
        _lastTagsFailure = null;
    }

    /// <summary>
    /// 保存直後の更新日時を読む。直後に他プロセスが消した等で読めないときは default を返し、
    /// 次回の <see cref="LoadTags"/> に読み直させる（保存自体は成功しているので例外にはしない）。
    /// </summary>
    private static DateTime ReadTagsStamp(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
    }

    /// <summary>
    /// tags.json を原子的に書き出す（キャッシュには触らない）。同一ディレクトリの一時ファイルへ
    /// 書いて <c>Flush(true)</c> でディスクへ反映してから、既存ファイルがあれば
    /// <see cref="File.Replace(string, string, string)"/> で置換する（無ければ移動する）。
    /// 置換が他プロセスに阻まれた場合（Rustyfiles が tags.json を開いている等）は少し待って
    /// 数回再試行し、最後まで失敗したらログを出して false を返す。一時ファイルは必ず片付ける。
    /// </summary>
    /// <param name="path">置換先（tags.json）。</param>
    /// <param name="store">書き出す内容（next_id の正規化は呼び出し側で済ませておくこと）。</param>
    /// <param name="attempts">置換を試みた回数（再試行を含む）。</param>
    internal static bool TryWriteTagsAtomically(string path, RustyfilesTagStore store, out int attempts)
    {
        ArgumentNullException.ThrowIfNull(store);
        attempts = 0;

        // 置換は同一ボリュームでしか行えないので、一時ファイルは必ず同じディレクトリに作る。
        // 名前は書き手ごとに変える（別プロセスの Fako が同時に書いても中身が混ざらないように）
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var json = store.ToJson();
            WriteTextDurable(tmp, json);

            for (int attempt = 0; attempt < WriteAttempts; attempt++)
            {
                attempts = attempt + 1;
                try
                {
                    ReplaceTagsFile(tmp, path);
                    return true;
                }
                catch (IOException ex) when (attempt < WriteAttempts - 1)
                {
                    // Rustyfiles などが tags.json を掴んでいると置換に失敗する。少し待ってやり直す
                    Log.Info($"Rustyfiles の tags.json を置換できません（再試行 {attempts}/{WriteAttempts}）: {ex.Message}");
                    Thread.Sleep(WriteDelaysMs[Math.Min(attempt, WriteDelaysMs.Length - 1)]);
                    if (!File.Exists(tmp))
                    {
                        // 置換が途中まで進んで一時ファイルが消えていた。内容を書き直してやり直す
                        WriteTextDurable(tmp, json);
                    }
                }
            }

            // 最後の試行の例外は下の catch に落ちるので、ここへは来ない
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("Rustyfiles の tags.json を書き込めません", ex);
            return false;
        }
        finally
        {
            // 成功しても失敗しても一時ファイルを残さない
            TryDeleteFile(tmp);
        }
    }

    /// <summary>
    /// 一時ファイルを tags.json へ置換する。既存ファイルがあるときは
    /// <see cref="File.Replace(string, string, string)"/>（同一ディレクトリ内の原子的な置換）、
    /// 無いときは <see cref="File.Move(string, string)"/> を使う。
    /// 置換方式では「元ファイルが一瞬消える」状態を作らないため、読む側が空を掴まない。
    /// </summary>
    private static void ReplaceTagsFile(string tmp, string path)
    {
        if (File.Exists(path))
        {
            try
            {
                // 中身だけを差し替える。バックアップは作らず、属性・ACL の複製失敗は無視する
                File.Replace(tmp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (FileNotFoundException)
            {
                // 置換の直前に消された（Rustyfiles 側の掃除など）。無いものとして移動へ切り替える
            }
        }
        File.Move(tmp, path);
    }

    /// <summary>
    /// 一時ファイルへ BOM 無し UTF-8 で書き込み、OS の書き込みキャッシュをディスクへ反映する。
    /// 置換後に電源断で中身が空、という壊れ方を避けるため <c>Flush(true)</c> まで行う。
    /// </summary>
    private static void WriteTextDurable(string path, string text)
    {
        var bytes = Utf8NoBom.GetBytes(text);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>一時ファイルを消す（消せなくても保存結果には影響しないので握りつぶす）。</summary>
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info($"一時ファイルを削除できません: {path} ({ex.Message})");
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
    /// <para>
    /// この呼び出しは 1 回ごとにストア全件のパスを正規化する。一覧のように多数のパスを引くときは
    /// 繰り返さず、<see cref="RustyfilesTagIndex.FromStore"/> で 1 個だけ索引を作って引くこと。
    /// <paramref name="snapshot"/> は単発の呼び出しで読み出し回数だけを減らしたいときに使う。
    /// </para>
    /// </summary>
    /// <param name="snapshot">呼び出し側で 1 回だけ取ったタグストアの複製（省略時は公開中のストア）。</param>
    public static List<RustyfilesTagDef> GetTagsForPath(string path, RustyfilesTagStore? snapshot = null) =>
        (snapshot ?? LoadTags()).GetTagsForPath(path);

    /// <summary>
    /// 指定パスにタグを付与／解除して保存する（保存できなければ false。変更が無いときも false）。
    /// ロック内で最新の tags.json を読み直してから変更するので、読み込み後に Rustyfiles や
    /// 別ウィンドウが付けたタグを失わない。公開中のインスタンスは書き換えず、複製を変更して保存する
    /// （copy-on-write）。
    /// </summary>
    public static bool ToggleTag(IEnumerable<string> paths, int tagId, bool assign)
    {
        ArgumentNullException.ThrowIfNull(paths);

        // LoadTags の戻り値はキャッシュと共有されていて、一覧の列挙（Task.Run 上）が同時に読む。
        // UpdateTags が渡すのは読み直した複製なので、列挙中の List を書き換えない。
        bool changed = false;
        bool saved = UpdateTags(store =>
        {
            foreach (var p in paths)
            {
                if (store.SetTag(p, tagId, assign)) changed = true;
            }
            return changed;
        });

        // 既に付いている／付いていないで何も変わらないときは、従来どおり false（書き込みもしない）
        return saved && changed;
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
