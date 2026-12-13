using System.Diagnostics;
using SudoMcp.Shared;

namespace SudoMcp.Host;

// One owner per stdio connection or approved grant. A replacement inherits the
// owner's token, never a token supplied by the client or by the update package.
internal sealed class WorkerPool(string? client, string? grant) : IDisposable
{
    readonly List<Process> retiring = [];
    Process? active;
    string? release;
    public bool Exited => active is null || active.HasExited;
    public bool Finished => Exited && retiring.All(p => p.HasExited);

    public void Refresh(bool restart = false)
    {
        foreach (var process in retiring.Where(p => p.HasExited).ToArray())
        {
            retiring.Remove(process);
            process.Dispose();
        }
        var next = Releases.Current;
        if (release == next && (!restart || !Exited)) return;
        var start = new ProcessStartInfo(Releases.Entry(next, AdminNames.Host))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Releases.DirectoryFor(next)
        };
        start.ArgumentList.Add(Names.Worker);
        start.ArgumentList.Add(grant is null ? Names.Client : Names.Grant);
        start.ArgumentList.Add(grant ?? client!);
        start.ArgumentList.Add(Names.Parent);
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        var processNext = Process.Start(start) ?? throw new IOException(AdminNames.Worker);
        if (active is not null) retiring.Add(active);
        active = processNext;
        release = next;
    }

    public void Dispose()
    {
        if (active is not null) retiring.Add(active);
        foreach (var process in retiring)
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        retiring.Clear();
        active = null;
    }
}
