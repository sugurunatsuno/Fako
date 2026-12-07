using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Fako.Interop;
using Fako.Models;

namespace Fako;

public partial class App : Application
{
    private const string MutexName = @"Local\Fako.SingleInstance";

    public static new App Current => (App)Application.Current;

    public ConfigStore Store { get; } = new();
    public AppConfig Config { get; private set; } = new();
    public bool AllHidden { get; private set; }

    private readonly List<FenceWindow> _windows = new();
    private Mutex? _mutex;
    private SingleInstanceIpc? _ipc;
    private TrayIcon? _tray;
    private DesktopDoubleClickHook? _hook;
    private DesktopMarqueeOverlay? _marqueeOverlay;

    /// <summary>範囲選択中はフェンスが動かないので、ウィンドウの画面矩形を 1 回だけ調べる。</summary>
    private readonly Dictionary<FenceWindow, Rect> _marqueeWindowRects = new();
    /// <summary>ドラッグ 1 回分の範囲選択が続いているか（開始時にキャッシュを捨てる）。</summary>
    private bool _marqueeGestureActive;
    private DispatcherTimer? _saveTimer;
    private HwndSource? _hotkeySource;
    private bool _peeking;
    private bool _peekWasHidden;
    private const int PeekHotkeyId = 0x0F4A;
    private const int PaletteHotkeyId = 0x0F4B;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // アップデート適用モード（--apply-update <target> <pid>）なら、通常起動はしない
        if (UpdateService.TryApplyUpdate(e.Args))
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        // 設定フォルダーごとに 1 つ（FAKO_HOME でテスト用の別インスタンスを並べて動かせる）
        // （string.GetHashCode はプロセスごとに値が変わるので使えない → FNV-1a）
        uint hash = 2166136261;
        foreach (char ch in ConfigStore.Directory.ToUpperInvariant()) hash = (hash ^ ch) * 16777619;
        var mutexName = $"{MutexName}.{hash:x8}";
        var pipeName = SingleInstanceIpc.PipeNameForHash(hash);
        var addPortalArg = SingleInstanceIpc.ParseAddPortalArg(e.Args);

        _mutex = new Mutex(true, mutexName, out bool created);
        if (!created)
        {
            if (addPortalArg != null)
            {
                SingleInstanceIpc.TrySend(pipeName, $"ADD_PORTAL|{addPortalArg}");
            }
            else
            {
                MessageBox.Show("Fako はすでに起動しています。\nタスクトレイのアイコンから操作できます。", "Fako",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }
        _ipc = new SingleInstanceIpc(pipeName, HandleIpcCommand);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };

        int integrity = ProcessIntegrity.Current();
        Log.Info($"start {typeof(App).Assembly.GetName().Version} exe={Environment.ProcessPath} integrity=0x{integrity:X} config={Store.FilePath} exists={File.Exists(Store.FilePath)}");
        if (integrity >= 0 && integrity < ProcessIntegrity.Medium)
        {
            MessageBox.Show(
                "Fako が「低い整合性レベル」で起動しています。\n" +
                "このままではタスクトレイに表示されず、設定も保存されません。\n\n" +
                "exe が、低整合性ラベル付きのフォルダー（サンドボックス用の作業フォルダーなど）に置かれている可能性があります。\n" +
                "Fako.exe を %LOCALAPPDATA%\\Programs\\Fako などにコピーして、そこから起動してください。\n\n" +
                $"現在の場所: {Environment.ProcessPath}",
                "Fako", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        try { AutoStart.Migrate(); AutoStart.RefreshPath(); ShellContextMenuRegistrar.RefreshPathIfRegistered(); }
        catch (Exception ex) { Log.Error("自動起動・コンテキストメニューの更新に失敗", ex); }
        // 初回インストール（config.json がまだ無い）と導入前ユーザーを区別するため、
        // 設定を読み込む前にファイルの存在を記録しておく
        bool configExisted = File.Exists(Store.FilePath);
        Config = LoadConfigWithRetry();
        if (_startupAborted) return;

        try
        {
            StartFencesAndTray();
        }
        catch (Exception ex)
        {
            // 途中で失敗したまま「トレイも窓も無いプロセス」を残さない。
            Log.Error("起動に失敗しました", ex);
            MessageBox.Show($"Fako を起動できませんでした。\n{ex.Message}\n\n詳細: {Log.CurrentPath}",
                "Fako", MessageBoxButton.OK, MessageBoxImage.Error);
            _startupAborted = true;
            Shutdown();
            return;
        }
        TryShowPendingSaveNotice();
        if (_startupAborted) return;
        if (addPortalArg != null)
            Dispatcher.BeginInvoke(() => AddPortalFromExternal(addPortalArg), DispatcherPriority.ApplicationIdle);

        // テスト用: FAKO_OPEN=settings[:タブ番号] / style / changelog で起動時に画面を開く（旧名 KAKOI_OPEN も可）
        var openRequest = Environment.GetEnvironmentVariable("FAKO_OPEN")
            ?? Environment.GetEnvironmentVariable("KAKOI_OPEN");
        switch (openRequest?.Split(':'))
        {
            case ["settings", var tab]: OpenSettings(int.TryParse(tab, out var t) ? t : 0); break;
            case ["settings"]: OpenSettings(); break;
            case ["style"] when _windows.Count > 0: StyleEditorWindow.ShowFor(_windows[0]); break;
            case ["changelog"]:
                Dispatcher.BeginInvoke(ShowChangelog, DispatcherPriority.ApplicationIdle);
                break;
            case ["tabscript"]:
                Dispatcher.BeginInvoke(() => _windows.FirstOrDefault(w => w.Pages.Count >= 3)?.DebugTabScript(),
                    DispatcherPriority.ApplicationIdle);
                break;
            case ["remote"]:
                Dispatcher.BeginInvoke(() => RemoteConnectWindow.Edit(Config.AllPages().FirstOrDefault(f => f.Remote != null)?.Remote),
                    DispatcherPriority.ApplicationIdle);
                break;
            case ["palette"]:
                Dispatcher.BeginInvoke(TogglePalette, DispatcherPriority.ApplicationIdle);
                break;
            case ["paletteopen"]:
                Dispatcher.BeginInvoke(() =>
                {
                    TogglePalette();
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    t.Tick += (_, _) => { t.Stop(); PaletteWindow.DebugOpenFirst(); };
                    t.Start();
                }, DispatcherPriority.ApplicationIdle);
                break;
            case ["search"]:
                Dispatcher.BeginInvoke(() => _windows.FirstOrDefault()?.ToggleSearch(),
                    DispatcherPriority.ApplicationIdle);
                break;
            case ["shellmenu"]:
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    _windows.FirstOrDefault(w => w.Config.Mode == FenceMode.Shortcuts && w.Config.Items.Count > 0)
                        ?.DebugShowFirstItemMenu();
                };
                timer.Start();
                break;
        }

        _foreground = new ForegroundWatcher();
        _foreground.DesktopForegroundChanged += SetFencesRaised;
        SetFencesRaised(ForegroundWatcher.IsDesktopForeground());

        if (Config.CheckForUpdates)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += (_, _) => { timer.Stop(); CheckForUpdates(manual: false); };
            timer.Start();
        }

        ShowWhatsNewIfUpdated(configExisted);
    }

    private ChangelogWindow? _changelog;

    /// <summary>
    /// 変更履歴（What's New）ウィンドウを出す。既に開いているときは前面に出すだけ。
    /// トレイメニュー・自動表示（ShowWhatsNewIfUpdated）・FAKO_OPEN=changelog の共通窓口。
    /// </summary>
    public void ShowChangelog()
    {
        if (_changelog is { } existing)
        {
            existing.Activate();
            return;
        }
        var window = new ChangelogWindow();
        _changelog = window;
        window.Closed += (_, _) => _changelog = null;
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// 更新後に初めて起動されたとき、変更履歴（What's New）を表示する。
    /// 表示の有無と LastSeenVersion（水位）の更新は WhatsNew の純粋関数に任せる。
    /// </summary>
    private void ShowWhatsNewIfUpdated(bool configExisted)
    {
        string current = UpdateService.CurrentVersion.ToString();
        bool show = WhatsNew.ShouldShow(Config.LastSeenVersion, current, configExisted);

        // 表示しないときも水位は更新する（新しいバージョンの記録と壊れた値の修復。
        // ダウングレードでは水位を下げない）。値が変わったときだけ保存する。
        var next = WhatsNew.NextLastSeen(Config.LastSeenVersion, current);
        if (next != Config.LastSeenVersion)
        {
            Config.LastSeenVersion = next;
            SaveSoon();
        }

        if (show)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, ShowChangelog);
    }

    // ------------------------------------------------------------------
    // アップデート
    // ------------------------------------------------------------------

    private bool _checkingUpdates;

    public void CheckForUpdatesNow() => CheckForUpdates(manual: true);

    private async void CheckForUpdates(bool manual)
    {
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        try
        {
            var info = await UpdateService.CheckAsync();
            if (info is null)
            {
                if (manual)
                    MessageBox.Show($"最新版です（{UpdateService.CurrentVersion}）。", "Fako のアップデート",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!manual && string.Equals(Config.SkippedVersion, info.Version.ToString(), StringComparison.Ordinal))
                return;

            var result = MessageBox.Show(
                $"Fako {info.Version} が公開されています。\n現在のバージョン: {UpdateService.CurrentVersion}\n\n" +
                "ダウンロードして更新しますか？\n（更新後に Fako を再起動します）",
                "Fako のアップデート", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result != MessageBoxResult.Yes)
            {
                if (!manual)
                {
                    Config.SkippedVersion = info.Version.ToString();
                    SaveSoon();
                }
                return;
            }

            new UpdateWindow(info).ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Error("アップデートの確認に失敗", ex);
            if (manual)
                MessageBox.Show($"アップデートを確認できませんでした。\n{ex.Message}", "Fako のアップデート",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _checkingUpdates = false;
        }
    }

    private ForegroundWatcher? _foreground;
    private bool _raised;

    /// <summary>デスクトップの直上（他アプリより背面）へフェンスの Z オーダーを整える。</summary>
    private void SetFencesRaised(bool raised)
    {
        // 前面イベントはアプリ間の切り替えでも飛んでくる。状態が変わっていなければ
        // 全フェンスの Z オーダー解決（GetDesktopRoot / ウィンドウ列挙）をやり直さない。
        // 新しいフェンスは ShowFence 側で現在の状態を適用する。
        if (_raised == raised) return;

        _raised = raised;
        // 末尾から順に配置することで、複数フェンスがまとめて再配置されても重なり順を維持する
        for (int i = _windows.Count - 1; i >= 0; i--)
            _windows[i].SetRaised(raised);
    }

    /// <summary>フェンス・トレイ・フックの作成。ここで失敗したら起動を中止する。</summary>
    private void StartFencesAndTray()
    {
        // v0.3 までの「属性で隠す」方式で隠したファイルを元に戻す（未整理フェンスの一覧より先に）
        if (DesktopIconHider.RestoreAll(Config) > 0) SaveNow();

        if (Config.Fences.Count == 0)
        {
            var wa = SystemParameters.WorkArea;
            Config.Fences.Add(new FenceConfig
            {
                Title = "はじめてのフェンス",
                Left = wa.Left + 80,
                Top = wa.Top + 80,
            });
            SaveNow();
        }

        // 未整理フェンスは他のフェンスの中身に依存するので最後に作る
        foreach (var fc in Config.Fences.OrderBy(f => f.Mode == FenceMode.Unsorted ? 1 : 0))
            ShowFence(fc);

        try { _tray = new TrayIcon(this); }
        catch (Exception ex) { Log.Error("トレイアイコンの作成に失敗", ex); }
        SetupHotkeys();
        ApplyDoubleClickHook();
        ApplyIconMode();
        SetupDesktopWatchers();
        RunRules(force: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_hotkeySource != null)
        {
            NativeMethods.UnregisterHotKey(_hotkeySource.Handle, PeekHotkeyId);
            NativeMethods.UnregisterHotKey(_hotkeySource.Handle, PaletteHotkeyId);
            _hotkeySource.Dispose();
            _hotkeySource = null;
        }
        _ipc?.Dispose();
        _ipc = null;
        _marqueeOverlay?.Close();
        _marqueeOverlay = null;
        _hook?.Dispose();
        _foreground?.Dispose();
        DisposeDesktopWatchers();
        if (_mutex != null)
        {
            if (!Store.SaveBlocked)
            {
                try
                {
                    Store.Save(Config);
                }
                catch (Exception ex)
                {
                    // トレイはもう使えないので、終了時だけは必ずダイアログで知らせる。
                    Log.Error("終了時に設定を保存できません", ex);
                    MessageBox.Show($"設定を保存できませんでした。\n{ex.Message}\n\n詳細: {Log.CurrentPath}",
                        "Fako — 設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
        _tray?.Dispose();
        // Fako が隠した Windows 標準のデスクトップアイコンは、終了時に戻す（デスクトップが空に見えないように）
        if (_iconsHiddenByFako)
        {
            try { Desktop.SetIconsVisible(true); }
            catch (Exception ex) { Log.Error("デスクトップアイコンを戻せません", ex); }
        }
        base.OnExit(e);
    }

    private bool _startupAborted;

    /// <summary>
    /// 設定を読む。一時的に読めないだけ（ロック・アクセス拒否）なら、初期設定で上書きせず再試行を促す。
    /// 壊れている場合は退避してから初期設定で始めるので、その退避先を知らせる。
    /// </summary>
    private AppConfig LoadConfigWithRetry()
    {
        while (true)
        {
            try
            {
                var config = Store.Load();
                if (Store.RecoveryBackupPath is { } backup)
                {
                    Log.Error("設定が壊れていたため初期設定で起動します", new InvalidDataException($"退避先: {backup}"));
                    MessageBox.Show(
                        $"設定ファイルが壊れていたため、初期設定で起動します。\n\n" +
                        $"元の設定は次の場所に退避しました:\n{backup}\n\n" +
                        "必要な設定は、このファイルから手で戻せます。",
                        "Fako — 設定", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return config;
            }
            catch (Exception ex)
            {
                // 読めなかった設定は保存で上書きしない（Store 側で保存を止めている）。
                Log.Error("設定を読み込めません", ex);
                var answer = MessageBox.Show(
                    $"設定を読み込めませんでした。\n\n{ex.Message}\n\n" +
                    "再試行しますか？\n［いいえ］を選ぶと、設定を保存せずに終了します。",
                    "Fako — 設定", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
                if (answer != MessageBoxResult.Yes)
                {
                    _startupAborted = true;
                    Shutdown();
                    return new AppConfig();
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // フェンス管理
    // ------------------------------------------------------------------

    private FenceWindow ShowFence(FenceConfig config)
    {
        var w = new FenceWindow(config);
        _windows.Add(w);
        w.Closed += (_, _) =>
        {
            _windows.Remove(w);
            _groupSelection.Remove(w);
        };
        if (!AllHidden)
        {
            w.Show();
            w.SetRaised(_raised);
            if (_peeking) w.SetPeek(true);
        }
        return w;
    }

    /// <summary>指定したタイトルのショートカットフェンスを再利用するか、新しく作る（プリセット用）。</summary>
    public FenceConfig EnsureShortcutFence(string title)
    {
        var existing = Config.AllPages().FirstOrDefault(p =>
            p.Mode == FenceMode.Shortcuts &&
            string.Equals(p.Title, title, StringComparison.CurrentCultureIgnoreCase));
        if (existing != null) return existing;
        var w = NewFence(FenceMode.Shortcuts, title: title, rename: false);
        return w.Host;
    }

    /// <summary>そのページ（タブを含む）を持っているフェンスのウィンドウ。</summary>
    public FenceWindow? FindFence(string pageId) => _windows.FirstOrDefault(w => w.Pages.Any(p => p.Id == pageId));

    /// <summary>
    /// Tab / Shift+Tab: 左右に隣り合うフェンスへフォーカスを移す。
    /// 同じ行（縦に重なる）ものを優先し、無ければ左右にある最も近いもの。端では折り返さない。
    /// </summary>
    public void FocusAdjacentFence(FenceWindow from, int direction)
    {
        var fromRect = ScreenRect(from);
        var candidates = _windows
            .Where(w => w != from && w.IsVisible && w.Handle != IntPtr.Zero)
            .Select(w => (Window: w, Rect: ScreenRect(w)))
            .Where(x => direction > 0
                ? CenterX(x.Rect) > CenterX(fromRect)
                : CenterX(x.Rect) < CenterX(fromRect))
            .Select(x => (x.Window, x.Rect, SameRow: VerticalOverlap(fromRect, x.Rect)))
            .ToList();
        if (candidates.Count == 0) return;

        // 同じ行（縦に重なる）ものを優先。無ければ左右にある中で最も近いもの。
        var pool = candidates.Any(x => x.SameRow) ? candidates.Where(x => x.SameRow) : candidates;
        var next = pool.OrderBy(x => Math.Abs(CenterX(x.Rect) - CenterX(fromRect))).First();
        next.Window.FocusList();
    }

    private static double CenterX(Rect r) => r.Left + r.Width / 2;

    private static bool VerticalOverlap(Rect a, Rect b) => a.Top < b.Bottom && b.Top < a.Bottom;

    /// <summary>DPI の違うモニターでも比較できるよう、物理ピクセルの矩形にする。</summary>
    private static Rect ScreenRect(FenceWindow w)
    {
        var p = w.PointToScreen(new Point(0, 0));
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
        double height = Math.Max(w.ActualHeight, w.Host.Height);
        return new Rect(p.X, p.Y, w.ActualWidth * dpi.DpiScaleX, height * dpi.DpiScaleY);
    }

    // ------------------------------------------------------------------
    // 複数フェンスのまとめ移動
    // ------------------------------------------------------------------

    private readonly HashSet<FenceWindow> _groupSelection = new();
    private List<(FenceWindow Window, double Left, double Top)>? _groupDrag;
    private FenceWindow? _groupDragSource;

    public bool IsGroupSelected(FenceWindow w) => _groupSelection.Contains(w);

    /// <summary>Ctrl+Shift+クリック、またはフェンスの右クリックから選択を切り替える。</summary>
    public void ToggleGroup(FenceWindow w)
    {
        if (!_groupSelection.Remove(w)) _groupSelection.Add(w);
        w.SetGroupSelected(_groupSelection.Contains(w));
        if (_groupSelection.Count == 0) Log.Info("group selection cleared");
    }

    /// <summary>グループに入っているフェンスをドラッグし始めたら、相対位置を記録する。</summary>
    public void BeginGroupDrag(FenceWindow from)
    {
        if (!_groupSelection.Contains(from))
        {
            _groupDrag = null;
            _groupDragSource = null;
            return;
        }
        _groupDragSource = from;
        _groupDrag = _groupSelection
            .Where(w => w.IsVisible)
            .Select(w => (Window: w, w.Left, w.Top))
            .ToList();
    }

    /// <summary>ドラッグ中のフェンスの移動量を、選択中の他のフェンスにも同じだけ反映する。</summary>
    public void GroupDragMoved(FenceWindow from)
    {
        if (_groupDrag is null || _groupDragSource != from) return;
        var origin = _groupDrag.FirstOrDefault(x => x.Window == from);
        if (origin.Window is null) return;
        var dpiFrom = System.Windows.Media.VisualTreeHelper.GetDpi(from);
        // 物理ピクセルの移動量にしてから、各フェンスの DPI で割り直す（混在 DPI 対応）
        double dx = (from.Left - origin.Left) * dpiFrom.DpiScaleX;
        double dy = (from.Top - origin.Top) * dpiFrom.DpiScaleY;
        if (dx == 0 && dy == 0) return;
        foreach (var (w, left, top) in _groupDrag)
        {
            if (w == from) continue;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
            w.Left = left + dx / dpi.DpiScaleX;
            w.Top = top + dy / dpi.DpiScaleY;
        }
    }

    public void EndGroupDrag()
    {
        _groupDrag = null;
        _groupDragSource = null;
    }

    public IReadOnlyList<FenceWindow> FenceWindows => _windows;

    // ------------------------------------------------------------------
    // 元に戻す（フェンスからの削除・フェンス間の移動）
    // ------------------------------------------------------------------

    private sealed record UndoEntry(string Kind, string PageId, string? TargetPageId,
        List<(string Path, int Index)> Items);

    private readonly List<UndoEntry> _undo = new();
    private const int UndoLimit = 20;

    public bool CanUndo => _undo.Count > 0;

    private void PushUndo(UndoEntry entry)
    {
        _undo.Add(entry);
        if (_undo.Count > UndoLimit) _undo.RemoveAt(0);
    }

    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>フェンスから外す直前に呼ぶ。元の並び位置も覚えておく。</summary>
    public void RecordRemoval(FenceConfig page, IEnumerable<string> paths)
    {
        if (page.Mode != FenceMode.Shortcuts) return;
        var items = paths
            .Select(p => (Path: p, Index: page.Items.FindIndex(x => PathComparer.Equals(x, p))))
            .Where(x => x.Index >= 0)
            .ToList();
        if (items.Count > 0) PushUndo(new UndoEntry("remove", page.Id, null, items));
    }

    /// <summary>フェンス間の移動直前に呼ぶ。</summary>
    public void RecordMove(string fromPageId, FenceConfig to, IEnumerable<string> paths)
    {
        if (to.Mode != FenceMode.Shortcuts) return;
        if (Config.FindPage(fromPageId) is not { Mode: FenceMode.Shortcuts } from) return;
        var items = paths
            .Select(p => (Path: p, Index: from.Items.FindIndex(x => PathComparer.Equals(x, p))))
            .Where(x => x.Index >= 0)
            .ToList();
        if (items.Count > 0) PushUndo(new UndoEntry("move", from.Id, to.Id, items));
    }

    /// <summary>直前のフェンス操作を戻す。</summary>
    public void UndoLast()
    {
        if (_undo.Count == 0) return;
        var entry = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);

        var page = Config.FindPage(entry.PageId);
        if (page is null) return;

        if (entry.Kind == "move" && entry.TargetPageId is { } targetId
            && Config.FindPage(targetId) is { } target)
        {
            var set = entry.Items.Select(i => i.Path).ToHashSet(PathComparer);
            target.Items.RemoveAll(set.Contains);
        }

        foreach (var (path, index) in entry.Items.OrderBy(i => i.Index))
        {
            if (page.Items.Contains(path, PathComparer)) continue;
            page.Items.Insert(Math.Clamp(index, 0, page.Items.Count), path);
        }

        var restored = entry.Items.Select(i => i.Path).ToHashSet(PathComparer);
        Config.RuleExclusions.RemoveAll(restored.Contains);

        foreach (var w in _windows)
            if (w.Pages.Any(p => p.Id == entry.PageId || p.Id == entry.TargetPageId))
                w.Reload();
        SaveSoon();
        _tray?.ShowBalloon("Fako", "元に戻しました");
        Log.Info($"undo: {entry.Kind} {entry.Items.Count} items");
    }

    /// <summary>ページからアイテムを外す（ドラッグで別のフェンス・タブへ移したとき）。</summary>
    public void RemoveFromPage(string pageId, IEnumerable<string> paths)
    {
        var page = Config.FindPage(pageId);
        if (page is not { Mode: FenceMode.Shortcuts }) return;
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (page.Items.RemoveAll(set.Contains) == 0) return;
        if (FindFence(pageId) is { } w && w.Config == page) w.Reload();
        SaveSoon();
    }

    /// <summary>タブの並べ替えなどで、フェンスの代表（1 枚目のページ）が変わった。</summary>
    public void ReplaceHost(FenceConfig oldHost, FenceConfig newHost)
    {
        int i = Config.Fences.IndexOf(oldHost);
        if (i >= 0) Config.Fences[i] = newHost;
        SaveSoon();
    }

    /// <summary>切り離したタブなどを、新しいフェンスのウィンドウとして出す。</summary>
    public FenceWindow AddFence(FenceConfig config)
    {
        Config.Fences.Add(config);
        var w = ShowFence(config);
        SaveSoon();
        return w;
    }

    /// <summary>ウィンドウを閉じて設定からも外す（ページは呼び出し側が引き取る。結合用）。</summary>
    public void RemoveFenceWindow(FenceWindow w)
    {
        Config.Fences.Remove(w.Host);
        w.Close();
        SaveSoon();
    }

    public HashSet<string> AllShortcutPaths() =>
        Config.AllPages().Where(f => f.Mode == FenceMode.Shortcuts)
            .SelectMany(f => f.Items)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public FenceWindow NewFence(FenceMode mode = FenceMode.Shortcuts, FenceWindow? near = null, string? portalPath = null,
        string? title = null, bool rename = true, RemoteConfig? remote = null)
    {
        if (AllHidden) SetAllHidden(false);

        var wa = SystemParameters.WorkArea;
        // 既存のフェンスと重ならないよう、少しずつずらす
        int offset = 30 * (Config.Fences.Count % 8);
        var config = new FenceConfig
        {
            Mode = mode,
            PortalPath = portalPath,
            Remote = remote,
            Style = Config.DefaultStyle.Clone(),
            Left = near != null ? near.Left + 30 : wa.Left + wa.Width / 2 - 170 + offset,
            Top = near != null ? near.Top + 30 : wa.Top + wa.Height / 2 - 110 + offset,
        };
        if (mode == FenceMode.Unsorted) config.Title = "未整理";
        if (mode == FenceMode.Recent)
        {
            config.Title = "最近のファイル";
            config.SortKey = SortKey.Modified;
            config.SortDescending = true;
        }
        if (mode == FenceMode.Apps)
        {
            config.Title = "アプリ";
            config.View = FenceView.Medium;
            config.SortKey = SortKey.Name;
            config.SortDescending = false;
            config.Width = 480;
            config.Height = 360;
        }
        if (portalPath != null)
            config.Title = Path.GetFileName(portalPath.TrimEnd('\\')) is { Length: > 0 } n ? n : portalPath;
        if (title != null) config.Title = title;

        Config.Fences.Add(config);
        var w = ShowFence(config);
        SaveSoon();
        if (mode == FenceMode.Shortcuts && rename)
            w.Dispatcher.BeginInvoke(w.BeginRename, DispatcherPriority.Input);
        return w;
    }

    /// <summary>スナップの相手になるフェンスのウィンドウハンドル。</summary>
    public IReadOnlyList<IntPtr> FenceHandles() =>
        _windows.Where(w => w.IsVisible && w.Handle != IntPtr.Zero
                            && !(_groupDrag != null && _groupSelection.Contains(w)))
            .Select(w => w.Handle).ToList();

    public void ApplyStyleToAll(FenceStyle style)
    {
        foreach (var w in _windows)
        {
            w.Host.Style = style.Clone();
            w.ApplyAppearance();
        }
        SaveSoon();
    }

    /// <summary>設定画面の OK／適用。</summary>
    public void ApplySettings()
    {
        ApplyDoubleClickHook();
        ApplyIconMode();
        RustyfilesBridge.InvalidateSettingsCache();
        ShellIcons.InvalidateAll();
        foreach (var w in _windows)
        {
            w.RefreshPrivacy();
            w.Reload();
        }
        SetupDesktopWatchers();
        RunRules(force: false);
        SaveSoon();
    }

    /// <summary>トレイ・設定画面からプライバシーモードを切り替える。</summary>
    public void SetPrivacyMode(bool enabled)
    {
        Config.PrivacyMode = enabled;
        foreach (var w in _windows) w.RefreshPrivacy();
        SaveSoon();
    }

    // ------------------------------------------------------------------
    // Peek（ホットキーでフェンスを一時的に前面へ）
    // ------------------------------------------------------------------

    public bool IsPeeking => _peeking;

    private void SetupHotkeys()
    {
        var p = new HwndSourceParameters("FakoHotkey")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP
            ExtendedWindowStyle = 0x00000080,          // WS_EX_TOOLWINDOW
        };
        _hotkeySource = new HwndSource(p);
        _hotkeySource.AddHook(HotkeyWndProc);

        bool ok = NativeMethods.RegisterHotKey(_hotkeySource.Handle, PeekHotkeyId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
            NativeMethods.VK_SPACE);
        if (ok) Log.Info("peek hotkey registered: Ctrl+Alt+Space");
        else Log.Info($"peek hotkey registration failed (error={Marshal.GetLastWin32Error()})");

        bool okPalette = NativeMethods.RegisterHotKey(_hotkeySource.Handle, PaletteHotkeyId,
            NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
            0x46 /* F */);
        if (okPalette) Log.Info("palette hotkey registered: Ctrl+Alt+F");
        else Log.Info($"palette hotkey registration failed (error={Marshal.GetLastWin32Error()})");
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_HOTKEY) return IntPtr.Zero;
        switch (wParam.ToInt32())
        {
            case PeekHotkeyId:
                TogglePeek();
                handled = true;
                break;
            case PaletteHotkeyId:
                TogglePalette();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Ctrl+Alt+Space: フェンスを一時的に全ウィンドウの上へ出す。もう一度押すと元に戻る。
    /// 一括で隠しているときは、その間だけ表示する。
    /// </summary>
    public void TogglePeek()
    {
        if (_windows.Count == 0) return;
        _peeking = !_peeking;
        if (_peeking)
        {
            _peekWasHidden = AllHidden;
            if (AllHidden) SetAllHidden(false);
            foreach (var w in _windows) w.SetPeek(true);
            Log.Info("peek on");
        }
        else
        {
            foreach (var w in _windows) w.SetPeek(false);
            if (_peekWasHidden) SetAllHidden(true);
            _peekWasHidden = false;
            Log.Info("peek off");
        }
    }

    /// <summary>Ctrl+Alt+F: 全フェンス横断の検索パレット。</summary>
    public void TogglePalette() => PaletteWindow.Toggle();

    /// <summary>検索パレット用: 全フェンスの表示中アイテム（SSH は対象外）。</summary>
    public IEnumerable<(FenceWindow Fence, FenceItem Item)> EnumerateItems()
    {
        foreach (var w in _windows.ToList())
        {
            if (w.Config.Mode == FenceMode.Remote) continue;
            foreach (var item in w.VisibleItems)
                yield return (w, item);
        }
    }

    /// <summary>書き出したレイアウトを適用する（現在のフェンスを閉じて作り直す）。</summary>
    public bool ReplaceLayout(AppConfig incoming)
    {
        try
        {
            // 読み込み後に問題があっても戻せるよう、今の設定を退避する
            SaveNow();
            if (File.Exists(Store.FilePath))
            {
                var backup = Path.Combine(ConfigStore.Directory,
                    $"config.before-import-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(Store.FilePath, backup, overwrite: true);
                Log.Info($"layout backup: {backup}");
            }

            SetAllHidden(false);
            foreach (var w in _windows.ToList()) w.Close();
            _windows.Clear();
            _undo.Clear();
            _groupSelection.Clear();

            DisposeDesktopWatchers();
            Config = incoming;
            SetupDesktopWatchers();
            if (Config.Fences.Count == 0)
            {
                var wa = SystemParameters.WorkArea;
                Config.Fences.Add(new FenceConfig
                {
                    Title = "はじめてのフェンス",
                    Left = wa.Left + 80,
                    Top = wa.Top + 80,
                    Style = Config.DefaultStyle.Clone(),
                });
            }
            foreach (var fc in Config.Fences.OrderBy(f => f.Mode == FenceMode.Unsorted ? 1 : 0))
                ShowFence(fc);

            ApplyIconMode();
            ApplyDoubleClickHook();
            foreach (var w in _windows) w.RefreshPrivacy();
            SaveSoon();
            Log.Info($"layout imported: fences={Config.Fences.Count}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("レイアウトの読み込みに失敗", ex);
            return false;
        }
    }

    public void OpenSettings(int tab = 0) => SettingsWindow.ShowSingle(tab);

    // ------------------------------------------------------------------
    // 自動振り分け
    // ------------------------------------------------------------------

    private readonly List<FileSystemWatcher> _desktopWatchers = new();
    private FileChangeBatch? _desktopChanges;

    /// <summary>手でフェンスから外した項目を記録し、ルールで戻さないようにする。</summary>
    public void ExcludeFromRules(IEnumerable<string> paths)
    {
        var set = Config.RuleExclusions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            if (DesktopIconHider.IsOnDesktop(p) && set.Add(p))
                Config.RuleExclusions.Add(p);
        }
        SaveSoon();
    }

    /// <summary>ルールを当てる。force = 自動振り分けがオフでも実行（「今すぐ振り分ける」）。</summary>
    /// <returns>振り分けた件数。</returns>
    public int RunRules(bool force)
    {
        bool enabled = Config.AutoSortEnabled;
        if (force) Config.AutoSortEnabled = true;
        List<(string Path, string FenceId)> moved;
        try { moved = RuleEngine.Apply(Config); }
        finally { Config.AutoSortEnabled = enabled; }

        if (moved.Count == 0) return 0;
        foreach (var fenceId in moved.Select(m => m.FenceId).Distinct())
        {
            if (FindFence(fenceId) is { } w && w.Config.Id == fenceId) w.Reload();
        }
        Log.Info($"auto-sorted {moved.Count} item(s): " +
                 string.Join(" | ", moved.Select(m => $"{Path.GetFileName(m.Path)} → {Config.FindPage(m.FenceId)?.Title}")));
        OnItemsChanged();
        return moved.Count;
    }

    /// <summary>デスクトップに項目が増えたら、少し待ってからルールを当てる。</summary>
    private void SetupDesktopWatchers()
    {
        if (!Config.AutoSortEnabled || Config.Rules.Count == 0)
        {
            DisposeDesktopWatchers();
            return;
        }
        if (_desktopChanges != null) return;
        var batch = _desktopChanges = new FileChangeBatch(TimeSpan.FromSeconds(1.5),
            action => Dispatcher.BeginInvoke(DispatcherPriority.Background, action),
            _ => RunRules(force: false));

        foreach (var dir in new[] { FolderListing.UserDesktop, FolderListing.CommonDesktop }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            FileSystemWatcher? w = null;
            try
            {
                w = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    IncludeSubdirectories = false,
                };
                w.Created += (_, _) => batch.Signal();
                w.Renamed += (_, _) => batch.Signal();
                w.Error += (_, _) => batch.Signal(); // RunRules はデスクトップ全体を再照合する
                w.EnableRaisingEvents = true;
                _desktopWatchers.Add(w);
                w = null;
            }
            catch (Exception ex)
            {
                Log.Error($"デスクトップを監視できません: {dir}", ex);
            }
            finally { w?.Dispose(); }
        }
    }

    private void DisposeDesktopWatchers()
    {
        _desktopChanges?.Dispose();
        _desktopChanges = null;
        foreach (var watcher in _desktopWatchers) watcher.Dispose();
        _desktopWatchers.Clear();
    }

    /// <summary>SSH フェンスを追加する（接続先を入力してもらう）。</summary>
    public void NewRemoteFence()
    {
        var remote = RemoteConnectWindow.Edit(null);
        if (remote == null) return;
        var w = NewFence(FenceMode.Remote, title: remote.Display, rename: false, remote: remote);
        w.Host.Width = Math.Max(w.Host.Width, 420);
        w.Width = w.Host.Width;
        w.SetView(FenceView.Details); // 更新日時・サイズも見たいので詳細表示から
        SaveSoon();
    }

    public void ShowBalloon(string title, string text) => _tray?.ShowBalloon(title, text);

    public void NewPortalFence()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "フェンスに表示するフォルダーを選択" };
        if (dlg.ShowDialog() == true)
            NewFence(FenceMode.Portal, portalPath: dlg.FolderName);
    }

    /// <summary>Rustyfiles のタグを選ぶダイアログを出してタグフェンスを追加する。</summary>
    public void NewTagFence()
    {
        var tag = TagPickerWindow.Pick();
        if (tag is null) return;
        var w = NewFence(FenceMode.Tag, title: $"🏷 {tag.Name}", rename: false);
        w.Config.TagId = tag.Id;
        w.Config.TagName = tag.Name;
        w.SetupWatchers();
        w.Reload();
        SaveSoon();
    }

    /// <summary>tags.json が更新されたときにタグフェンスやタグ列表示中のフェンスを再読み込みする。</summary>
    public void NotifyTagsChanged()
    {
        RustyfilesBridge.InvalidateTagsCache();
        foreach (var w in _windows)
        {
            if (w.Config.Mode == FenceMode.Tag || w.Config.View == FenceView.Details)
                w.Reload();
        }
    }

    private void HandleIpcCommand(string line)
    {
        const string prefix = "ADD_PORTAL|";
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            var path = line[prefix.Length..].Trim();
            Dispatcher.BeginInvoke(() => AddPortalFromExternal(path));
        }
    }

    /// <summary>エクスプローラー／Rustyfiles のコンテキストメニュー「この場所をフェンスにする」から呼ばれたときの処理。</summary>
    public void AddPortalFromExternal(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string normalized;
        try { normalized = Path.GetFullPath(path.TrimEnd('\\') + (path.EndsWith(':') ? "\\" : "")); }
        catch { normalized = path; }
        if (!Directory.Exists(normalized))
        {
            Log.Info($"AddPortalFromExternal: directory not found: {normalized}");
            return;
        }
        if (AllHidden) SetAllHidden(false);

        // すでに同じフォルダーのポータルがあれば前面にフォーカスする
        var existing = _windows.FirstOrDefault(w =>
            w.Pages.Any(p => p.Mode == FenceMode.Portal
                             && string.Equals(p.PortalPath?.TrimEnd('\\'), normalized.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));
        if (existing is not null)
        {
            var page = existing.Pages.First(p => p.Mode == FenceMode.Portal
                && string.Equals(p.PortalPath?.TrimEnd('\\'), normalized.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            existing.SwitchTo(page);
            existing.FocusList();
            Log.Info($"AddPortalFromExternal: focused existing portal {normalized}");
            return;
        }

        var w = NewFence(FenceMode.Portal, portalPath: normalized, rename: false);
        w.FocusList();
        Log.Info($"AddPortalFromExternal: created portal {normalized}");
    }

    public void DeleteFence(FenceWindow w)
    {
        int registered = w.Pages.Where(p => p.Mode == FenceMode.Shortcuts).Sum(p => p.Items.Count);
        var name = w.Pages.Count > 1 ? $"「{w.Host.Title}」（{w.Pages.Count} タブ）" : $"「{w.Host.Title}」";
        var msg = registered > 0
            ? $"フェンス{name}を削除しますか？\n（登録していた {registered} 個のファイル自体は削除されません）"
            : $"フェンス{name}を削除しますか？";
        bool lastUnsorted = w.Pages.Any(p => p.Mode == FenceMode.Unsorted) && IsFenceManaged
                            && Config.AllPages().Count(f => f.Mode == FenceMode.Unsorted) == w.Pages.Count(p => p.Mode == FenceMode.Unsorted);
        if (lastUnsorted)
            msg += "\n\n「フェンスで管理する」モードのため、どのフェンスにも入っていない項目はデスクトップに表示されなくなります" +
                   "（設定で「管理しない」に切り替えると、Windows 標準のアイコンが表示されます）。";
        if (MessageBox.Show(msg, "Fako", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        Config.Fences.Remove(w.Host);
        w.Close();
        OnItemsChanged();
    }

    /// <summary>名前を変えたファイルの登録を、すべてのフェンス・ルールの記録で付け替える。</summary>
    public void ReplacePath(string oldPath, string newPath)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        foreach (var f in Config.AllPages())
        {
            for (int i = 0; i < f.Items.Count; i++)
                if (cmp.Equals(f.Items[i], oldPath)) f.Items[i] = newPath;
        }
        for (int i = 0; i < Config.RuleExclusions.Count; i++)
            if (cmp.Equals(Config.RuleExclusions[i], oldPath)) Config.RuleExclusions[i] = newPath;

        ShellIcons.Invalidate(new[] { oldPath, newPath });
        // SSH フェンスはローカルのリネームで内容が変わらない（再読み込みは SFTP 往復になる）。
        foreach (var w in _windows)
        {
            if (w.Config.Mode != FenceMode.Remote) w.Reload();
        }
        SaveSoon();
    }

    /// <summary>どこかのショートカットフェンスの中身が変わった。</summary>
    public void OnItemsChanged()
    {
        foreach (var w in _windows.Where(w => w.Config.Mode == FenceMode.Unsorted))
            w.Reload();
        SaveSoon();
    }

    // ------------------------------------------------------------------
    // デスクトップのアイコンの管理
    // ------------------------------------------------------------------

    /// <summary>Windows 標準のデスクトップアイコンを、Fako が隠しているか。</summary>
    private bool _iconsHiddenByFako;

    public bool IsFenceManaged => Config.IconMode != DesktopIconMode.NotManaged;

    /// <summary>
    /// 「フェンスで管理する」なら Windows 標準のアイコンを隠し、未整理フェンスを用意する。
    /// 「管理しない」なら（Fako が隠していた場合だけ）標準のアイコンを戻す。
    /// ファイルそのものには一切触らないので、エクスプローラーでは普通に見える。
    /// </summary>
    private void ApplyIconMode()
    {
        try
        {
            if (IsFenceManaged)
            {
                EnsureUnsortedFence();
                if (Desktop.AreIconsVisible())
                {
                    Desktop.SetIconsVisible(false);
                    Log.Info("desktop icons hidden (fence-managed mode)");
                }
                _iconsHiddenByFako = true;
            }
            else if (_iconsHiddenByFako)
            {
                Desktop.SetIconsVisible(true);
                _iconsHiddenByFako = false;
                Log.Info("desktop icons shown (not managed)");
            }
        }
        catch (Exception ex)
        {
            Log.Error("デスクトップアイコンの切り替えに失敗", ex);
        }
    }

    public void SetIconMode(DesktopIconMode mode)
    {
        Config.IconMode = mode;
        ApplyIconMode();
        SaveSoon();
    }

    /// <summary>どのフェンスにも入っていない項目の行き場として、未整理フェンスが無ければ作る。</summary>
    private void EnsureUnsortedFence()
    {
        if (Config.AllPages().Any(f => f.Mode == FenceMode.Unsorted)) return;
        var wa = SystemParameters.WorkArea;
        var config = new FenceConfig
        {
            Mode = FenceMode.Unsorted,
            Title = "未整理",
            Style = Config.DefaultStyle.Clone(),
            Width = 420,
            Height = 280,
            Left = wa.Left + 24,
            Top = wa.Bottom - 280 - 24,
        };
        Config.Fences.Add(config);
        ShowFence(config);
        SaveSoon();
        Log.Info("unsorted fence created");
    }

    // ------------------------------------------------------------------
    // 表示切り替え
    // ------------------------------------------------------------------

    public void ToggleAllHidden() => SetAllHidden(!AllHidden);

    public void SetAllHidden(bool hidden)
    {
        AllHidden = hidden;
        if (!hidden)
        {
            // 再表示時は末尾から順に配置することで、複数フェンスの重なり順を維持する
            for (int i = _windows.Count - 1; i >= 0; i--)
                _windows[i].FadeTo(true);
        }
        else
        {
            for (int i = 0; i < _windows.Count; i++)
                _windows[i].FadeTo(false);
        }
    }

    public void SetDoubleClickToHide(bool enabled)
    {
        Config.DoubleClickToHide = enabled;
        ApplyDoubleClickHook();
        SaveSoon();
    }

    private void ApplyDoubleClickHook()
    {
        bool needHook = Config.DoubleClickToHide || Config.DesktopMarqueeSelect;
        if (needHook && _hook == null)
        {
            try
            {
                _hook = new DesktopDoubleClickHook(Dispatcher)
                {
                    DoubleClickEnabled = Config.DoubleClickToHide,
                    MarqueeEnabled = Config.DesktopMarqueeSelect,
                };
                _hook.DoubleClicked += ToggleAllHidden;
                _hook.MarqueeStarted += OnDesktopMarqueeStarted;
                _hook.MarqueeUpdated += OnDesktopMarqueeUpdated;
                _hook.MarqueeEnded += OnDesktopMarqueeEnded;
                Log.Info("mouse hook installed");
            }
            catch (Exception ex)
            {
                Log.Error("マウスフックの登録に失敗", ex);
            }
        }
        else if (needHook && _hook != null)
        {
            _hook.DoubleClickEnabled = Config.DoubleClickToHide;
            _hook.MarqueeEnabled = Config.DesktopMarqueeSelect;
            if (!Config.DesktopMarqueeSelect)
            {
                _marqueeOverlay?.HideOverlay();
                EndMarqueeGesture();
            }
        }
        else if (!needHook && _hook != null)
        {
            _hook.Dispose();
            _hook = null;
            _marqueeOverlay?.HideOverlay();
            EndMarqueeGesture();
        }
    }

    private void OnDesktopMarqueeUpdated(NativeMethods.POINT start, NativeMethods.POINT current)
    {
        if (AllHidden) return;

        // MarqueeStarted を取りこぼしても、最初の更新で新しいドラッグとして扱う。
        if (!_marqueeGestureActive) BeginMarqueeGesture();

        int left = Math.Min(start.X, current.X);
        int top = Math.Min(start.Y, current.Y);
        int width = Math.Abs(current.X - start.X);
        int height = Math.Abs(current.Y - start.Y);

        _marqueeOverlay ??= new DesktopMarqueeOverlay();
        _marqueeOverlay.ShowAtPhysicalRect(left, top, width, height);

        var rect = new Rect(left, top, width, height);
        var hitFences = new List<FenceWindow>();
        int totalSelectedItems = 0;

        foreach (var w in _windows)
        {
            if (!w.IsVisible) continue;
            if (!_marqueeWindowRects.TryGetValue(w, out var screenRect))
            {
                screenRect = ScreenRect(w);
                _marqueeWindowRects[w] = screenRect;
            }

            if (screenRect.IntersectsWith(rect))
            {
                hitFences.Add(w);
                totalSelectedItems += w.SelectItemsInScreenRect(rect);
            }
            else
            {
                w.SelectItemsInScreenRect(Rect.Empty);
            }
        }

        // 複数フェンスに跨る場合、または項目に当たらずフェンス枠を囲んだ場合はまとめ移動グループを選択
        bool selectGroup = hitFences.Count >= 2 || (hitFences.Count == 1 && totalSelectedItems == 0);
        SetGroupSelection(selectGroup ? hitFences : Array.Empty<FenceWindow>());
    }

    private void OnDesktopMarqueeStarted() => BeginMarqueeGesture();

    /// <summary>範囲選択 1 回分の開始。前回の座標キャッシュを捨てる。</summary>
    private void BeginMarqueeGesture()
    {
        _marqueeGestureActive = true;
        _marqueeWindowRects.Clear();
        foreach (var w in _windows) w.ResetMarqueeBounds();
    }

    private void OnDesktopMarqueeEnded(NativeMethods.POINT start, NativeMethods.POINT end)
    {
        OnDesktopMarqueeUpdated(start, end);
        _marqueeOverlay?.HideOverlay();
        EndMarqueeGesture();
    }

    /// <summary>範囲選択の 1 回分が終わった。フェンス側の座標キャッシュも捨てる。</summary>
    private void EndMarqueeGesture()
    {
        if (!_marqueeGestureActive) return;
        _marqueeGestureActive = false;
        _marqueeWindowRects.Clear();
        foreach (var w in _windows) w.ResetMarqueeBounds();
    }

    private void SetGroupSelection(IEnumerable<FenceWindow> fences)
    {
        var next = fences.ToHashSet();
        foreach (var w in _groupSelection.ToList())
        {
            if (!next.Contains(w))
            {
                _groupSelection.Remove(w);
                w.SetGroupSelected(false);
            }
        }
        foreach (var w in next)
        {
            if (_groupSelection.Add(w))
                w.SetGroupSelected(true);
        }
    }

    // ------------------------------------------------------------------
    // 保存・エラー
    // ------------------------------------------------------------------

    public void SaveSoon()
    {
        if (_saveTimer == null) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private bool _saveFailedReported;
    private bool _saveConflictAsked;
    private string? _pendingSaveNotice;

    /// <summary>トレイが無い間に起きた保存失敗を、トレイ作成後に 1 回だけ知らせる。</summary>
    private void TryShowPendingSaveNotice()
    {
        if (_pendingSaveNotice is not { } notice) return;
        _pendingSaveNotice = null;
        if (_tray is null) return;
        _tray.ShowBalloon("設定を保存できません", notice);
        _saveFailedReported = true;
    }

    private void SaveNow()
    {
        try
        {
            Store.Save(Config);
            _saveFailedReported = false;
            _pendingSaveNotice = null;
        }
        catch (ConfigConflictException ex)
        {
            HandleSaveConflict(ex);
        }
        catch (Exception ex)
        {
            Log.Error($"設定の保存に失敗: {Store.FilePath}", ex);
            var message = $"{ex.Message}\nログ: {Log.CurrentPath}";
            if (_tray is null)
            {
                // 起動直後はトレイがまだ無い。作られた時点で知らせる。
                _pendingSaveNotice ??= message;
                return;
            }
            if (_saveFailedReported) return;
            _tray.ShowBalloon("設定を保存できません", message);
            _saveFailedReported = true;
        }
    }

    /// <summary>初回保存までに別の設定が現れたとき、上書きするか利用者に決めてもらう。</summary>
    private void HandleSaveConflict(ConfigConflictException ex)
    {
        Log.Error("設定の保存が衝突しました", ex);
        if (_saveConflictAsked) return;
        _saveConflictAsked = true;
        var answer = MessageBox.Show(
            $"別の設定ファイルが現れました。\n\n{Store.FilePath}\n\nこの設定で上書きしますか？\n" +
            "［いいえ］を選ぶと、以後の自動保存を止めます（再起動すると読み直します）。",
            "Fako — 設定", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            Store.BlockSaves();
            return;
        }
        try
        {
            Store.Save(Config, allowOverwrite: true);
            _saveFailedReported = false;
        }
        catch (Exception saveError)
        {
            Log.Error("上書き保存に失敗", saveError);
            Store.BlockSaves();
            MessageBox.Show($"設定を保存できませんでした。\n{saveError.Message}\n\n詳細: {Log.CurrentPath}",
                "Fako — 設定", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("未処理の例外", e.Exception);
        MessageBox.Show($"エラーが発生しました。\n{e.Exception.Message}\n\n詳細: {Log.CurrentPath}",
            "Fako", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
