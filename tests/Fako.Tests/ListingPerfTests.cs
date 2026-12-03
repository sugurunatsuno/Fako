using System.IO;
using Fako.Interop;
using Xunit;

namespace Fako.Tests;

public sealed class ListingPerfTests
{
    [Fact]
    public void Git_root_follows_the_nearest_current_marker_whether_directory_or_file()
    {
        string root = TestTemp.CreateDirectory();
        try
        {
            string nested = Path.Combine(root, "nested");
            string child = Directory.CreateDirectory(Path.Combine(nested, "child")).FullName;
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Assert.Equal(root, GitStatusReader.FindGitRoot(child));
            string marker = Path.Combine(nested, ".git");
            File.WriteAllText(marker, "gitdir: ../worktrees/nested");
            Assert.Equal(nested, GitStatusReader.FindGitRoot(child));
            File.Delete(marker);
            Assert.Equal(root, GitStatusReader.FindGitRoot(child));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Git_root_checks_at_most_twenty_directories_including_the_input()
    {
        string root = TestTemp.CreateDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            string boundary = root;
            for (int i = 0; i < 19; i++) boundary = Path.Combine(boundary, "a");
            string outside = Directory.CreateDirectory(Path.Combine(boundary, "a")).FullName;
            Assert.Equal(root, GitStatusReader.FindGitRoot(boundary));
            Assert.Null(GitStatusReader.FindGitRoot(outside));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
