namespace XASweep.Core;

public static class ProjectDiscovery
{
    public static List<ProjectLocation> Discover(string selectedRoot, CancellationToken cancellation = default)
    {
        var root = PathSafety.Root(selectedRoot);
        var result = new List<ProjectLocation>();
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));
        var visited = 0;
        var entries = 0;
        var queued = 1;
        while (pending.TryPop(out var item))
        {
            cancellation.ThrowIfCancellationRequested();
            if (++visited > 30000) throw new IOException("Discovery directory limit reached. Choose a narrower workspace.");
            try
            {
                PathSafety.NoLinks(item.Path);
                var markers = new List<string>();
                foreach (var file in Directory.EnumerateFiles(item.Path))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++entries > 2000000) throw new InvalidDataException("Discovery entry limit reached. Choose a narrower workspace.");
                    var n = System.IO.Path.GetFileName(file);
                    if ((File.GetAttributes(file) & PathSafety.ExcludedAttributes) != 0) continue;
                    if (markers.Count < 32 && (n.Equals("1. build.py", StringComparison.OrdinalIgnoreCase) || n.Equals("1.build.py", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || n.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) || n.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) || n.Equals("package.json", StringComparison.OrdinalIgnoreCase))) markers.Add(n);
                }
                if (markers.Count > 0) { result.Add(new(item.Path, string.Join(", ", markers))); continue; }
                if (item.Depth >= 8) continue;
                foreach (var directory in Directory.EnumerateDirectories(item.Path))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++entries > 2000000) throw new InvalidDataException("Discovery entry limit reached. Choose a narrower workspace.");
                    var name = System.IO.Path.GetFileName(directory);
                    if (ProjectScanner.ExcludedTrees.Contains(name) || Rules.IsRecovery(name) || ProjectScanner.IsHistory(name) || new[] { "bin", "obj", "build", "node_modules", ".venv", "venv", "release", "TestResults", "target" }.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    if ((File.GetAttributes(directory) & PathSafety.ExcludedAttributes) == 0)
                    {
                        if (++queued > 30000) throw new InvalidDataException("Discovery directory limit reached. Choose a narrower workspace.");
                        pending.Push((directory, item.Depth + 1));
                    }
                }
            }
            catch (UnauthorizedAccessException) { /* Discovery is navigation only; selected scans report access gaps. */ }
        }
        return result.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
