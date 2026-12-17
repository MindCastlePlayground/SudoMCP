using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SudoMcp.Shared;

namespace SudoMcp.Host;

/// <summary>Login-scoped elevated coordinator. No script execution API; only the installed tray can approve.</summary>
internal sealed class AdminHost
{
    readonly BrokerClient broker = new();
    readonly Dictionary<string, WorkerPool> workers = [];
    readonly TrayHandoff transfer = new();
    readonly SemaphoreSlim gate = new(1);
    readonly SemaphoreSlim publishing = new(1);
    const int ClientLimit = 8;
    readonly string sid = WindowsIdentity.GetCurrent().User!.Value;
    readonly int session = Process.GetCurrentProcess().SessionId;

    public async Task RunAsync(CancellationToken stop)
    {
        CheckInstall();
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException(Errors.Elevation);
        using var single = new Mutex(false, @"Local\" + AdminNames.Pipe);
        if (!single.WaitOne(0)) return;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var stamp = SessionLife.Stamp(session);
        if (stamp == 0) throw new UnauthorizedAccessException(AdminNames.Forbidden);
        var watch = Watch(stamp, life);
        try { await Listen(Open, life.Token); }
        finally
        {
            life.Cancel();
            try { await watch; } catch (OperationCanceledException) { }
            foreach (var pool in workers.Values) pool.Dispose();
        }
    }

    // Publishing runs launch probes. Keep accepting status, handoff and approval
    // requests while those processes start, without allowing parallel publishers.
    async Task Listen(Func<NamedPipeServerStream> open, CancellationToken stop)
    {
        var clients = new List<Task>(ClientLimit);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (clients.Count >= ClientLimit) await Task.WhenAny(clients);
                for (int i = clients.Count - 1; i >= 0; i--)
                {
                    if (!clients[i].IsCompleted) continue;
                    await clients[i];
                    clients.RemoveAt(i);
                }
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = open();
                    if (!await PipeFault.AcceptAsync(pipe, AdminNames.Mode, stop)) continue;
                    var connected = pipe;
                    clients.Add(Task.Run(async () =>
                    {
                        using (connected) await Serve(connected, stop);
                    }));
                    pipe = null;
                }
                catch (IOException e) when (PipeFault.IsBusy(e)) { await Task.Delay(100, stop); }
                finally { pipe?.Dispose(); }
            }
        }
        finally { await Task.WhenAll(clients); }
    }

    async Task Watch(long stamp, CancellationTokenSource life)
    {
        while (!life.IsCancellationRequested)
        {
            await Task.Delay(1000, life.Token);
            if (SessionLife.Stamp(session) != stamp) { RuntimeLog.Write(AdminNames.Mode, RuntimeLog.Session); life.Cancel(); }
            await gate.WaitAsync(life.Token);
            try
            {
                foreach (var (id, pool) in workers.ToArray())
                {
                    try
                    {
                        pool.Refresh();
                        if (pool.Finished) { workers.Remove(id); pool.Dispose(); }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                    { RuntimeLog.Write(AdminNames.Mode, AdminNames.Worker, ex); }
                }
            }
            finally { gate.Release(); }
        }
    }

    NamedPipeServerStream Open()
    {
        var acl = new PipeSecurity(); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        // High integrity process creates pipe; explicitly permit medium integrity clients to connect.
        var pipe = NamedPipeServerStreamAcl.Create(AdminNames.Pipe, PipeDirection.InOut, ClientLimit, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl, HandleInheritability.None, PipeAccessRights.TakeOwnership);
        try { PipeLabel.Apply(pipe); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken stop)
    {
        try { await Exchange(pipe, stop); }
        // Includes stream disposal and a client exiting before its PID/token can be read.
        catch (Exception e) when (e is not OutOfMemoryException) { RuntimeLog.Write(AdminNames.Mode, RuntimeLog.Client, e); }
    }

    async Task Exchange(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop); limit.CancelAfter(TimeSpan.FromSeconds(8));
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        try
        {
            var text = new StringBuilder(); var c = new char[1];
            while (text.Length <= AdminNames.MaxMessage)
            {
                if (await reader.ReadAsync(c, limit.Token) == 0) return;
                if (c[0] == '\n') break;
                text.Append(c[0]);
            }
            if (text.Length > AdminNames.MaxMessage) return;
            var request = JsonSerializer.Deserialize<AdminRequest>(text.ToString(), Protocol.Json) ?? throw new InvalidDataException();
            var peer = Peer.Read(pipe);
            if (request.Op == AdminOp.Update && peer.Sid == sid && peer.Session == session)
            {
                AdminResponse result;
                if (!publishing.Wait(0)) result = Fail(AdminNames.UpdateBusy);
                else try
                {
                    SignedUpdate? package = null;
                    pipe.RunAsClient(() => package = SignedUpdate.Read(request.Id));
                    result = new() { Ready = true, Release = await package!.PublishAsync() };
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    RuntimeLog.Write(AdminNames.Mode, AdminNames.UpdateFailed, ex);
                    result = Fail(AdminNames.UpdateFailed + ":" + ex.GetType().Name);
                }
                finally { publishing.Release(); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(result, Protocol.Json));
                return;
            }
            var reply = peer.Sid != sid || peer.Session != session ? Fail(AdminNames.Forbidden) : await Dispatch(request, peer, limit.Token);
            await writer.WriteLineAsync(JsonSerializer.Serialize(reply, Protocol.Json).AsMemory(), limit.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
    }

    async Task<AdminResponse> Dispatch(AdminRequest r, Peer peer, CancellationToken ct)
    {
        if (r.Op == AdminOp.Status) return new() { Ready = true, Release = Releases.Current };
        if (r.Op is AdminOp.LeaveTray or AdminOp.JoinTray)
        {
            lock (transfer) return transfer.Exchange(r, ProcessPath.Read(peer.Pid));
        }
        if (r.Op is not (AdminOp.Approve or AdminOp.Resume) || string.IsNullOrEmpty(r.Id) || r.Id.Length > 200) return Fail(AdminNames.Invalid);
        if (!ProcessPath.Is(peer.Pid, Releases.Entry(Releases.Current, AdminNames.Tray))) return Fail(AdminNames.Forbidden);
        await gate.WaitAsync(ct);
        try
        {
            var snap = await broker.SendAsync(new() { Op = Ops.Snapshot }, ct);
            var grant = snap.Snapshot?.Grants.FirstOrDefault(g => g.Id == r.Id && g.Sid == sid && g.SessionId == session);
            if (grant is null) return Fail(Errors.Missing);
            if (r.Op == AdminOp.Approve)
            {
                var reply = await broker.SendAsync(new() { Op = Ops.Approve, Id = r.Id, ExpiresAt = r.ExpiresAt }, ct);
                if (!reply.Ok) return Fail(reply.Error);
                grant = reply.Grant!;
            }
            else if (grant.State != AccessState.Active || grant.ExpiresAt <= DateTimeOffset.UtcNow) return Fail(Errors.Expired);
            if (!workers.TryGetValue(r.Id, out var worker))
            {
                // A legacy worker can already own this grant.
                if (grant.HeartbeatAt is { } heartbeat && DateTimeOffset.UtcNow - heartbeat < TimeSpan.FromSeconds(3))
                    return new() { Ready = true, Grant = grant };
                worker = new WorkerPool(null, r.Id);
                workers[r.Id] = worker;
            }
            var before = grant.HeartbeatAt;
            worker.Refresh(restart: true);
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(100, ct);
                if (worker.Exited) return Fail(AdminNames.Worker);
                var state = await broker.SendAsync(new() { Op = Ops.Snapshot }, ct);
                var current = state.Snapshot?.Grants.FirstOrDefault(g => g.Id == r.Id);
                if (current is not { State: AccessState.Active } || current.ExpiresAt <= DateTimeOffset.UtcNow) return Fail(Errors.Expired);
                if (current.HeartbeatAt is { } tick && (before is null || tick > before)) return new() { Ready = true, Grant = current };
            }
            return Fail(AdminNames.Worker);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.ComponentModel.Win32Exception) { return Fail(AdminNames.Offline); }
        finally { gate.Release(); }
    }

    static AdminResponse Fail(string error) => new() { Ok = false, Ready = true, Error = error };

    static void CheckInstall()
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), AdminNames.Directory, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException(AdminNames.Protected);
        var root = new DirectoryInfo(AdminNames.Directory);
        for (var dir = root; dir is not null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException(AdminNames.Protected);
        InstalledFiles.CheckDirectory(root);
        var current = Releases.Current;
        if (current != Releases.Base)
        {
            InstalledFiles.CheckPath(new DirectoryInfo(Path.Combine(root.FullName, Releases.Folder)));
            InstalledFiles.CheckDirectory(new DirectoryInfo(Releases.DirectoryFor(current)));
        }
    }
}
