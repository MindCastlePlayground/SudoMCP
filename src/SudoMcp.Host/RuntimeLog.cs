using SudoMcp.Shared;

namespace SudoMcp.Host;

/// <summary>Lifecycle diagnostics only: never log requests, commands, credentials or output.</summary>
internal static class RuntimeLog
{
    internal const string Started = "started", Stopped = "stopped", Fatal = "fatal", Client = "client_disconnected", Session = "session_ended";
    internal const string Offline = "broker_offline", Reconnected = "broker_reconnected", Disconnected = "disconnected_before_accept";
    const string Folder = "logs", FileName = "runtime.log", Previous = "runtime.previous.log";
    const int Limit = 524288;
    static readonly object Gate = new();
    public static void Write(string mode, string stage, Exception? error = null)
    {
        try
        {
            lock (Gate)
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Protocol.Product, Folder);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, FileName);
                if (System.IO.File.Exists(path) && new FileInfo(path).Length > Limit)
                    System.IO.File.Move(path, Path.Combine(dir, Previous), true);
                System.IO.File.AppendAllText(path, $"{DateTimeOffset.UtcNow:o} pid={Environment.ProcessId} {mode} {stage} {error?.GetType().Name} {error?.HResult:X8}{Environment.NewLine}");
            }
        }
        catch { /* A diagnostic write must never stop the runtime. */ }
    }
}

internal static class PipeFault
{
    const int Busy = 231;
    public static bool IsBusy(IOException error) => (error.HResult & 0xffff) == Busy;
    // A client can open and close the published instance before ConnectNamedPipe runs.
    public static async Task<bool> AcceptAsync(System.IO.Pipes.NamedPipeServerStream pipe, string mode, CancellationToken ct)
    {
        try { await pipe.WaitForConnectionAsync(ct); return true; }
        catch (IOException ex) when ((uint)ex.HResult is 0x8007006D or 0x800700E8 or 0x800700E9)
        {
            RuntimeLog.Write(mode, RuntimeLog.Disconnected, ex);
            return false;
        }
    }
}
