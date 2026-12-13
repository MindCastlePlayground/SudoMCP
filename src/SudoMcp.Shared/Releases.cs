using System.Globalization;

namespace SudoMcp.Shared;

/// <summary>The broker and elevation authority stay at the installation root.
/// Only an administrator can publish a numbered, immutable release under it.</summary>
public static class Releases
{
    public const string Base = "0", Folder = "releases", Pointer = "current.txt", Publisher = "publisher.cer";
    public static readonly string Here = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    public static readonly string Root = FindRoot();
    public static readonly string Running = Same(Here, Root) ? Base : Path.GetFileName(Here);
    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static bool MatchesProbe(string[] args) => args.Length == 3 && args[1] == Running && args[2] == Protocol.Product;
    public static bool Valid(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && n > 0 && value == n.ToString(CultureInfo.InvariantCulture);

    static string FindRoot()
    {
        var dir = new DirectoryInfo(Here);
        return dir.Parent?.Name == Folder && Valid(dir.Name) && dir.Parent.Parent is { } root
            ? root.FullName : Here;
    }

    public static string Current
    {
        get
        {
#if !PWMC_TEST_CHANNEL
            if (!Same(Root, AdminNames.Directory)) return Base;
#endif
            var path = Path.Combine(Root, Pointer);
            if (!File.Exists(path)) return Base;
            // Share delete so an atomic release switch never waits on a reader.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var value = reader.ReadToEnd().Trim();
            return Valid(value) ? value : throw new InvalidDataException(Pointer);
        }
    }

    public static string DirectoryFor(string release) => release == Base ? Root
        : Valid(release) ? Path.Combine(Root, Folder, release) : throw new InvalidDataException(Pointer);
    public static string Entry(string release, string file) => Path.Combine(DirectoryFor(release), file);
}
