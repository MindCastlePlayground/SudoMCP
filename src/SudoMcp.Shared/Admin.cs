using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace SudoMcp.Shared;

public static class AdminNames
{
    public const string Mode = "admin", Host = "SudoMcp.Host.exe", Tray = "SudoMcp.Tray.exe", Launcher = "SudoMcp.Admin.exe";
    public const string Folder = "SudoMCP", Prefix = "SudoMCP-Admin-";
    public const string Offline = "admin_unavailable", Forbidden = "admin_forbidden", Invalid = "admin_invalid_request", Protected = "admin_requires_protected_install", Worker = "admin_worker_failed";
    public const int MaxMessage = 65536;
    public const string Update = "update", UpdateFailed = "update_failed", UpdateBusy = "update_busy", Probe = "--probe-release";
    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Folder);
    public static string Pipe => Protocol.Pipe + ".admin." + WindowsIdentity.GetCurrent().User!.Value + "." + Process.GetCurrentProcess().SessionId;
}
public enum AdminOp { Status, Approve, Resume, Update, LeaveTray, JoinTray }
public sealed record TrayTransfer(bool Passing, string[] Automatic, bool Show);
public sealed record AdminRequest
{
    public AdminOp Op { get; init; }
    public string Id { get; init; } = "";
    public DateTimeOffset? ExpiresAt { get; init; }
    public TrayTransfer? Tray { get; init; }
}
public sealed record AdminResponse
{
    public bool Ok { get; init; } = true;
    public string Error { get; init; } = "";
    public bool Ready { get; init; }
    public AccessInfo? Grant { get; init; }
    public TrayTransfer? Tray { get; init; }
    public string? Release { get; init; }
}
public static class ProcessPath
{
    public static string Read(int pid)
    {
        var handle = OpenProcess(0x1000, false, (uint)pid);
        if (handle == IntPtr.Zero) throw new UnauthorizedAccessException();
        try
        {
            var value = new StringBuilder(32768); var length = value.Capacity;
            if (!QueryFullProcessImageName(handle, 0, value, ref length)) throw new UnauthorizedAccessException();
            return Path.GetFullPath(value.ToString());
        }
        finally { CloseHandle(handle); }
    }
    public static bool Is(int pid, string expected) => string.Equals(Read(pid), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
public sealed class AdminClient
{
    public string? ExpectedHostPath { get; set; }
    public async Task<AdminResponse> SendAsync(AdminRequest request, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(request.Op switch { AdminOp.Status => 1, AdminOp.Update => 45, _ => 8 }));
        using var pipe = new NamedPipeClientStream(".", AdminNames.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        await pipe.ConnectAsync(limit.Token);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid) ||
            !ProcessPath.Is((int)pid, ExpectedHostPath ?? Path.Combine(AdminNames.Directory, AdminNames.Host))) throw new UnauthorizedAccessException();
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, Protocol.Json).AsMemory(), limit.Token);
        var line = await reader.ReadLineAsync(limit.Token) ?? throw new IOException(AdminNames.Offline);
        return JsonSerializer.Deserialize<AdminResponse>(line, Protocol.Json) ?? throw new IOException(AdminNames.Invalid);
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);
}
