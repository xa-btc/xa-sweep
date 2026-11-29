namespace XASweep.Core;

public sealed class GitSnapshot
{
    private readonly Dictionary<string, string?> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>?> repositories = new(StringComparer.OrdinalIgnoreCase);

    public string State(string file, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var directory = System.IO.Path.GetDirectoryName(file)!;
        var root = Locate(directory);
        if (root == null) return "Unavailable";
        if (!repositories.TryGetValue(root, out var tracked))
        {
            try
            {
                var result = GitGuard.Run(root, cancellation, "ls-files", "--cached", "-z");
                tracked = result.Code == 0 ? result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { tracked = null; }
            repositories[root] = tracked;
        }
        if (tracked == null) return "Unavailable";
        var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
        return tracked.Contains(relative) ? "Tracked (publication unknown)" : "Untracked";
    }

    private string? Locate(string directory)
    {
        if (directories.TryGetValue(directory, out var known)) return known;
        var visited = new List<string>();
        string? result = null;
        for (string? current = directory; current != null; current = System.IO.Path.GetDirectoryName(current))
        {
            if (directories.TryGetValue(current, out result)) break;
            visited.Add(current);
            var git = System.IO.Path.Combine(current, ".git");
            if (Directory.Exists(git) || File.Exists(git)) { result = current; break; }
        }
        foreach (var visitedDirectory in visited) directories[visitedDirectory] = result;
        return result;
    }
}
