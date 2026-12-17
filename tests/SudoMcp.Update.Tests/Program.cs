using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SudoMcp.Host;
using SudoMcp.Shared;

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

// Invoked in a disposable copy of the isolated channel, never under Program Files.
Check(args.Length == 1 && File.Exists(Path.Combine(Releases.Root, ".isolated-update-test")) &&
    Releases.Current == Releases.Base && !Releases.Same(Releases.Root, AdminNames.Directory), "isolated root required");
using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=Isolated test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
File.WriteAllBytes(Path.Combine(Releases.Root, Releases.Publisher), cert.Export(X509ContentType.Cert));
using var bytes = new MemoryStream();
using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
    foreach (var file in Directory.GetFiles(args[0], "SudoMcp.*"))
        zip.CreateEntryFromFile(file, Path.GetFileName(file));
var archive = bytes.ToArray();
var message = Encoding.ASCII.GetBytes($"SudoMCP/v1\n1\n{Convert.ToHexString(SHA256.HashData(archive))}\n");
var update = new SignedUpdate("1", archive, key.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
try { await (update with { Sequence = "2" }).PublishAsync(); throw new Exception("unsigned sequence"); }
catch (CryptographicException) { Check(Releases.Current == Releases.Base, "failed update changed release"); }

var broker = new Broker();
var peer = new Peer("test", "test", Process.GetCurrentProcess().SessionId, "test", true, Environment.ProcessId);
CheckRecovery(peer);
var grant = broker.Dispatch(new() { Op = Ops.RequestAccess, TaskName = "test" }, peer).Grant!;
var expiry = DateTimeOffset.UtcNow.AddMinutes(1);
Check(broker.Dispatch(new() { Op = Ops.Approve, Id = grant.Id, ExpiresAt = expiry }, peer).Ok, "simulated approval");
await update.PublishAsync();
Check(Releases.Current == "1", "activation");
try { await update.PublishAsync(); throw new Exception("replay accepted"); }
catch (InvalidOperationException ex) when (ex.Message == "update.seq") { }
var old = broker.Dispatch(new() { Op = Ops.WorkerNext, Id = grant.Id }, peer);
Check(old.Error == Errors.Retired, "retired worker acquired new work");
var active = broker.Dispatch(new() { Op = Ops.Snapshot }, peer).Snapshot!.Grants.Single();
Check(active.Id == grant.Id && active.State == AccessState.Active && active.ExpiresAt == expiry, "grant changed");
var transfer = new TrayHandoff();
var state = new TrayTransfer(true, [grant.Id], false);
var leave = new AdminRequest { Op = AdminOp.LeaveTray, Id = "0", Tray = state };
var join = new AdminRequest { Op = AdminOp.JoinTray };
var prior = Releases.Entry("0", AdminNames.Tray);
var current = Releases.Entry("1", AdminNames.Tray);
Check(!transfer.Exchange(leave, current).Ok && transfer.Exchange(leave, prior).Ok, "source identity");
Check(!transfer.Exchange(join, prior).Ok && transfer.Exchange(join, current).Tray == state, "pass handoff");
Check(transfer.Exchange(join, current).Tray == null, "pass mode reused after restart");
Console.WriteLine("PASS signature, sequence, replay rejection, launch probes, grant expiry, one-use pass handoff");

static void CheckRecovery(Peer worker)
{
    var client = worker with { Elevated = false };
    var service = new Broker();
    var until = DateTimeOffset.UtcNow.AddMinutes(5);
    var access = service.Dispatch(new() { Op = Ops.RequestAccess, TaskName = "recovery" }, client).Grant!;
    Check(service.Dispatch(new() { Op = Ops.Approve, Id = access.Id, ExpiresAt = until }, worker).Ok, "approval");
    Request Command() => new() { Op = Ops.Submit, Id = Guid.NewGuid().ToString("N"),
        Run = new() { Cwd = Releases.Root, Code = "unused", Description = "simulated recovery" } };
    var first = Command();
    var queued = service.Dispatch(first, client).Job!;
    var poll = new Request { Op = Ops.WorkerNext, Id = access.Id, PollStamp = 1, RunningIds = [] };
    Check(queued.State == JobState.Queued && !service.Dispatch(poll, client).Ok, "unprivileged dequeue");
    access.HeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    Check(service.Dispatch(poll, worker).Job?.Id == queued.Id && access.ExpiresAt == until, "resume original grant");
    Check(service.Dispatch(poll with { PollStamp = 2 }, worker).Job is null, "lost assignment replay");
    Check(service.Dispatch(first, client).Job?.State == JobState.OutcomeUnknown, "unknown result lost");
    var second = service.Dispatch(Command(), client).Job!;
    Check(service.Dispatch(poll, worker).Job is null, "late poll took a second job");
    Check(service.Dispatch(poll with { PollStamp = 3 }, worker).Job?.Id == second.Id, "next assignment");
    var done = new Request { Op = Ops.WorkerResult, Id = second.Id, Result = new() { ExitCode = 0 } };
    Check(service.Dispatch(done, worker).Ok && !service.Dispatch(done, worker).Ok, "duplicate result");
    var waiting = Command();
    service.Dispatch(waiting, client);
    access.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
    var heartbeat = access.HeartbeatAt;
    Check(!service.Dispatch(poll with { PollStamp = 4 }, worker).Ok &&
        access.HeartbeatAt == heartbeat && service.Dispatch(waiting, client).Job?.State == JobState.Expired, "expired grant dispatched work");
    Check(service.Dispatch(Command(), client).Error == Errors.TaskName, "expired grant bypassed task name");
    var pending = service.Dispatch(Command() with { TaskName = "second request" }, client);
    Check(pending.Job?.State == JobState.NeedsApproval && pending.Grant?.Id != access.Id, "renewed expired grant");
    var id = pending.Grant!.Id;
    Check(service.Dispatch(new() { Op = Ops.Approve, Id = id }, worker).Ok, "second approval");
    service.Dispatch(new() { Op = Ops.Revoke, Id = id }, client);
    Check(!service.Dispatch(poll with { Id = id, PollStamp = 5 }, worker).Ok, "revoked grant recovered");
    Console.WriteLine("PASS simulated grant reconnect, lost assignment, late poll, duplicate result, expiry and revocation");
}
