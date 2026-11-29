using System.IO;
using System.Text.Json;

namespace XASweep.App;

/// <summary>Explicit, local release verification. Never changes desktop DPI or the saved user catalog.</summary>
public sealed record SmokeProfile(string Mode, string TargetPath, string OutputPath, string DataDirectory,
    double Width = 1366, double Height = 768, double Scale = 1, string? Search = null,
    bool Flat = false, string? NavigatePath = null, bool ScrollBottom = false, bool OpenCatalog = false, int? ProjectTab = null)
{
    public static SmokeProfile Read(string path)
    {
        var profile = JsonSerializer.Deserialize<SmokeProfile>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new IOException("Missing smoke profile.");
        if (profile.Mode is not ("overview" or "projects" or "project-space" or "storage" or "apps" or "processes" or "desktop")) throw new IOException("Unsupported smoke page.");
        if (!double.IsFinite(profile.Width) || !double.IsFinite(profile.Height) || !double.IsFinite(profile.Scale) || profile.Scale < 1 || profile.Scale > 2 || profile.Width / profile.Scale < 900 || profile.Height / profile.Scale < 500 || profile.Width > 4096 || profile.Height > 4096) throw new IOException("Smoke size or scale is outside the supported range.");
        if (profile.ProjectTab is < 0 or > 3) throw new IOException("Unsupported project verification tab.");
        if (!Path.IsPathFullyQualified(profile.OutputPath) || !Path.IsPathFullyQualified(profile.DataDirectory) || File.Exists(profile.OutputPath) || File.Exists(profile.OutputPath + ".json")) throw new IOException("Use new absolute smoke output paths and an isolated application data directory.");
        return profile;
    }
}
