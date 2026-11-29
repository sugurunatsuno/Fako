using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Threading;

namespace Fako.Remote;

/// <summary>
/// ドラッグしたファイルの中身を、エクスプローラー側から読まれた時点で初めてダウンロードするストリーム。
/// 取得は呼び出し側（エクスプローラーのコピー処理）のスレッドで待つので、UI スレッドは止めない。
/// </summary>
internal sealed class RemoteDownloadStream : IStream
{
    private readonly Func<Task<string>> _start;
    private readonly long _size;
    private readonly string _name;
    private Task<string>? _task;
    private FileStream? _file;
    private string? _path;

    /// <param name="start">ダウンロードを開始し、できあがったローカル パスを返す処理。</param>
    /// <param name="size">事前に分かっているサイズ（Stat を待たせないために使う）。</param>
    public RemoteDownloadStream(Func<Task<string>> start, long size, string name)
    {
        _start = start;
        _size = size;
        _name = name;
    }

    /// <summary>最初の読み取りまで転送を始めない（ドラッグしただけで転送しない）。</summary>
    private FileStream File
    {
        get
        {
            if (_file != null) return _file;
            _task ??= _start();
            _path ??= _task.GetAwaiter().GetResult(); // 読む側のスレッドで待つ（UI スレッドではない）
            _file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return _file;
        }
    }

    public void Read(byte[] pv, int cb, IntPtr pcbRead)
    {
        int n = File.Read(pv, 0, cb);
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, n);
        if (n == 0)
        {
            // 読み終わったら閉じる（一時ファイルを掴みっぱなしにしない）。参照は残し、必要なら開き直す。
            _file?.Dispose();
            _file = null;
        }
    }

    public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
    {
        long pos = File.Seek(dlibMove, (SeekOrigin)dwOrigin);
        if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, pos);
    }

    public void Stat(out STATSTG pstatstg, int grfStatFlag)
    {
        // ここで転送を待つと、まだ読み始めていないのに止まってしまうので、分かっているサイズだけ返す。
        pstatstg = new STATSTG
        {
            cbSize = _size,
            type = 2, // STGTY_STREAM
            pwcsName = (grfStatFlag & 1) != 0 ? null! : _name, // STATFLAG_NONAME
        };
        if (_file != null) pstatstg.cbSize = _file.Length;
        else if (_path != null && System.IO.File.Exists(_path)) pstatstg.cbSize = new FileInfo(_path).Length;
    }

    public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
    {
        var buf = new byte[81920];
        long total = 0;
        while (total < cb)
        {
            int n = File.Read(buf, 0, (int)Math.Min(buf.Length, cb - total));
            if (n == 0) break;
            pstm.Write(buf.Length == n ? buf : buf[..n], n, IntPtr.Zero);
            total += n;
        }
        if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, total);
        if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, total);
    }

    public void Write(byte[] pv, int cb, IntPtr pcbWritten) => throw new COMException("読み取り専用", unchecked((int)0x80030005));
    public void SetSize(long libNewSize) => throw new COMException("読み取り専用", unchecked((int)0x80030005));
    public void Commit(int grfCommitFlags) { }
    public void Revert() { }
    public void LockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("未対応", unchecked((int)0x80030001));
    public void UnlockRegion(long libOffset, long cb, int dwLockType) => throw new COMException("未対応", unchecked((int)0x80030001));
    public void Clone(out IStream ppstm) => throw new COMException("未対応", unchecked((int)0x80030001));
}

/// <summary>OLE のコールバック（UI スレッド）で、待つ間もメッセージを処理するための待ち合わせ。</summary>
internal static class DispatcherWait
{
    /// <summary>
    /// <paramref name="task"/> の完了を待つ。<paramref name="pump"/> が true なら、
    /// 待っている間も他のウィンドウの操作や描画を止めない（UI スレッド上でのみ使う）。
    /// </summary>
    public static void Wait(Task task, bool pump)
    {
        if (!pump || task.IsCompleted || !IsUiThread)
        {
            task.GetAwaiter().GetResult();
            return;
        }
        PumpUntil(task);
        task.GetAwaiter().GetResult();
    }

    public static T Result<T>(Task<T> task, bool pump)
    {
        if (!pump || task.IsCompleted || !IsUiThread) return task.GetAwaiter().GetResult();
        PumpUntil(task);
        return task.GetAwaiter().GetResult();
    }

    private static bool IsUiThread =>
        Application.Current is { } app && app.Dispatcher.CheckAccess();

    private static void PumpUntil(Task task)
    {

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        void Tick(object? sender, EventArgs e)
        {
            if (!task.IsCompleted) return;
            timer.Stop();
            frame.Continue = false;
        }
        timer.Tick += Tick;
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
            timer.Tick -= Tick;
        }
    }
}
