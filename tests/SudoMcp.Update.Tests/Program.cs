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
