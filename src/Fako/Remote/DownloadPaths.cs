using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Fako.Remote;

/// <summary>同じボリュームに転送を完了してから公開する。名前の空きを確認してから上書きすることはしない。</summary>
internal static class DownloadPaths
{
    internal static string SaveFile(string path, Action<Stream> write, bool overwrite = false)
    {
        EnsureParent(path);
        var staging = StagingPath(path);
        // 作成に失敗した場合は、既存の一時ファイルを後始末の対象にしない。
        var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream) write(stream);
            if (!overwrite) return PublishNew(path, dest => File.Move(staging, dest));
            File.Move(staging, path, overwrite: true);
            return path;
        }
        catch
        {
            CleanUp(() => File.Delete(staging));
            throw;
        }
    }

    internal static string SaveDirectory(string path, Action<string> fill)
    {
        EnsureParent(path);
        var staging = StagingPath(path);
        // Directory.CreateDirectory は既存フォルダーでも成功する。自分が作ったものだけを使う。
        if (!CreateDirectoryW(staging, IntPtr.Zero))
            throw new IOException($"一時フォルダーを作成できません: {staging}", new Win32Exception(Marshal.GetLastWin32Error()));
        try
        {
            fill(staging);
            return PublishNew(path, dest => Directory.Move(staging, dest));
        }
        catch
        {
            CleanUp(() => Directory.Delete(staging, recursive: true));
            throw;
        }
    }

    /// <summary>転送先の親が無ければ作る（呼び出し側に「親を作る」約束を負わせない）。</summary>
    private static void EnsureParent(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    private static string StagingPath(string path) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".fako-{Guid.NewGuid():N}.part");

    private static string PublishNew(string path, Action<string> move)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            var candidate = i == 1 ? path : Path.Combine(dir, $"{stem} ({i}){ext}");
            try
            {
                move(candidate); // 同じ名前を他の転送が先に確定していても置き換えない
                return candidate;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                (File.Exists(candidate) || Directory.Exists(candidate))) { }
        }
    }

    private static void CleanUp(Action remove)
    {
        try { remove(); }
        catch (Exception ex) { Log.Error("ダウンロードの一時データを削除できません", ex); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
