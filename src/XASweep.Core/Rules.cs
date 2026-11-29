namespace XASweep.Core;

public static class Rules
{
    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".md", ".markdown", ".txt", ".rst", ".pdf", ".doc", ".docx", ".rtf", ".odt", ".html", ".htm", ".csv", ".tsv", ".xlsx", ".xls", ".pptx", ".json", ".jsonl", ".yaml", ".yml", ".toml", ".ini", ".config", ".db", ".sqlite", ".sqlite3", ".db-wal", ".db-shm", ".sqlite-wal", ".sqlite-shm", ".sqlite3-wal", ".sqlite3-shm", ".pem", ".key", ".pfx", ".p12", ".keystore", ".jks", ".env" };

    public static string[] Parts(string path) => path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    public static bool IsDocumentation(string path)
    {
        var parts = Parts(path);
        return ProtectedExtensions.Contains(System.IO.Path.GetExtension(path)) || parts.Any(p => p.Equals("docs", StringComparison.OrdinalIgnoreCase) || p.Equals("!To Do", StringComparison.OrdinalIgnoreCase) || p.Equals("notes", StringComparison.OrdinalIgnoreCase) || p.Equals("research", StringComparison.OrdinalIgnoreCase)) || System.IO.Path.GetFileName(path).StartsWith(".env", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRecovery(string path) => Parts(path).Any(p => p.Equals("xapr", StringComparison.OrdinalIgnoreCase) || p.Equals("protection", StringComparison.OrdinalIgnoreCase) || p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals(".sweep", StringComparison.OrdinalIgnoreCase));

    public static string Category(string path)
    {
        var parts = Parts(path).Select(p => p.ToLowerInvariant()).ToArray();
        if (IsRecovery(path)) return "Protected configuration";
        if (IsDocumentation(path)) return "Documents / data";
        if (parts.Any(p => p.Contains("backup") || p.Contains("rollback") || p == "previous releases")) return "Backups";
        if (parts.Any(p => p.Contains("github_release.previous-") || p.StartsWith(".github_release.staging-") || p == "prep")) return "Release leftovers";
        if (parts.Any(p => p is "bin" or "obj" or "build" or "dist" or "artifacts" or "__pycache__" or ".pytest_cache")) return "Generated";
        if (parts.Any(p => p is "node_modules" or ".venv" or "venv" or "packages")) return "Dependencies";
        if (System.IO.Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)) return "Archives";
        return "Source / other";
    }

    public static bool IsRoutineCache(string path) => Parts(path).Any(p => p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) && System.IO.Path.GetExtension(path).Equals(".pyc", StringComparison.OrdinalIgnoreCase);

    public static bool DuplicateAllowed(string path) => !IsDocumentation(path) && !IsRecovery(path) && Category(path) is "Backups" or "Release leftovers" or "Generated" or "Archives";

    public static bool IsManagedRecovery(string path) => IsManagedRecovery(path, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));

    internal static bool IsManagedRecovery(string path, IDictionary<string, bool> directoryCache, CancellationToken cancellation = default)
    {
        var parts = Parts(path);
        for (var i = 0; i + 1 < parts.Length; i++)
            if (parts[i].Equals("backups", StringComparison.OrdinalIgnoreCase) && (parts[i + 1].Equals("objects", StringComparison.OrdinalIgnoreCase) || parts[i + 1].Equals("snapshots", StringComparison.OrdinalIgnoreCase))) return true;
        var visited = new List<string>();
        var managed = false;
        for (var parent = System.IO.Path.GetDirectoryName(path); parent != null; parent = System.IO.Path.GetDirectoryName(parent))
        {
            cancellation.ThrowIfCancellationRequested();
            if (directoryCache.TryGetValue(parent, out managed)) break;
            visited.Add(parent);
            if (new[] { "backup-manifest.json", "backup_manifest.json", "snapshot-manifest.json", "release-receipt.json" }.Any(name => File.Exists(System.IO.Path.Combine(parent, name)))) { managed = true; break; }
        }
        foreach (var directory in visited) directoryCache[directory] = managed;
        return managed;
    }
}
