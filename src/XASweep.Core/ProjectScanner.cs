using System.Security.Cryptography;
using System.Text.Json;

namespace XASweep.Core;

public sealed class ProjectScanner
{
    public static readonly HashSet<string> ExcludedTrees = new(StringComparer.OrdinalIgnoreCase) { ".git", ".sweep", "$RECYCLE.BIN", "System Volume Information" };

    public ScanReport Scan(string selectedRoot, ScanOptions? options = null, IProgress<ScanProgress>? progress = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var root = PathSafety.Root(selectedRoot);
        options ??= new();
        if (options.MaxFiles is < 1 or > 2000000 || options.MaxDirectories is < 1 or > 500000 || options.MaxWarnings is < 1 or > 1000 || options.MaxHashBytes < 1 || options.MinimumAgeDays is < 7 or > 36500 || options.MaxScriptFiles is < 0 or > 10000 || options.MaxScriptBytes < 0 || options.MaxScriptFindings is < 0 or > 50000 || options.MaxArchives is < 0 or > 1000)
            throw new ArgumentException("Invalid bounded project scan limits.");
        var started = DateTime.UtcNow;
        var files = new List<FileEntry>();
        var warnings = new List<string>();
        var scriptFindings = new List<ScriptFinding>();
        var complete = true;
        long bytes = 0, hashBytes = 0, scriptBytes = 0, suppressedWarnings = 0;
        var scriptCount = 0;
        var examinedFiles = 0;
        var examinedDirectories = 1;
        var examinedEntries = 0;
        var hashBudgetReported = false;
        var scriptBudgetReported = false;
        void Warn(string message)
        {
            complete = false;
            if (warnings.Count < options.MaxWarnings - 1) warnings.Add(message.Length <= 1000 ? message : message[..1000]);
            else suppressedWarnings++;
        }
        var pending = new Stack<string>();
        pending.Push(root);
        progress?.Report(new(0, 0, "Inventory", root));
        while (pending.TryPop(out var directory))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                PathSafety.NoLinks(directory);
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++examinedEntries > options.MaxFiles + options.MaxDirectories) { Warn("Entry inventory limit reached; choose a narrower project folder."); pending.Clear(); break; }
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        var isDirectory = (attributes & FileAttributes.Directory) != 0;
                        if (isDirectory ? ++examinedDirectories > options.MaxDirectories : ++examinedFiles > options.MaxFiles)
                        { Warn(isDirectory ? "Directory inventory limit reached; folder totals are partial." : "File inventory limit reached; file totals are partial."); pending.Clear(); break; }
                        if ((attributes & PathSafety.ExcludedAttributes) != 0) { Warn("Excluded link / offline / cloud placeholder: " + path); continue; }
                        if (isDirectory)
                        {
                            if (!ExcludedTrees.Contains(Path.GetFileName(path))) pending.Push(path);
                            continue;
                        }
                        var info = new FileInfo(path);
                        var relative = Path.GetRelativePath(root, path);
                        var length = info.Length;
                        if (length < 0 || length > long.MaxValue - bytes) { Warn("File size exceeds supported aggregate bounds: " + relative); continue; }
                        var file = new FileEntry(path, relative, length, info.LastWriteTimeUtc, Rules.Category(relative), "Not checked");
                        files.Add(file);
                        bytes += length;
                        if (files.Count % 250 == 0) progress?.Report(new(files.Count, bytes, "Inventory", relative));
                        if (!info.Extension.Equals(".py", StringComparison.OrdinalIgnoreCase) || IsVendorOrHistory(relative)) continue;
                        if (length > 2_000_000 || scriptCount >= options.MaxScriptFiles || length > options.MaxScriptBytes - scriptBytes || scriptFindings.Count >= options.MaxScriptFindings)
                        {
                            if (!scriptBudgetReported) { Warn("Script inspection budget reached; some Python evidence was not inspected."); scriptBudgetReported = true; }
                            continue;
                        }
                        using var scriptStream = OpenStable(file);
                        scriptCount++; scriptBytes += length;
                        using var reader = new StreamReader(scriptStream);
                        var text = reader.ReadToEnd();
                        cancellation.ThrowIfCancellationRequested();
                        var remaining = options.MaxScriptFindings - scriptFindings.Count;
                        var signals = ScriptAudit.Analyze(relative, text, remaining + 1, cancellation);
                        scriptFindings.AddRange(signals.Take(remaining));
                        if (signals.Count > remaining && !scriptBudgetReported) { Warn("Script finding limit reached; further signals were not retained."); scriptBudgetReported = true; }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Warn(path + ": " + error.Message); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Warn(directory + ": " + error.Message); }
        }

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var survivors = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in files.Where(file => file.Bytes > 0 && !Rules.IsDocumentation(file.RelativePath) && !Rules.IsRecovery(file.RelativePath)).GroupBy(file => file.Bytes).Where(group => group.Count() > 1 && group.Any(file => Rules.DuplicateAllowed(file.RelativePath))))
        {
            cancellation.ThrowIfCancellationRequested();
            var sameBytes = new Dictionary<string, List<FileEntry>>(StringComparer.Ordinal);
            foreach (var file in group)
            {
                cancellation.ThrowIfCancellationRequested();
                if (file.Bytes > options.MaxHashBytes - hashBytes)
                {
                    if (!hashBudgetReported) { Warn("Hash budget reached; some duplicate evidence was not inspected."); hashBudgetReported = true; }
                    break;
                }
                try
                {
                    progress?.Report(new(files.Count, bytes, "Hashing", file.RelativePath));
                    using var stream = OpenStable(file);
                    hashBytes += file.Bytes;
                    var hash = HashStream(stream, cancellation);
                    if (File.GetLastWriteTimeUtc(file.Path) != file.LastWriteUtc) throw new IOException("File metadata changed during hashing.");
                    hashes[file.Path] = hash;
                    if (!sameBytes.TryGetValue(hash, out var list)) sameBytes[hash] = list = [];
                    list.Add(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Warn("Hash skipped: " + file.RelativePath + ": " + error.Message); }
            }
            foreach (var duplicates in sameBytes.Values.Where(group => group.Count > 1))
            {
                var keeper = duplicates.OrderBy(file => Rules.DuplicateAllowed(file.RelativePath) ? 1 : 0).ThenBy(file => file.RelativePath.Length).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).First();
                foreach (var duplicate in duplicates.Where(file => file.Path != keeper.Path)) survivors[duplicate.Path] = keeper;
            }
        }

        var findings = new List<Finding>();
        var gitSnapshot = new GitSnapshot();
        var managedDirectories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < files.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var file = files[index];
            var history = IsHistory(file.RelativePath);
            var routine = Rules.IsRoutineCache(file.RelativePath) && !Rules.IsRecovery(file.RelativePath) && !Rules.IsDocumentation(file.RelativePath);
            survivors.TryGetValue(file.Path, out var survivor);
            if (!history && survivor == null && !routine && file.Category != "Generated" && file.Category != "Archives" && file.Bytes < 100 * 1024 * 1024) continue;
            var git = survivor != null || routine || file.Category == "Archives" ? gitSnapshot.State(file.Path, cancellation) : "Not checked";
            hashes.TryGetValue(file.Path, out var hash);
            files[index] = file with { Git = git, Hash = hash };
            var managed = Rules.IsManagedRecovery(file.Path, managedDirectories, cancellation);
            var kind = survivor != null ? "Exact duplicate" : routine ? "Python bytecode cache" : history ? "Retained history" : file.Category;
            var reason = survivor != null ? "SHA-256 matched during this scan: " + survivor.RelativePath + ". Read-only evidence; this does not authorize removal." : routine ? "Python bytecode cache location. Ownership and regeneration have not been verified; read-only review." : history ? "May contain unique history. Folder age is not evidence of redundancy; read-only review." : "Read-only review; generated names and archive presence do not prove safe removal.";
            if (Rules.IsDocumentation(file.RelativePath) || Rules.IsRecovery(file.RelativePath)) reason = "Protected documents, data or recovery inputs. Preserved even when another copy exists.";
            else if (managed) reason = "Manifest-based recovery set. Individual-file changes would invalidate its restore contract; preserved for read-only review.";
            findings.Add(new(file.Path, file.Bytes, kind, reason, false, survivor?.Path, hash, file.LastWriteUtc));
        }
        var archiveGroups = new Dictionary<string, List<FileEntry>>();
        var archiveCount = 0;
        foreach (var archive in files.Where(file => file.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !Rules.IsRecovery(file.Path) && !Rules.IsDocumentation(file.Path)))
        {
            cancellation.ThrowIfCancellationRequested();
            if (archiveCount++ >= options.MaxArchives) { Warn("ZIP inspection budget reached; remaining archive metadata was not inspected."); break; }
            try
            {
                using (OpenStable(archive)) { }
                var key = ArchiveInspector.InventoryFingerprint(archive.Path, cancellation);
                var after = new FileInfo(archive.Path);
                if (after.Length != archive.Bytes || after.LastWriteTimeUtc != archive.LastWriteUtc) throw new IOException("Archive changed during metadata inspection.");
                if (!archiveGroups.TryGetValue(key, out var list)) archiveGroups[key] = list = [];
                list.Add(archive);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { Warn("ZIP review skipped: " + archive.RelativePath + ": " + error.Message); }
        }
        var findingIndexes = findings.Select((finding, index) => (finding.Path, index)).ToDictionary(value => value.Path, value => value.index, StringComparer.OrdinalIgnoreCase);
        foreach (var group in archiveGroups.Values.Where(group => group.Count > 1))
        {
            cancellation.ThrowIfCancellationRequested();
            var keeper = group.OrderBy(file => file.RelativePath.Length).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).First();
            foreach (var archive in group.Where(file => file != keeper))
            {
                var existing = findingIndexes.TryGetValue(archive.Path, out var index);
                if (existing && findings[index].Kind == "Exact duplicate") continue;
                var reason = "Entry names, sizes and CRC values match " + keeper.RelativePath + ". This is metadata evidence only; payload bytes and release provenance are not verified. Read-only review.";
                if (Rules.IsManagedRecovery(archive.Path, managedDirectories, cancellation)) reason += " This archive belongs to a managed recovery set and must remain intact.";
                var finding = new Finding(archive.Path, archive.Bytes, "Matching ZIP inventory", reason, false, keeper.Path, null, archive.LastWriteUtc);
                if (existing) findings[index] = finding; else { findingIndexes[archive.Path] = findings.Count; findings.Add(finding); }
            }
        }
        cancellation.ThrowIfCancellationRequested();
        if (suppressedWarnings > 0) warnings.Add($"{suppressedWarnings:N0} additional scan warnings were suppressed; this analysis is partial.");
        var folders = files.GroupBy(file => Rules.Parts(file.RelativePath).Length > 1 ? Rules.Parts(file.RelativePath)[0] : "(root files)", StringComparer.OrdinalIgnoreCase).Select(group => new FolderUsage(group.Key, group.Sum(file => file.Bytes), group.Count())).OrderByDescending(folder => folder.Bytes).ToList();
        return new(root, started, DateTime.UtcNow, bytes, files.Count, complete, warnings, files, findings.OrderByDescending(finding => finding.Bytes).ToList(), scriptFindings, folders);
    }

    private static FileStream OpenStable(FileEntry file)
    {
        var stream = PathSafety.OpenRead(file.Path);
        try
        {
            if (stream.Length != file.Bytes || File.GetLastWriteTimeUtc(file.Path) != file.LastWriteUtc) throw new IOException("File changed since inventory; evidence was not accepted.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public static string Hash(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var stream = PathSafety.OpenRead(path);
        return HashStream(stream, cancellation);
    }

    public static string HashStream(Stream stream, CancellationToken cancellation = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = stream.Read(buffer);
            if (read == 0) break;
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static bool IsHistory(string path) => Rules.Parts(path).Any(part => part.Contains("backup", StringComparison.OrdinalIgnoreCase) || part.Contains("rollback", StringComparison.OrdinalIgnoreCase) || part.StartsWith("github_release.previous-", StringComparison.OrdinalIgnoreCase) || part.StartsWith(".github_release.staging-", StringComparison.OrdinalIgnoreCase) || System.Text.RegularExpressions.Regex.IsMatch(part, @"^(20\d{2}[-_.](0?[1-9]|1[0-2])|January|February|March|April|May|June|July|August|September|October|November|December)(\b|[-_. ])", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    public static bool IsVendorOrHistory(string path) => IsHistory(path) || Rules.Parts(path).Any(part => new[] { "node_modules", ".venv", "venv", "site-packages", "bin", "obj", "build", "release" }.Contains(part, StringComparer.OrdinalIgnoreCase));

    public static void SaveReport(ScanReport report, string destination)
    {
        PathSafety.NoLinks(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        if (File.Exists(destination)) throw new IOException("Choose a new report filename; existing files are never overwritten.");
        using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
    }
}
