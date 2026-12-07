using System.IO;
using Fako.Interop;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// Git リポジトリのルート探索。一覧では同じフォルダーの項目が何百件も並ぶため、
/// 1 件ごとに親ディレクトリをたどり直さないこと（キャッシュ）を確認する。
/// </summary>
public sealed class GitStatusReaderTests : IDisposable
{
    private readonly string _root;

    public GitStatusReaderTests()
    {
        _root = TestTemp.CreateDirectory();
        GitStatusReader.InvalidateAll();
    }

    public void Dispose()
    {
        GitStatusReader.InvalidateAll();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Finds_the_repository_root_from_a_nested_directory()
    {
        var repo = Path.Combine(_root, "repo");
        var nested = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(nested);

        Assert.Equal(repo, GitStatusReader.FindGitRoot(nested));
    }

    [Fact]
    public void Finds_the_repository_root_when_git_is_a_file()
    {
        // worktree や submodule では .git がファイルになる。
        var repo = Path.Combine(_root, "worktree");
        var nested = Path.Combine(repo, "docs");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: C:/repo/.git/worktrees/worktree");

        Assert.Equal(repo, GitStatusReader.FindGitRoot(nested));
    }

    [Fact]
    public void Reuses_a_recent_lookup_instead_of_walking_up_again()
    {
        var repo = Path.Combine(_root, "repo");
        var nested = Path.Combine(repo, "a", "b");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(nested);

        Assert.Equal(repo, GitStatusReader.FindGitRootCached(nested));

        // 直後の呼び出しは覚えている結果を返す。ここで .git を消しても同じ結果なら、
        // ファイルシステムをたどり直していないことになる（猶予は 15 秒）。
        Directory.Delete(Path.Combine(repo, ".git"), recursive: true);
        Assert.Equal(repo, GitStatusReader.FindGitRootCached(nested));
    }
}
