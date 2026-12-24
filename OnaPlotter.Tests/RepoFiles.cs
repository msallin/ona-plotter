namespace OnaPlotter.Tests;

/// <summary>The repository's source files, for the tests that hold two of
/// them together. A missing one throws: a broken checkout or a moved file is
/// never a pass.</summary>
internal static class RepoFiles
{
    private static readonly string Root = FindRoot();

    /// <summary>The full path of a file or directory, its parts from the
    /// repository's root on.</summary>
    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    public static string Read(params string[] parts) => File.ReadAllText(PathOf(parts));

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OnaPlotter.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
