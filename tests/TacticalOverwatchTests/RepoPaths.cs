namespace TacticalOverwatchTests;

/// <summary>
/// Resolves repository-relative paths deterministically from the test binary output folder
/// so tests run identically on any machine without hardcoded Steam installation paths.
/// </summary>
internal static class RepoPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();
    public static string ModRoot => Path.Combine(RepoRoot, "mod");
    public static string DistRoot => Path.Combine(RepoRoot, "dist");
    public static string StagedModRoot => Path.Combine(DistRoot, "CivBE Tactical Overwatch (v 4)");
    public static string ModInfoPath => Path.Combine(StagedModRoot, "CivBE Tactical Overwatch (v 4).modinfo");
    public static string ReleaseZipPath => Path.Combine(DistRoot, "CivBE-Tactical-Overwatch-v1.2.0.zip");

    public static string ModFile(params string[] segments) =>
        Path.Combine([ModRoot, .. segments]);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "mod")) &&
                Directory.Exists(Path.Combine(dir.FullName, "tests")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing 'mod' and 'tests' directories.");
    }
}
