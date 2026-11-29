using System.Collections.Concurrent;
using System.Text.Json;

namespace XASweep.Core;

public sealed record SweepProject(string Id, string Name, string? RootPath, string Source, long? DevHubId, bool Archived, string Availability);
public sealed record DevHubProject(long Id, string Name, string? RootPath, bool Archived);

/// <summary>Returns a complete, validated census or throws without publishing partial results.</summary>
public interface IDevHubProjectSource
{
    Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default);
}

public sealed class ProjectCatalogService
{
    private const string Schema = "xa-sweep.project-catalog/v1";
    private const int MaximumCatalogBytes = 8 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private readonly object gate;
    private readonly IDevHubProjectSource source;
    private readonly SemaphoreSlim importGate = new(1, 1);

    public ProjectCatalogService(string appDataDirectory, IDevHubProjectSource? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        CatalogPath = Path.Combine(Path.GetFullPath(appDataDirectory), "projects.json");
        gate = Gates.GetOrAdd(CatalogPath, _ => new object());
        this.source = source ?? new DevHubClient();
    }

    public string CatalogPath { get; }

    public IReadOnlyList<SweepProject> Load()
    {
        lock (gate) return ReadCatalog();
    }

    public IReadOnlyList<SweepProject> GetProjects() => Load();

    public async Task<IReadOnlyList<SweepProject>> ImportDevHubAsync(CancellationToken cancellationToken = default)
    {
        await importGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Validate the existing catalog before contacting DevHub, and again before committing.
            Load();
            var imported = await source.GetProjectsAsync(cancellationToken).ConfigureAwait(false);
            if (imported is null) throw new InvalidDataException("DevHub did not return a complete project list.");
            var ids = new HashSet<long>();
            var incoming = new List<SweepProject>(imported.Count);
            foreach (var project in imported)
            {
                if (project is null || project.Id <= 0 || !ids.Add(project.Id) || string.IsNullOrWhiteSpace(project.Name))
                    throw new InvalidDataException("DevHub returned invalid or duplicate project records. The catalog was preserved.");
                incoming.Add(new($"devhub:{project.Id}", project.Name, project.RootPath, "DevHub", project.Id, project.Archived, GetAvailability(project.RootPath)));
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                using var transaction = OpenWriteTransaction();
                // Keep manually registered folders and prior DevHub IDs absent from this census.
                // No catalog entry or project directory is deleted by an import.
                var merged = ReadCatalog().ToDictionary(project => project.Id, StringComparer.Ordinal);
                foreach (var project in incoming) merged[project.Id] = project;
                var projects = Sort(merged.Values);
                cancellationToken.ThrowIfCancellationRequested();
                WriteCatalog(projects);
                return projects;
            }
        }
        finally { importGate.Release(); }
    }

    public SweepProject AddManual(string name, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Choose an absolute project folder path.", nameof(path));
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        lock (gate)
        {
            using var transaction = OpenWriteTransaction();
            var projects = ReadCatalog().ToList();
            var existing = projects.FirstOrDefault(project => SamePath(project.RootPath, normalized));
            if (existing is not null) return existing;
            var project = new SweepProject($"manual:{Guid.NewGuid():N}", name.Trim(), normalized, "Manual", null, false, GetAvailability(normalized));
            projects.Add(project);
            WriteCatalog(Sort(projects));
            return project;
        }
    }

    private SweepProject[] ReadCatalog()
    {
        if (!File.Exists(CatalogPath)) return [];
        try
        {
            using var stream = new FileStream(CatalogPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumCatalogBytes) throw new InvalidDataException("Invalid project catalog size.");
            using var json = JsonDocument.Parse(stream);
            JsonSafety.RejectDuplicateProperties(json.RootElement);
            var document = json.RootElement.Deserialize<CatalogDocument>(JsonOptions);
            if (document?.Schema != Schema || document.Projects is null) throw new InvalidDataException("Unsupported project catalog schema.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var project in document.Projects)
            {
                if (project is null || string.IsNullOrWhiteSpace(project.Id) || string.IsNullOrWhiteSpace(project.Name) || !ids.Add(project.Id))
                    throw new InvalidDataException("Invalid or duplicate project catalog entries.");
                if (project.Source == "DevHub")
                {
                    if (project.DevHubId is not > 0 || project.Id != $"devhub:{project.DevHubId}") throw new InvalidDataException("Invalid DevHub project identity.");
                }
                else if (project.Source == "Manual")
                {
                    if (project.DevHubId is not null || !project.Id.StartsWith("manual:", StringComparison.Ordinal) || !Guid.TryParseExact(project.Id[7..], "N", out _))
                        throw new InvalidDataException("Invalid manual project identity.");
                }
                else throw new InvalidDataException("Unknown project catalog source.");
            }
            return Sort(document.Projects.Select(project => project with { Availability = GetAvailability(project.RootPath) }));
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The saved project catalog is invalid JSON. It has been preserved; repair or restore projects.json before importing.");
        }
    }

    private void WriteCatalog(SweepProject[] projects)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new CatalogDocument(Schema, projects), JsonOptions);
        if (bytes.Length > MaximumCatalogBytes) throw new InvalidDataException("The project catalog exceeds its supported size. The prior catalog was preserved.");
        RejectLinkedPath(CatalogPath);
        var temporary = CatalogPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        // Retain any unfinished transaction file for recovery; never delete it.
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        RejectLinkedPath(CatalogPath);
        File.Move(temporary, CatalogPath, overwrite: true);
    }

    private FileStream OpenWriteTransaction()
    {
        // Keep this zero-byte lock file in place after closing its handle: deleting it
        // would allow two processes to acquire different files for the same catalog.
        RejectLinkedPath(CatalogPath);
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        RejectLinkedPath(CatalogPath);
        var lockPath = CatalogPath + ".lock";
        RejectLinkedPath(lockPath);
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("The project catalog is busy in another XA Sweep window. Retry after that operation finishes; your saved catalog was preserved.", ex);
        }
    }

    private static void RejectLinkedPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & PathSafety.ExcludedAttributes) != 0)
                    throw new IOException("Project catalog files must use a local directory without links, junctions, or cloud placeholders.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static SweepProject[] Sort(IEnumerable<SweepProject> projects) => projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase).ThenBy(project => project.Id, StringComparer.Ordinal).ToArray();

    private static bool SamePath(string? first, string second)
    {
        if (string.IsNullOrWhiteSpace(first) || !Path.IsPathFullyQualified(first)) return false;
        try { return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)), second, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static string GetAvailability(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Unconfigured";
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return "InvalidPath";
            _ = Path.GetFullPath(path);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network) return "UnsupportedPath";
            return Directory.Exists(path) ? "Available" : "Missing";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "InvalidPath"; }
    }

    private sealed record CatalogDocument(string Schema, SweepProject[] Projects);
}
