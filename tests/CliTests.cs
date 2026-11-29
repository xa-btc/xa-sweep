using System.IO;
using System.Text.Json;
using Xunit;

namespace XASweep.Tests;

public sealed class CliTests
{
    [Fact]
    public void ReadOnlyScanDiscoveryAndInvalidRequestsReturnCorrectCodes()
    {
        using var f = new Fixture();
        f.Add("project/1. build.py", "print('fixture')");
        var scan = Path.Combine(f.Root, "scan.json");
        var discovery = Path.Combine(f.Root, "discovery.json");
        Assert.Equal(2, XASweep.Cli.Program.Main([]));
        Assert.Equal(2, XASweep.Cli.Program.Main(["--delete", f.Root, scan]));
        Assert.Equal(0, XASweep.Cli.Program.Main(["--scan", f.Root, scan]));
        using var payload = JsonDocument.Parse(File.ReadAllText(scan));
        Assert.Equal(1, payload.RootElement.GetProperty("FileCount").GetInt32());
        Assert.Equal(1, XASweep.Cli.Program.Main(["--scan", f.Root, scan]));
        Assert.Equal(0, XASweep.Cli.Program.Main(["--discover", f.Root, discovery]));
        using var locations = JsonDocument.Parse(File.ReadAllText(discovery));
        Assert.Single(locations.RootElement.EnumerateArray());
        Assert.True(File.Exists(Path.Combine(f.Root, "project/1. build.py")));
    }
}
