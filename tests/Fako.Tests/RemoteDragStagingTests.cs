using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Fako.Remote;
using Xunit;

namespace Fako.Tests;

public sealed class RemoteDragStagingTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateDirectory();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Stream_does_not_start_downloading_until_content_is_read()
    {
        var path = Write("a.txt", "hello");
        int started = 0;
        var stream = new RemoteDownloadStream(() =>
        {
            started++;
            return Task.FromResult(path);
        }, 5, "a.txt");

        stream.Stat(out var stat, 0);

        Assert.Equal(0, started);           // Stat はサイズだけ返し、転送を始めない
        Assert.Equal(5, stat.cbSize);
        Assert.Equal("a.txt", stat.pwcsName);

        var buffer = new byte[5];
        stream.Read(buffer, 5, IntPtr.Zero);

        Assert.Equal(1, started);
        Assert.Equal("hello", Encoding.UTF8.GetString(buffer));
    }

    [Fact]
    public void Stream_downloads_only_once_for_repeated_reads()
    {
        var path = Write("b.txt", "abcdef");
        int started = 0;
        var stream = new RemoteDownloadStream(() =>
        {
            started++;
            return Task.FromResult(path);
        }, 6, "b.txt");

        var first = new byte[3];
        stream.Read(first, 3, IntPtr.Zero);
        var second = new byte[3];
        stream.Read(second, 3, IntPtr.Zero);

        Assert.Equal(1, started);
        Assert.Equal("abc", Encoding.UTF8.GetString(first));
        Assert.Equal("def", Encoding.UTF8.GetString(second));
        Assert.Equal(6, streamSize(stream));
    }

    [Fact]
    public void Stream_reports_download_failures_to_the_reader()
    {
        var stream = new RemoteDownloadStream(
            () => Task.FromException<string>(new IOException("接続が切れました")), 10, "c.txt");

        var error = Assert.ThrowsAny<Exception>(() => stream.Read(new byte[1], 1, IntPtr.Zero));

        Assert.Contains("接続が切れました", error.Message);
    }

    private static long streamSize(RemoteDownloadStream stream)
    {
        stream.Stat(out var stat, 0);
        return stat.cbSize;
    }

    [Fact]
    public void Stat_and_Seek_work_after_the_stream_was_read_to_the_end()
    {
        var path = Write("d.txt", "abcdef");
        var stream = new RemoteDownloadStream(() => Task.FromResult(path), 6, "d.txt");
        var buffer = new byte[6];
        stream.Read(buffer, 6, IntPtr.Zero);

        stream.Stat(out var stat, 0);
        Assert.Equal(6, stat.cbSize);

        stream.Seek(0, 0, IntPtr.Zero);
        var again = new byte[3];
        stream.Read(again, 3, IntPtr.Zero);
        Assert.Equal("abc", Encoding.UTF8.GetString(again));
    }
}