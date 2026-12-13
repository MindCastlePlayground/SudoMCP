using System.Security.Principal;
using System.Text.Json;
using SudoMcp.Shared;

namespace SudoMcp.Host;

internal static class AdminDiagnostics
{
    enum Probe { Ready, Timeout, AccessDenied, Unavailable, InvalidResponse, Rejected }
    enum WorkerState { Unknown, NotApplicable, NoHeartbeat, Stale, Online }
    enum ActionHint { CheckBroker, RecoverCoordinator, RequestAccess, AwaitApproval, CheckWorker, None }
    const string Unknown = "unknown", None = "none";

    public static async Task<object> ReadAsync(BrokerClient broker, string client, CancellationToken ct)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        Snapshot? snapshot = null;
        var admin = CheckAsync(async () =>
        {
            var reply = await new AdminClient().SendAsync(new() { Op = AdminOp.Status }, ct);
            return reply.Ok && reply.Ready;
        }, ct);
        var status = await CheckAsync(async () =>
        {
            var reply = await broker.SendAsync(new() { Op = Ops.Snapshot, Client = client }, ct);
            if (!reply.Ok || reply.Snapshot is null) return false;
            snapshot = reply.Snapshot;
            return true;
        }, ct);
        var coordinator = await admin;
        var now = DateTimeOffset.UtcNow;
        var grant = snapshot?.Grants.Where(g => g.Client == client)
            .OrderByDescending(g => g.State is AccessState.Active or AccessState.Pending)
            .ThenByDescending(g => g.CreatedAt).FirstOrDefault();
        var state = grant?.State;
        if (state == AccessState.Active && grant!.ExpiresAt <= now) state = AccessState.Expired;
        var worker = snapshot is null ? WorkerState.Unknown
            : state != AccessState.Active ? WorkerState.NotApplicable
            : grant!.HeartbeatAt is not { } beat ? WorkerState.NoHeartbeat
            : now - beat > Protocol.WorkerHeartbeatLimit ? WorkerState.Stale : WorkerState.Online;
        // A running worker can continue serving its grant while the coordinator is down.
        var next = snapshot is null ? ActionHint.CheckBroker
            : worker == WorkerState.Online ? ActionHint.None
            : coordinator != Probe.Ready ? ActionHint.RecoverCoordinator
            : state == AccessState.Active ? ActionHint.CheckWorker
            : state == AccessState.Pending ? ActionHint.AwaitApproval : ActionHint.RequestAccess;
        return new
        {
            processElevated = elevated, broker = status, brokerElevated = snapshot?.ElevatedBroker,
            coordinator, grant = state is null ? (snapshot is null ? Unknown : None)
                : JsonNamingPolicy.CamelCase.ConvertName(state.Value.ToString()),
            endReason = grant?.EndReason, expiresAt = grant?.ExpiresAt, heartbeatAt = grant?.HeartbeatAt,
            worker, canRunElevated = snapshot is null ? (bool?)null : worker == WorkerState.Online,
            nextAction = next
        };
    }

    static async Task<Probe> CheckAsync(Func<Task<bool>> probe, CancellationToken ct)
    {
        try { return await probe() ? Probe.Ready : Probe.Rejected; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Probe.Timeout; }
        catch (TimeoutException) { return Probe.Timeout; }
        catch (UnauthorizedAccessException) { return Probe.AccessDenied; }
        catch (JsonException) { return Probe.InvalidResponse; }
        catch (IOException) { return Probe.Unavailable; }
    }
}
