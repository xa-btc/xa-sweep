using XASweep.Core;
using System.IO;

namespace XASweep.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3 || args[0] is not ("--scan" or "--discover"))
            {
                Console.Error.WriteLine("Read-only usage: --scan <project> <new-report.json> | --discover <workspace> <new-report.json>");
                return 2;
            }
            if (args[0] == "--discover")
            {
                var locations = ProjectDiscovery.Discover(args[1]);
                PathSafety.NoLinks(Path.GetDirectoryName(Path.GetFullPath(args[2]))!);
                using var stream = new FileStream(args[2], FileMode.CreateNew);
                System.Text.Json.JsonSerializer.Serialize(stream, locations, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                Console.WriteLine($"PROJECTS={locations.Count}");
            }
            else
            {
                var report = new ProjectScanner().Scan(args[1], progress: new Progress<ScanProgress>(p => { if (p.Stage == "Inventory" && p.Files % 10000 == 0) Console.Error.WriteLine($"FILES={p.Files} BYTES={p.Bytes}"); }));
                ProjectScanner.SaveReport(report, args[2]);
                Console.WriteLine($"FILES={report.FileCount} BYTES={report.TotalBytes} FINDINGS={report.Findings.Count} REVIEW_BYTES={report.ReviewBytes} READ_ONLY=true ELIGIBLE_BYTES={report.EligibleBytes} SCRIPT_SIGNALS={report.ScriptFindings.Count} WARNINGS={report.Warnings.Count} COMPLETE={report.Complete}");
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
