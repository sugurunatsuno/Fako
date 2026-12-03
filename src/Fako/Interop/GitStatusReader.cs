using System.Diagnostics;
using System.IO;

namespace Fako.Interop;

/// <summary>
/// Git リポジトリ内のファイル状態（Git 状態・最新コミットのメッセージ／作成者／日時／ハッシュ）を
/// フォルダー単位でキャッシュして返す。Git 列が表示されているときだけ呼び出す。
/// </summary>
internal static class GitStatusReader
{
    public readonly record struct GitFileInfo(string Status, string Message, string Author, string Date, string Hash);

    private sealed class RepoCache
    {
        public DateTime FetchedAtUtc { get; init; }
        public string RepoRoot { get; init; } = "";
        public Dictionary<string, string> StatusByPath { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public string HeadMessage { get; init; } = "";
        public string HeadAuthor { get; init; } = "";
        public string HeadDate { get; init; } = "";
        public string HeadHash { get; init; } = "";
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, RepoCache?> DirCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    public static void InvalidateAll()
    {
        lock (Gate) DirCache.Clear();
    }

    public static GitFileInfo GetInfo(string path, bool includeCommitInfo)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith("::", StringComparison.Ordinal) || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            return default;

        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return default;

        var cache = GetOrLoadRepo(dir, includeCommitInfo);
        if (cache is null) return default;

        string status = cache.StatusByPath.TryGetValue(path.TrimEnd('\\'), out var st) ? st : "";
        if (!includeCommitInfo)
            return new GitFileInfo(status, "", "", "", "");

        return new GitFileInfo(status, cache.HeadMessage, cache.HeadAuthor, cache.HeadDate, cache.HeadHash);
    }

    private static RepoCache? GetOrLoadRepo(string dir, bool includeCommitInfo)
    {
        var root = FindGitRoot(dir);
        if (root is null) return null;

        lock (Gate)
        {
            if (DirCache.TryGetValue(root, out var existing)
                && existing is not null
                && DateTime.UtcNow - existing.FetchedAtUtc < CacheTtl
                && (!includeCommitInfo || existing.HeadHash.Length > 0))
            {
                return existing;
            }
        }

        var statusMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var porcelain = RunGit(root, "status --porcelain -uall");
        if (porcelain is not null)
        {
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
        }

        string msg = "", author = "", date = "", hash = "";
        if (includeCommitInfo)
        {
            var log = RunGit(root, "log -1 --format=%h%x1f%an%x1f%ad%x1f%s --date=format:%Y/%m/%d\\ %H:%M");
            if (!string.IsNullOrWhiteSpace(log))
            {
                var parts = log.Trim().Split('\x1f');
                if (parts.Length >= 4)
                {
                    hash = parts[0];
                    author = parts[1];
                    date = parts[2];
                    msg = parts[3];
                }
            }
        }

        var loaded = new RepoCache
        {
            FetchedAtUtc = DateTime.UtcNow,
            RepoRoot = root,
            StatusByPath = statusMap,
            HeadMessage = msg,
            HeadAuthor = author,
            HeadDate = date,
            HeadHash = hash,
        };
        lock (Gate) DirCache[root] = loaded;
        return loaded;
    }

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

    private static string? RunGit(string workingDir, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", args)
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            });
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(1500))
            {
                try { p.Kill(); } catch { }
                return null;
            }
            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }
}
