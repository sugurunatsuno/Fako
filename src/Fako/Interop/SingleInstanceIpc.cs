using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Fako.Interop;

/// <summary>
/// すでに起動している Fako インスタンスへコマンドライン指示（--add-portal など）を届ける名前付きパイプ IPC。
/// </summary>
internal sealed class SingleInstanceIpc : IDisposable
{
    private readonly string _pipeName;
    private readonly Action<string> _onCommand;
    private readonly CancellationTokenSource _cts = new();

    public static string PipeNameForHash(uint hash) => $"Fako.Ipc.{hash:x8}";

    public SingleInstanceIpc(string pipeName, Action<string> onCommand)
    {
        _pipeName = pipeName;
        _onCommand = onCommand;
        _ = Task.Run(ListenLoopAsync);
    }

    /// <summary>起動中の別インスタンスへ 1 行コマンドを送る。成功したら true。</summary>
    public static bool TrySend(string pipeName, string command, int timeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(command);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>コマンドライン引数から --add-portal &lt;path&gt; を取り出す。</summary>
    public static string? ParseAddPortalArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--add-portal", StringComparison.OrdinalIgnoreCase))
            {
                var p = args[i + 1].Trim().Trim('"');
                if (p.Length > 0) return p;
            }
        }
        return null;
    }

    private async Task ListenLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                    _onCommand(line);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error("IPC パイプ受信エラー", ex);
                try { await Task.Delay(500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
