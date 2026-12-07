using System.Diagnostics;
using System.IO;
using System.Text;

namespace Fako.Interop;

/// <summary>
/// Git リポジトリ内のファイル状態（Git 状態・最新コミットのメッセージ／作成者／日時／ハッシュ）を
/// フォルダー単位でキャッシュして返す。Git 列が表示されているときだけ呼び出す。
/// </summary>
internal static class GitStatusReader
{
    public readonly record struct GitFileInfo(string Status, string Message, string Author, string Date, string Hash);

    /// <summary>リポジトリ 1 つ分の <c>git status</c> の結果。失敗も短い猶予だけ覚える。</summary>
    private sealed record StatusEntry(DateTime FetchedAtUtc, bool Failed, Dictionary<string, string> ByPath);

    /// <summary>リポジトリ 1 つ分の最新コミット。status とは独立にキャッシュする。</summary>
    private sealed record CommitEntry(
        DateTime FetchedAtUtc, bool Failed, string Message, string Author, string Date, string Hash);

    /// <summary>ディレクトリごとのリポジトリルート探索結果（見つからなかった結果も含む）。</summary>
    private readonly record struct RootLookup(string? Root, DateTime FetchedAtUtc);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, StatusEntry> StatusCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CommitEntry> CommitCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, RootLookup> RootCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>同じリポジトリを同時に読む呼び出しを 1 回の git 実行にまとめる。</summary>
    private static readonly Dictionary<string, Lazy<StatusEntry>> LoadingStatus = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Lazy<CommitEntry>> LoadingCommit = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> NoStatus = new(StringComparer.OrdinalIgnoreCase);
    private const int RootCacheLimit = 4096;
    private const int RepoCacheLimit = 64;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);
    // git が応答しない・git が無い等の失敗を覚えておく猶予。毎項目でプロセス起動を試みない。
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(15);
    // リポジトリの外にあるディレクトリも「外」として覚えておく。ファイル 1 件ごとに
    // 親ディレクトリを何段もたどる stat が発生するのを防ぐ（見つかったときと同じ猶予）。
    private static readonly TimeSpan RootCacheTtl = TimeSpan.FromSeconds(15);

    // git status は大きなリポジトリで数秒かかることがある。-uall は特に重い。
    private const int StatusTimeoutMs = 10_000;
    private const int LogTimeoutMs = 2_000;
    private const int FlushTimeoutMs = 2_000;

    /// <summary>リポジトリの状態をすべて忘れる（テスト用。通常は TTL で自然に更新される）。</summary>
    public static void InvalidateAll()
    {
        lock (Gate)
        {
            StatusCache.Clear();
            CommitCache.Clear();
            RootCache.Clear();
        }
    }

    public static GitFileInfo GetInfo(string path, bool includeCommitInfo)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith("::", StringComparison.Ordinal)
            || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            return default;

        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return default;

        var root = FindGitRootCached(dir);
        if (root is null) return default;

        var status = GetStatus(root);
        string st = "";
        if (!status.Failed && status.ByPath.TryGetValue(path.TrimEnd('\\'), out var found))
            st = found;

        if (!includeCommitInfo) return new GitFileInfo(st, "", "", "", "");

        // 状態の取得に失敗しても、コミット情報は別キャッシュなので出せる。
        var commit = GetCommit(root);
        return commit.Failed
            ? new GitFileInfo(st, "", "", "", "")
            : new GitFileInfo(st, commit.Message, commit.Author, commit.Date, commit.Hash);
    }

    private static StatusEntry GetStatus(string root) =>
        GetOrLoad(StatusCache, LoadingStatus, root,
            entry => IsFresh(entry.FetchedAtUtc, entry.Failed),
            () => LoadStatus(root));

    private static CommitEntry GetCommit(string root) =>
        GetOrLoad(CommitCache, LoadingCommit, root,
            entry => IsFresh(entry.FetchedAtUtc, entry.Failed),
            () => LoadCommit(root));

    private static bool IsFresh(DateTime fetchedAtUtc, bool failed) =>
        DateTime.UtcNow - fetchedAtUtc < (failed ? FailureTtl : CacheTtl);

    /// <summary>
    /// キャッシュ付きの読み込み。同じリポジトリを複数のワーカーが同時に読みに来ても
    /// git を二重に起動しないよう、1 つの読み込みを共有する（実行自体はロックの外）。
    /// </summary>
    private static T GetOrLoad<T>(
        Dictionary<string, T> cache,
        Dictionary<string, Lazy<T>> loading,
        string root,
        Func<T, bool> isFresh,
        Func<T> load)
    {
        lock (Gate)
        {
            if (cache.TryGetValue(root, out var existing) && isFresh(existing)) return existing;
        }

        Lazy<T> lazy;
        lock (Gate)
        {
            if (cache.TryGetValue(root, out var existing) && isFresh(existing)) return existing;
            if (!loading.TryGetValue(root, out lazy!))
            {
                lazy = new Lazy<T>(load, LazyThreadSafetyMode.ExecutionAndPublication);
                loading[root] = lazy;
            }
        }

        T value;
        try
        {
            value = lazy.Value;
        }
        finally
        {
            lock (Gate)
            {
                if (loading.TryGetValue(root, out var current) && ReferenceEquals(current, lazy))
                    loading.Remove(root);
            }
        }

        lock (Gate)
        {
            // 待っている間に別の経路がより新しい結果を入れていたら、そちらを返す。
            if (cache.TryGetValue(root, out var newer) && isFresh(newer)) return newer;
            if (cache.Count >= RepoCacheLimit) cache.Clear();
            cache[root] = value;
        }
        return value;
    }

    private static StatusEntry LoadStatus(string root)
    {
        var porcelain = RunGit(root, "status --porcelain -uall", StatusTimeoutMs);
        if (porcelain is null)
        {
            // タイムアウト・git 不在・インデックスのロック等。空の一覧として覚えると
            // 成功と区別できないので、失敗として短い猶予だけ覚える。
            return new StatusEntry(DateTime.UtcNow, Failed: true, NoStatus);
        }

        var statusMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length < 4) continue;
            string code = line[..2].Trim();
            string rel = line[3..].Trim().Trim('"');
            int arrow = rel.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrow >= 0) rel = rel[(arrow + 4)..].Trim('"');
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\'))).TrimEnd('\\');
            statusMap[full] = FormatGitCode(code);
        }
        return new StatusEntry(DateTime.UtcNow, Failed: false, statusMap);
    }

    private static CommitEntry LoadCommit(string root)
    {
        var log = RunGit(root, "log -1 --format=%h%x1f%an%x1f%ad%x1f%s --date=format:%Y/%m/%d\\ %H:%M", LogTimeoutMs);
        if (string.IsNullOrWhiteSpace(log))
            return new CommitEntry(DateTime.UtcNow, Failed: true, "", "", "", "");

        var parts = log.Trim().Split('\x1f');
        if (parts.Length < 4)
            return new CommitEntry(DateTime.UtcNow, Failed: true, "", "", "", "");

        // hash / author / date / subject
        return new CommitEntry(DateTime.UtcNow, Failed: false, parts[3], parts[1], parts[2], parts[0]);
    }

    /// <summary>
    /// そのディレクトリが属する Git リポジトリのルートを返す（無ければ null）。
    /// internal はテスト用。
    /// </summary>
    internal static string? FindGitRoot(string dir)
    {
        var cur = dir;
        for (int i = 0; i < 20 && !string.IsNullOrEmpty(cur); i++)
        {
            // 通常のリポジトリはディレクトリ、worktree はファイル。各階層を一度だけ問い合わせる。
            if (Path.Exists(Path.Combine(cur, ".git")))
                return cur;
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    /// <summary>
    /// <see cref="FindGitRoot"/> の結果をディレクトリ単位で覚えておく。
    /// 一覧では同じフォルダーの項目が何百件も並ぶため、1 件ごとに親をたどり直さない。
    /// internal はテスト用。
    /// </summary>
    internal static string? FindGitRootCached(string dir)
    {
        lock (Gate)
        {
            if (RootCache.TryGetValue(dir, out var hit) && DateTime.UtcNow - hit.FetchedAtUtc < RootCacheTtl)
                return hit.Root;
        }

        var root = FindGitRoot(dir);
        lock (Gate)
        {
            if (RootCache.Count >= RootCacheLimit) RootCache.Clear();
            RootCache[dir] = new RootLookup(root, DateTime.UtcNow);
        }
        return root;
    }

    private static string FormatGitCode(string code) => code switch
    {
        "??" => "Untracked",
        "M" or "MM" => "Modified",
        "A" or "AM" => "Added",
        "D" => "Deleted",
        "R" => "Renamed",
        "U" or "UU" => "Conflict",
        _ => code,
    };

    private static string? RunGit(string workingDir, string args, int timeoutMs)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo("git", args)
                {
                    WorkingDirectory = workingDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
            };
            if (!p.Start()) return null;

            // 標準出力・標準エラーを非同期に読み続ける。ReadToEnd で stdout を先に
            // 読み切ると、stderr がパイプのバッファーを埋めた瞬間に git が止まり、
            // タイムアウト判定まで到達しない（ワーカースレッドを 1 本失う）。
            var outputGate = new object();
            var stdout = new StringBuilder();
            var stdoutClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) { stdoutClosed.TrySetResult(); return; }
                lock (outputGate) stdout.AppendLine(e.Data);
            };
            // 標準エラーは内容を使わないが、読み続けないとバッファーが埋まって git が止まる。
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) stderrClosed.TrySetResult();
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(FlushTimeoutMs); } catch { }
                CancelReads(p);
                return null;
            }

            // プロセスが終わっても、パイプを握っている子プロセスがいると読み取りは終わらない。
            // EOF（Data == null）までを上限付きで待つ。打ち切った出力は不完全なので成功扱いしない。
            if (!Task.WhenAll(stdoutClosed.Task, stderrClosed.Task).Wait(FlushTimeoutMs))
            {
                CancelReads(p);
                return null;
            }

            string output;
            lock (outputGate) output = stdout.ToString();
            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static void CancelReads(Process p)
    {
        try { p.CancelOutputRead(); } catch { }
        try { p.CancelErrorRead(); } catch { }
    }
}
