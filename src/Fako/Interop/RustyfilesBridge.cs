using System.Diagnostics;
using System.IO;
using System.Text;
using Fako.Models;

namespace Fako.Interop;

/// <summary>
/// tags.json の更新結果。<see cref="RustyfilesBridge.UpdateTags{T}"/> の bool 版は
/// <see cref="Saved"/> / <see cref="Unchanged"/> を成功として扱う。
/// UI 側が「保存できた / 変更が無かった / 外部と競合した / 失敗した」を区別できるようにする。
/// </summary>
internal enum TagsUpdateOutcome
{
    /// <summary>変更を保存した。</summary>
    Saved,

    /// <summary>変更が無かった（書き込みもしない）。</summary>
    Unchanged,

    /// <summary>外部が tags.json を更新し続けたため、上書きせずに諦めた（既存ファイルは無傷）。</summary>
    Conflict,

    /// <summary>読めない・壊れている・書き込めない（既存ファイルは 1 バイトも変えていない）。</summary>
    Failed,
}

/// <summary>
/// Rustyfiles（%APPDATA%\rustyfiles / %LOCALAPPDATA%\rustyfiles）との連携ブリッジ。
/// settings.toml・tags.json の読み書きと、Rustyfiles プロセスの起動を担う。
/// </summary>
internal static class RustyfilesBridge
{
    private static readonly object Gate = new();
    private static SettingsCache? _settingsCache;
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

    // 読み込んだ後に外部が tags.json を更新していた（指紋が変わった）ときの、読み直しの上限。
    // 数回で諦めて「競合」を返し、既存のファイルは上書きしない。
    private const int UpdateAttempts = 4;
    private static readonly int[] UpdateDelaysMs = { 15, 45, 90 };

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
    /// <para>
    /// 詳細表示や一覧は 1 項目ごとに（<c>SizeText</c> / <c>ModifiedText</c> / <c>CreatedText</c> から）
    /// この関数を呼ぶ。実測では 1 回あたりのコストのほぼ全部が <see cref="File.Exists(string)"/> と
    /// <see cref="File.GetLastWriteTimeUtc(string)"/> のファイル照会（この環境で約 49 µs）で、
    /// ロック自体は無視できる。そこで直近に読んだ結果が <see cref="SettingsTtlTicks"/> 以内なら、
    /// ロックもファイル照会もせずにそのまま返す（鮮度の猶予は 250ms）。
    /// </para>
    /// <para>
    /// 猶予を過ぎたら従来どおりロック内で更新日時を比べ直す。読み取り／解析に失敗したときは
    /// 猶予を切る（次回すぐ確認する）ので、「壊れた内容の間は前回値を保持し、直れば次で読む」挙動は変わらない。
    /// 設定画面の「取り込む」のように即時反映が必要な経路は <see cref="InvalidateSettingsCache"/> を通ること。
    /// </para>
    public static RustyfilesSettings LoadSettings()
    {
        var cache = Volatile.Read(ref _settingsCache);
        if (cache is not null && _settingsClock() - cache.FreshUntil < 0)
            return cache.Settings;

        return LoadSettingsLocked();
    }

    /// <summary>ロック内で更新日時を確認する経路（<see cref="LoadSettings"/> の遅い側）。</summary>
    private static RustyfilesSettings LoadSettingsLocked()
    {
        lock (Gate)
        {
            var path = SettingsPath;
            if (!File.Exists(path))
            {
                // ファイルが無いときだけ新規に既定値を返す。更新日時は持たないので、
                // 現れたら猶予が切れた時点で読み直す
                var previous = _settingsCache;
                var defaults = previous?.Settings ?? new RustyfilesSettings();
                PublishSettings(new SettingsCache(defaults, previous?.Stamp ?? default, SettingsFreshUntil()));
                return defaults;
            }

            var stamp = File.GetLastWriteTimeUtc(path);
            if (_settingsCache is { } hit && stamp == hit.Stamp)
                return hit.Settings;

            if (!TryReadSharedText(path, out var text, out var readFailure))
            {
                ReportSettingsFailure(path, stamp, readFailure);
                return KeepPreviousSettings();
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                // Rustyfiles がまだ何も書いていない初期状態。ここだけは既定値で置き換えてよい
                var empty = new SettingsCache(new RustyfilesSettings(), stamp, SettingsFreshUntil());
                PublishSettings(empty);
                _lastSettingsFailure = null;
                return empty.Settings;
            }

            if (!RustyfilesSettings.TryParseToml(text, out var settings, out var parseFailure))
            {
                // 途中まで読めた内容で既定値に置き換えない。更新日時も猶予も更新せず次回再試行する
                ReportSettingsFailure(path, stamp, parseFailure);
                return KeepPreviousSettings();
            }

            PublishSettings(new SettingsCache(settings, stamp, SettingsFreshUntil()));
            _lastSettingsFailure = null;
            return settings;
        }
    }

    /// <summary>
    /// 読み取り／解析に失敗したときに前回の設定を返す。既存のキャッシュは残すが、
    /// 鮮度の猶予は切って次回の呼び出しで必ず確認し直させる（従来の「次回再試行する」と同じ）。
    /// </summary>
    private static RustyfilesSettings KeepPreviousSettings()
    {
        var previous = _settingsCache;
        var settings = previous?.Settings ?? new RustyfilesSettings();
        PublishSettings(new SettingsCache(settings, previous?.Stamp ?? default, FreshUntil: 0));
        return settings;
    }

    /// <summary>
    /// キャッシュを公開する。速い経路はロックを取らずに <see cref="Volatile.Read{T}(ref T)"/> で読むので、
    /// 書き込み側も <see cref="Volatile.Write{T}(ref T, T)"/> で参照の公開順序を保証する。
    /// </summary>
    private static void PublishSettings(SettingsCache? cache) => Volatile.Write(ref _settingsCache, cache);

    /// <summary>settings.toml の読み込み結果と鮮度。読み手が中途半端な組み合わせを見ないよう 1 つの参照として公開する。</summary>
    /// <param name="Stamp">読み込んだときの更新日時（更新日時が変わったかの判定に使う）。</param>
    /// <param name="FreshUntil">この時刻（<see cref="SettingsClock"/> の目盛り）まではファイル照会を省いてよい。</param>
    private sealed record SettingsCache(RustyfilesSettings Settings, DateTime Stamp, long FreshUntil);

    private static Func<long> _settingsClock = Stopwatch.GetTimestamp;

    /// <summary>
    /// テスト用: 鮮度判定の時計（<see cref="Stopwatch.GetTimestamp"/> と同じ目盛り）。null で実時計に戻す。
    /// </summary>
    internal static Func<long>? SettingsClock
    {
        get => _settingsClock;
        set => _settingsClock = value ?? Stopwatch.GetTimestamp;
    }

    /// <summary>テスト用: 鮮度の猶予（<see cref="Stopwatch"/> の目盛り）。</summary>
    internal static long SettingsCacheTtlTicks => SettingsTtlTicks;

    /// <summary>設定ファイルの照会を省く猶予（250ms）。項目ごとに呼ばれる読み込みで毎回照会しないための値。</summary>
    private static readonly long SettingsTtlTicks = Stopwatch.Frequency / 4;

    private static long SettingsFreshUntil() => _settingsClock() + SettingsTtlTicks;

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
    /// 次回の呼び出しでは再試行させる（読み込んだときの更新日時は覚え直さず、鮮度の猶予も切る）。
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
    /// 操作ベースの更新。結果を <see cref="TagsUpdateOutcome"/> で返す版
    /// （「成功 / 変更なし / 競合 / 失敗」を呼び出し側が区別できる）。
    /// </summary>
    internal static TagsUpdateOutcome UpdateTagsWithOutcome(Func<RustyfilesTagStore, bool> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        return UpdateTagsWithOutcome<bool>(store => (mutate(store), true), out _);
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
    internal static bool UpdateTags<T>(Func<RustyfilesTagStore, (bool Changed, T Result)> mutate, out T result) =>
        UpdateTagsWithOutcome(mutate, out result) is TagsUpdateOutcome.Saved or TagsUpdateOutcome.Unchanged;

    /// <summary>
    /// <see cref="UpdateTags{T}(Func{RustyfilesTagStore, (bool Changed, T Result)}, out T)"/> の結果を
    /// <see cref="TagsUpdateOutcome"/> で返す版。
    /// <para>
    /// 置換の直前に「読み込んだ時点の指紋（更新日時 + 長さ）」と現在値を比べ、違っていれば
    /// その内容では上書きせず、読み直して <paramref name="mutate"/> を適用し直す（有限回）。
    /// 直列化済みの JSON を再置換するだけにしないので、再試行の途中で外部が更新しても失わない。
    /// </para>
    /// </summary>
    internal static TagsUpdateOutcome UpdateTagsWithOutcome<T>(
        Func<RustyfilesTagStore, (bool Changed, T Result)> mutate,
        out T result)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (Gate)
        {
            result = default!;
            var path = TagsPath;

            for (int attempt = 0; attempt < UpdateAttempts; attempt++)
            {
                var outcome = UpdateOnce(path, mutate, out var value);
                if (outcome != TagsUpdateOutcome.Conflict)
                {
                    // Saved / Unchanged / Failed は再試行しない
                    // （Failed の一時ファイルは片付け済み。公開中のキャッシュも触らない）
                    result = value;
                    return outcome;
                }

                // 競合: 読んだ後に外部が更新していた。少し待って読み直し、mutate を適用し直す
                if (attempt < UpdateAttempts - 1)
                    Thread.Sleep(UpdateDelaysMs[Math.Min(attempt, UpdateDelaysMs.Length - 1)]);
            }

            // 外部が更新し続けている。古い内容で上書きせず、競合として返す
            Log.Info("警告: Rustyfiles の tags.json が他のプロセスに更新され続けるため、タグの更新を中止しました");
            return TagsUpdateOutcome.Conflict;
        }
    }

    /// <summary>
    /// 再試行を<b>呼び出し側</b>が行う版（ロック内で 1 回だけ読み直して保存する）。
    /// <para>
    /// 「存在しない項目のタグを整理」のように、保存の直前に<b>ファイルシステムへ問い合わせ直したい</b>
    /// 経路で使う。内部の再試行ループに任せると <paramref name="mutate"/> が前回の判定結果を
    /// 使い回してしまい、確認ダイアログの間に戻ってきた（＝Present になった）対象からもタグを外す。
    /// 呼び出し側は <see cref="TagsUpdateOutcome.Conflict"/> のたびに判定をやり直してから
    /// 呼び直すこと（判定＝ファイルシステムへの問い合わせは、必ずこの API の外＝ロックの外で行う）。
    /// </para>
    /// </summary>
    internal static TagsUpdateOutcome UpdateTagsOnce<T>(
        Func<RustyfilesTagStore, (bool Changed, T Result)> mutate,
        out T result)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (Gate) return UpdateOnce(TagsPath, mutate, out result);
    }

    /// <summary>
    /// 1 回分の「読み直し → 複製を変更 → 原子的な保存」。競合のときだけ呼び出し側が再試行できる。
    /// 呼び出し側が <see cref="Gate"/> を取った状態で呼ぶこと。
    /// </summary>
    private static TagsUpdateOutcome UpdateOnce<T>(
        string path,
        Func<RustyfilesTagStore, (bool Changed, T Result)> mutate,
        out T result)
    {
        result = default!;

        // キャッシュではなくディスクから読み直す。ここで読めない／壊れているなら何も書かない
        if (!TryReadLatestTags(path, out var latest, out var fingerprint))
            return TagsUpdateOutcome.Failed;

        // 公開中のインスタンスは列挙（背景スレッド）と共有されているので、必ず複製を変更する
        var working = latest.Clone();
        var (changed, value) = mutate(working);
        if (!changed)
        {
            // 変更なし。書き込みもしない（更新日時を動かさない）
            PublishTags(latest, fingerprint.Stamp);
            result = value;
            return TagsUpdateOutcome.Unchanged;
        }

        working.NormalizeNextId();

        var written = WriteTagsAtomically(path, working, fingerprint, out _);
        if (written == WriteOutcome.Saved)
        {
            PublishTags(working, ReadTagsStamp(path));
            result = value;
            return TagsUpdateOutcome.Saved;
        }
        return written == WriteOutcome.Failed ? TagsUpdateOutcome.Failed : TagsUpdateOutcome.Conflict;
    }

    /// <summary>
    /// ロック内で tags.json をディスクから読み直す（キャッシュは使わない）。
    /// ファイルが無いときは「タグ定義なし」を返す（Rustyfiles が最初にタグを付けたときに作るので、
    /// こちらからは作らない）。読めない・解析できないときは false を返し、キャッシュの状態も
    /// <see cref="LoadTags"/> と同じ規則で「読み取り専用」に落として、以後の保存を拒否させる。
    /// </summary>
    private static bool TryReadLatestTags(string path, out RustyfilesTagStore store, out TagsFileFingerprint fingerprint)
    {
        store = RustyfilesTagStore.Empty();
        if (!TryReadTagsFingerprint(path, out fingerprint))
        {
            // ファイルの状態すら読めない（他プロセスが排他で掴んでいる等）。「不在」と誤認せず失敗させる
            _tagsUnreadable = true;
            _tagsStamp = default;
            ReportTagsFailure(path, default, "ファイルの状態を取得できません");
            return false;
        }
        if (!fingerprint.Exists)
            return true;   // 不在＝タグ無し

        var stamp = fingerprint.Stamp;
        if (!TryReadSharedText(path, out var text, out var readFailure))
        {
            // 書き込み中の共有違反など。直前まで読めていた内容は保持し、次回読み直す
            _tagsUnreadable = true;
            _tagsStamp = default;
            ReportTagsFailure(path, stamp, readFailure);
            return false;
        }
        if (!RustyfilesTagStore.TryParseJson(text, out store, out var parseFailure))
        {
            // 壊れたファイルは上書きしない（読み取り専用）。store は空が入っている
            _tagsUnreadable = true;
            _tagsCache = RustyfilesTagStore.Empty();
            _tagsStamp = default;
            ReportTagsFailure(path, stamp, parseFailure);
            store = RustyfilesTagStore.Empty();
            return false;
        }
        return true;
    }

    /// <summary>tags.json の指紋（存在・長さ・更新日時）。読み込み後に外部が更新したかの判定に使う。</summary>
    private readonly record struct TagsFileFingerprint(bool Exists, long Length, DateTime Stamp);

    /// <summary>
    /// 現在の tags.json の指紋を読む。読めないときは false を返し、勝手に「不在」と見なさない
    /// （「不在」と誤認して上書きするとユーザーのタグを消す）。
    /// </summary>
    private static bool TryReadTagsFingerprint(string path, out TagsFileFingerprint fingerprint)
    {
        fingerprint = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return true;
            fingerprint = new TagsFileFingerprint(true, info.Length, info.LastWriteTimeUtc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    /// <summary>原子的な書き込みの結果（内部用）。</summary>
    private enum WriteOutcome
    {
        Saved,
        Conflict,
        Failed,
    }

    /// <summary>
    /// tags.json を原子的に書き出す（指紋チェック無し・従来の挙動）。
    /// 再試行は「置換」だけで、呼び出し側は直列化済みの内容を書き戻す。
    /// 外部更新との競合を避けたい更新は <see cref="UpdateTagsWithOutcome{T}"/> を使うこと。
    /// </summary>
    internal static bool TryWriteTagsAtomically(string path, RustyfilesTagStore store, out int attempts) =>
        WriteTagsAtomically(path, store, expected: null, out attempts) == WriteOutcome.Saved;

    /// <summary>
    /// tags.json を原子的に書き出す（キャッシュには触らない）。同一ディレクトリの一時ファイルへ
    /// 書いて <c>Flush(true)</c> でディスクへ反映してから、既存ファイルがあれば
    /// <see cref="File.Replace(string, string, string)"/> で置換する（無ければ移動する）。
    /// 置換が他プロセスに阻まれた場合（Rustyfiles が tags.json を開いている等）は少し待って
    /// 数回再試行し、最後まで失敗したらログを出して失敗を返す。一時ファイルは必ず片付ける。
    /// <para>
    /// 順序は「退避（tags.json.bak）→ 指紋の照合 → 即 <see cref="File.Replace(string, string, string)"/>
    /// → 書き込み内容の読み直し確認」。照合と置換の間には一切の I/O を挟まない（その隙間が
    /// 外部更新との競合の窓になるため）。置換の直後に外部が上書きした場合は、読み直した内容が
    /// 自分の書いた内容と違うので <see cref="WriteOutcome.Conflict"/> として返す（復旧は .bak と
    /// ユーザーへの通知に委ねる）。
    /// </para>
    /// <para>
    /// ただし、非協調の外部プロセス（Rustyfiles 等）が同じファイルを書き換える場合、
    /// 「指紋を読む」と「置換する」の間の競合は原理的に消せない（OS に compare-and-swap が無い）。
    /// ここで縮められるのはその窓を最小にすることまでで、起きた場合は上の読み直し確認で検出する。
    /// </para>
    /// </summary>
    private static WriteOutcome WriteTagsAtomically(
        string path,
        RustyfilesTagStore store,
        TagsFileFingerprint? expected,
        out int attempts)
    {
        ArgumentNullException.ThrowIfNull(store);
        attempts = 0;

        if (!store.TryToJson(out var json))
        {
            // 孤立サロゲートなど、JSON として書き出せない内容。例外にせず保存失敗として返す
            Log.Info("警告: Rustyfiles の tags.json に書き出せない文字（孤立サロゲート）を含むため保存を中止しました");
            return WriteOutcome.Failed;
        }

        // 置換は同一ボリュームでしか行えないので、一時ファイルは必ず同じディレクトリに作る。
        // 名前は書き手ごとに変える（別プロセスの Fako が同時に書いても中身が混ざらないように）
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            WriteTextDurable(tmp, json);

            // 退避は照合より先に済ませる（復旧用の .bak を必ず残す）。その直後にフックを呼び、
            // テストではここで外部更新を注入できるようにする（実運用では null）。
            TryBackupTagsFile(path);
            TagsBackupCompleted?.Invoke(path);

            var expectedBytes = Utf8NoBom.GetBytes(json);
            for (int attempt = 0; attempt < WriteAttempts; attempt++)
            {
                attempts = attempt + 1;

                if (expected is { } fingerprint)
                {
                    // 置換直前に指紋を照合し、そのまま置換へ進む（間に I/O を挟まない）。
                    // 変わっていれば外部が更新しているので、この内容では上書きせず読み直させる
                    if (!TryReadTagsFingerprint(path, out var current) || current != fingerprint)
                    {
                        Log.Info("Rustyfiles の tags.json が読み込み後に更新されたため、最新の内容でやり直します");
                        return WriteOutcome.Conflict;
                    }
                }

                try
                {
                    ReplaceTagsFile(tmp, path);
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
                    continue;
                }

                // 置換の直後（内容の確認前）のフック。テストではここで外部による上書きを注入する
                TagsReplaced?.Invoke(path);

                // 自分の書いた内容がディスクに残っているかを読み直して確認する。
                // 置換とこの読み直しの間に外部が上書きしていれば、ここで競合として検出できる
                if (IsContentOnDisk(path, expectedBytes)) return WriteOutcome.Saved;
                Log.Info("Rustyfiles の tags.json を置換した直後に外部が更新されたため、最新の内容でやり直します");
                return WriteOutcome.Conflict;
            }

            // 最後の試行の例外は下の catch に落ちるので、ここへは来ない
            return WriteOutcome.Failed;
        }
        catch (Exception ex)
        {
            Log.Error("Rustyfiles の tags.json を書き込めません", ex);
            return WriteOutcome.Failed;
        }
        finally
        {
            // 成功しても失敗しても一時ファイルを残さない
            TryDeleteFile(tmp);
        }
    }

    /// <summary>
    /// テスト用: <c>tags.json.bak</c> への退避を終えた直後（指紋の照合前）に呼ばれる。
    /// ここで tags.json を書き換えると「退避の後に外部が更新した」状況を再現できる。
    /// 実運用では null（本番の挙動には影響しない）。
    /// </summary>
    internal static Action<string>? TagsBackupCompleted { get; set; }

    /// <summary>
    /// テスト用: tags.json の置換に成功した直後（書き込み内容の確認前）に呼ばれる。
    /// ここでファイルを書き換えると「置換の直後に外部が上書きした」状況を再現できる。
    /// 実運用では null（本番の挙動には影響しない）。
    /// </summary>
    internal static Action<string>? TagsReplaced { get; set; }

    /// <summary>
    /// 置換した内容がそのままディスクに残っているか。読み直せないときは「確認できない」＝false
    /// （呼び出し側は競合として扱い、最新の内容でやり直す）。
    /// </summary>
    private static bool IsContentOnDisk(string path, byte[] expected)
    {
        try
        {
            var actual = File.ReadAllBytes(path);
            return actual.AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 既存の tags.json を <c>tags.json.bak</c> へ退避する（復旧用・ベストエフォート）。
    /// 退避に失敗しても保存そのものは続行する。
    /// </summary>
    private static void TryBackupTagsFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;   // 新規作成では退避する内容が無い
            File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info($"tags.json の退避（tags.json.bak）に失敗しました（保存は続行）: {ex.Message}");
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
        // 猶予（TTL）を無視して次の呼び出しで読み直させる
        lock (Gate) { PublishSettings(null); _lastSettingsFailure = null; }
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
    public static bool ToggleTag(IEnumerable<string> paths, int tagId, bool assign) =>
        ToggleTagWithOutcome(paths, tagId, assign) == TagsUpdateOutcome.Saved;

    /// <summary>
    /// <see cref="ToggleTag"/> の結果を <see cref="TagsUpdateOutcome"/> で返す版。
    /// 「付与・解除を保存した（Saved）」「変化なし（Unchanged）」「外部と競合（Conflict）」
    /// 「読み書き不可（Failed）」を UI 側で区別できる。
    /// </summary>
    internal static TagsUpdateOutcome ToggleTagWithOutcome(IEnumerable<string> paths, int tagId, bool assign)
    {
        ArgumentNullException.ThrowIfNull(paths);

        // LoadTags の戻り値はキャッシュと共有されていて、一覧の列挙（Task.Run 上）が同時に読む。
        // UpdateTags が渡すのは読み直した複製なので、列挙中の List を書き換えない。
        return UpdateTagsWithOutcome(store =>
        {
            bool changed = false;
            foreach (var p in paths)
            {
                if (store.SetTag(p, tagId, assign)) changed = true;
            }
            return changed;
        });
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
