using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SudoMcp.Shared;

namespace SudoMcp.Host;

internal sealed record SignedUpdate(string Sequence, byte[] Archive, byte[] Signature)
{
    const int MaxBytes = 64 * 1024 * 1024;
    const string Inbox = "updates", Zip = "update.zip", Sig = "update.sig", Seq = "update.seq";
    static readonly string[] Programs = ["SudoMcp.Host", "SudoMcp.Agent", "SudoMcp.Admin", "SudoMcp.Tray"];
    static readonly string[] Extensions = ["exe", "dll", "deps.json", "runtimeconfig.json"];

    // Read a bounded snapshot while impersonating the submitting user. Nothing
    // in the writable inbox is consulted again, including the publisher identity.
    public static SignedUpdate Read(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id)
            throw new InvalidDataException();
        var inbox = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Protocol.Product, Inbox, id);
        byte[] ReadFile(string file, int limit)
        {
            var path = Path.Combine(inbox, file);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            using var stream = File.OpenRead(path);
            if (stream.Length <= 0 || stream.Length > limit) throw new InvalidDataException();
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        return new(Encoding.ASCII.GetString(ReadFile(Seq, 19)), ReadFile(Zip, MaxBytes), ReadFile(Sig, 1024));
    }

    public async Task<string> PublishAsync()
    {
        if (!Releases.Valid(Sequence)) throw new InvalidDataException(Seq);
        var root = Releases.Root;
        using var cert = new X509Certificate2(Path.Combine(root, Releases.Publisher));
        using var key = cert.GetRSAPublicKey() ?? throw new CryptographicException();
        var hash = Convert.ToHexString(SHA256.HashData(Archive));
        var message = Encoding.ASCII.GetBytes($"SudoMCP/v1\n{Sequence}\n{hash}\n");
        if (key.KeySize < 2048 || !key.VerifyData(message, Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException();

        var releases = new DirectoryInfo(Path.Combine(root, Releases.Folder));
        var create = !releases.Exists;
        if (create) releases.Create();
        InstalledFiles.CheckPath(releases, create);
        using var exclusive = new FileStream(Path.Combine(releases.FullName, "publish.lock"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (long.Parse(Sequence) <= long.Parse(Releases.Current)) throw new InvalidOperationException(Seq);
        var destination = Releases.DirectoryFor(Sequence);
        if (Directory.Exists(destination)) throw new IOException(Seq);
        var temporary = Path.Combine(releases.FullName, Guid.NewGuid().ToString("N"));
        var marker = temporary + ".txt";
        Directory.CreateDirectory(temporary);
        var owned = temporary;
        try
        {
            Extract(temporary);
            InstalledFiles.CheckDirectory(new DirectoryInfo(temporary), created: true);
            Directory.Move(temporary, destination);
            owned = destination;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            foreach (var program in new[] { AdminNames.Host, "SudoMcp.Agent.exe", AdminNames.Tray })
            {
                var start = new ProcessStartInfo(Path.Combine(destination, program))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = destination,
                    ArgumentList = { AdminNames.Probe, Sequence, Protocol.Product }
                };
                using var process = Process.Start(start) ?? throw new IOException(program);
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { process.Kill(true); throw; }
                if (process.ExitCode != 0) throw new InvalidDataException(program);
            }
            File.WriteAllText(marker, Sequence, Encoding.ASCII);
            InstalledFiles.CheckPath(new FileInfo(marker), created: true);
            File.Move(marker, Path.Combine(root, Releases.Pointer), true);
            owned = null;
            return Sequence;
        }
        finally
        {
            if (owned is not null) Directory.Delete(owned, true);
            File.Delete(marker);
        }
    }

    void Extract(string target)
    {
        var required = Programs.SelectMany(name => Extensions.Select(ext => $"{name}.{ext}"))
            .Concat(["SudoMcp.Shared.dll", "SudoMcp.Execution.dll"]).ToHashSet(StringComparer.Ordinal);
        var allowed = required.Concat(Programs.Concat(["SudoMcp.Shared", "SudoMcp.Execution"])
            .Select(name => name + ".pdb")).Append("chime.wav").ToHashSet(StringComparer.Ordinal);
        using var zip = new ZipArchive(new MemoryStream(Archive), ZipArchiveMode.Read);
        long remaining = MaxBytes;
        foreach (var entry in zip.Entries)
        {
            if (!allowed.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > remaining)
                throw new InvalidDataException(Zip);
            remaining -= entry.Length;
            required.Remove(entry.FullName);
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(target, entry.FullName), FileMode.CreateNew, FileAccess.Write);
            var bytes = new byte[entry.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException(Zip);
            output.Write(bytes);
        }
        if (required.Count != 0) throw new InvalidDataException(Zip);
    }
}
