using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SudoMcp.Shared;

namespace SudoMcp.Tray;

internal sealed record Pairing(string Instance, string Name, string Host, int Port, string Pin, string Thumbprint);
internal sealed record LinuxJob(string Id, string Instance, int Uid, string User, string Target,
    string[] Argv, string Cwd, int TimeoutSeconds, string TaskName, string Description, string Digest,
    JobState Status, double Created, double Deadline, double? Until, string? GrantId, int? ExitCode,
    bool TimedOut, bool Truncated, bool Automatic)
{
    public static DateTimeOffset When(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    public string Key => RemoteHub.Key(Instance, Id);
    public string Actor => $"{User} (uid {Uid})";
    public string As => Target == "root" || Uid == 0 ? "root" : User;
    // Show argument boundaries literally, including empty strings, control characters and embedded newlines.
    public string Command => JsonSerializer.Serialize(Argv, RemoteHub.DisplayJson);
    public JobInfo ToJob(string name) => new()
    {
        Id = Key, Client = Instance, ClientName = $"{name} · {User} → {As}", TaskName = TaskName,
        OwnerSid = Actor, GrantId = RemoteHub.Key(Instance, GrantId ?? Id), CreatedAt = When(Created), State = Status,
        Run = new() { Code = Command, Cwd = Cwd, Description = Description, TimeoutSeconds = TimeoutSeconds,
            Privilege = As == "root" ? Privilege.Elevated : Privilege.Normal },
        Result = ExitCode is not null || Status is JobState.Failed or JobState.OutcomeUnknown ? new()
        {
            ExitCode = ExitCode ?? -1, Engine = As == "root" ? "sudo" : "exec", Identity = As,
            EnvironmentAt = When(Created), EnvironmentId = Instance,
            Error = TimedOut ? RemoteText.Timeout : ""
        } : null
    };
    public AccessInfo ToGrant(string name, bool active) => new()
    {
        Id = Key, Client = Instance, ClientName = name, User = Actor, Sid = Digest, TaskName = TaskName,
        Label = Description, State = active ? AccessState.Active : AccessState.Pending, CreatedAt = When(Created),
        ExpiresAt = active && Until.HasValue ? When(Until.Value) : When(Deadline)
    };
}

internal sealed record LinuxSnapshot(string Instance, string Revision, LinuxJob[]? Jobs, LinuxJob[]? Grants);
internal sealed record RemoteState(LinuxSnapshot? Snapshot, bool Online, string Error, DateTimeOffset? At);

// Each instance polls independently. A slow or unavailable server cannot hold up a local approval.
internal sealed class RemotePeer(Pairing pair)
{
    public Pairing Pair => pair;
    public volatile RemoteState State = new(null, false, "", null);

    async Task<JsonElement> Exchange(object body, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = limit.Token;
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        using var cert = store.Certificates.Find(X509FindType.FindByThumbprint, pair.Thumbprint, false)
            .OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey && c.NotAfter > DateTime.Now)
            ?? throw new AuthenticationException(RemoteText.NoDevice);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(pair.Host, pair.Port, ct);
        using var tls = new SslStream(tcp.GetStream(), false, (_, remote, _, _) =>
            remote is X509Certificate2 leaf && DateTime.Now >= leaf.NotBefore && DateTime.Now < leaf.NotAfter &&
            string.Equals(leaf.GetCertHashString(HashAlgorithmName.SHA256), pair.Pin, StringComparison.OrdinalIgnoreCase));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = pair.Host, ClientCertificates = new X509CertificateCollection { cert },
            LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, ct);
        await tls.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, Protocol.Json) + "\n"), ct);
        using var buffer = new MemoryStream();
        var block = new byte[16384];
        while (true)
        {
            var n = await tls.ReadAsync(block, ct);
            if (n == 0) throw new EndOfStreamException();
            var end = Array.IndexOf(block, (byte)'\n', 0, n);
            buffer.Write(block, 0, end < 0 ? n : end);
            if (buffer.Length > 8 * 1024 * 1024) throw new InvalidDataException();
            if (end >= 0) break;
        }
        buffer.Position = 0;
        using var doc = await JsonDocument.ParseAsync(buffer, cancellationToken: ct);
        var root = doc.RootElement;
        if (!root.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(root.GetProperty("error").GetString());
        return root.GetProperty("result").Clone();
    }

    public async Task Poll(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var old = State.Snapshot;
                var data = await Exchange(new { op = Ops.Snapshot, instance = pair.Instance, revision = old?.Revision }, ct);
                var view = data.Deserialize<LinuxSnapshot>(Protocol.Json) ?? throw new InvalidDataException();
                if (view.Instance != pair.Instance) throw new AuthenticationException();
                if (view.Jobs is null)
                {
                    if (old is null || view.Revision != old.Revision) throw new InvalidDataException();
                    view = old;
                }
                else
                {
                    if (view.Grants is null || view.Jobs.Concat(view.Grants).Any(j => j.Instance != pair.Instance ||
                        !Guid.TryParseExact(j.Id, "N", out _) || j.Argv is not { Length: > 0 } || j.Digest?.Length != 64))
                        throw new InvalidDataException();
                    if (view.Jobs.DistinctBy(j => j.Id).Count() != view.Jobs.Length ||
                        view.Grants.DistinctBy(j => j.Id).Count() != view.Grants.Length) throw new InvalidDataException();
                }
                State = new(view, true, "", DateTimeOffset.Now);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                State = State with { Online = false, Error = e.GetType().Name + " · " + e.Message };
            }
            await Task.Delay(State.Online ? 1000 : 5000, ct);
        }
    }

    public async Task<JsonElement> Act(string op, string id, string? digest = null, int seconds = 0,
        bool automatic = false, int cursor = 0)
    {
        if (!State.Online) throw new IOException(RemoteText.Offline);
        var result = await Exchange(new { op, instance = pair.Instance, id, digest, seconds, automatic, cursor,
            decisionId = Guid.NewGuid().ToString("N") }, CancellationToken.None);
        if (result.GetProperty("id").GetString() != id) throw new InvalidDataException();
        return result;
    }
}

internal sealed class RemoteHub : IDisposable
{
    internal static readonly JsonSerializerOptions DisplayJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };
    const string Prefix = "linux:";
    readonly Dictionary<string, RemotePeer> peers = [];
    readonly CancellationTokenSource stop = new();
    public string? ConfigError { get; private set; }
    public IEnumerable<RemotePeer> Peers => peers.Values;
    public static bool Remote(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);
    public static string Key(string instance, string id) => $"{Prefix}{instance}:{id}";
    public void Start()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SudoMCP", "remotes");
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            try
            {
                var p = JsonSerializer.Deserialize<Pairing>(File.ReadAllText(file), Protocol.Json);
                if (p is null || !Guid.TryParseExact(p.Instance, "N", out _) || p.Pin.Length != 64 ||
                    string.IsNullOrWhiteSpace(p.Name) || p.Port is < 1 or > 65535 ||
                    !peers.TryAdd(p.Instance, new RemotePeer(p))) throw new InvalidDataException();
            }
            catch (Exception e) { ConfigError = $"{Path.GetFileName(file)} · {e.GetType().Name}"; }
        }
        foreach (var p in peers.Values) _ = Task.Run(() => p.Poll(stop.Token));
    }
    public RemotePeer Peer(string key) => peers[key.Split(':')[1]];
    public bool Available(string key) => !Remote(key) || Peer(key).State.Online;
    public Snapshot Merge(Snapshot? local)
    {
        var result = local is null ? new Snapshot() : local with { Grants = [..local.Grants], Jobs = [..local.Jobs] };
        foreach (var peer in peers.Values)
        {
            var state = peer.State;
            if (state.Snapshot is not { Jobs: { } jobs, Grants: { } grants }) continue;
            var name = peer.Pair.Name;
            foreach (var j in jobs)
            {
                result.Jobs.Add(j.ToJob(name));
                if (j.Status == JobState.NeedsApproval && state.Online) result.Grants.Add(j.ToGrant(name, false));
            }
            result.Grants.AddRange(grants.Select(g => g.ToGrant(name, true)));
        }
        return result;
    }
    public async Task<Response> Send(Request r)
    {
        var id = r.Id.Split(':')[2];
        var result = await Peer(r.Id).Act(r.Op, id, r.Label, cursor: r.Cursor);
        if (r.Op == Ops.Output)
        {
            var err = result.GetProperty("error").GetString();
            if (result.GetProperty("truncated").GetBoolean()) err += "\n" + RemoteText.Truncated;
            return new() { Cursor = result.GetProperty("cursor").GetInt32(), Output = result.GetProperty("output").GetString(),
                Job = new() { Result = new() { Error = err ?? "" } } };
        }
        if (result.TryGetProperty("cancelling", out var pending) && pending.GetBoolean()) return new() { Cancel = true };
        return new();
    }
    public async Task Approve(AccessInfo grant, DateTimeOffset? end, bool automatic)
    {
        var secs = end.HasValue ? (int)Math.Ceiling((end.Value - DateTimeOffset.Now).TotalSeconds) : 0;
        if (end.HasValue && secs <= 0) throw new InvalidOperationException(RemoteText.Expired);
        var reply = await Peer(grant.Id).Act(Ops.Approve, grant.Id.Split(':')[2], grant.Sid, secs, automatic);
        if (reply.GetProperty("status").GetString() != "queued") throw new InvalidOperationException(RemoteText.Expired);
    }
    public void Dispose() => stop.Cancel();
}
