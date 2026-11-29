using System.Diagnostics;
using System.Text;

namespace XASweep.Core;

public static class GitGuard
{
    private static readonly SemaphoreSlim Observations = new(2, 2);
    public static (int Code, string Output) Run(string directory, params string[] arguments) => Run(directory, CancellationToken.None, arguments);

    public static (int Code, string Output) Run(string directory, CancellationToken cancellation, params string[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        if (arguments.Length == 0 || arguments[0] is not ("rev-parse" or "ls-files" or "check-ignore"))
            throw new NotSupportedException("Git inspection permits only read-only repository queries.");
        if (!Observations.Wait(0)) throw new IOException("A previous Git inspection is still running; Git state is unavailable for this observation.");
        Process? process = null;
        var transferred = false;
        try
        {
            process = new Process { StartInfo = CreateStartInfo(directory, arguments) };
            process.Start();
            var output = DrainBoundedAsync(process.StandardOutput, 16 * 1024 * 1024);
            var error = DrainBoundedAsync(process.StandardError, 64 * 1024);
            var completion = Task.WhenAll(process.WaitForExitAsync(), output, error);
            try { completion.WaitAsync(TimeSpan.FromSeconds(10), cancellation).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Keep draining bounded buffers until this owned child exits naturally. Never kill it,
                // close its pipes early, or launch a replacement while both observation slots are busy.
                transferred = true;
                _ = ReleaseAfterExit(process, completion);
                if (ex is OperationCanceledException) throw;
                throw new IOException("Git inspection timed out; observation stopped without terminating the child. Git state is unavailable.", ex);
            }
            if (output.Result.Truncated || error.Result.Truncated) throw new IOException("Git output exceeded its bounded inspection limit; Git state is unavailable.");
            return (process.ExitCode, output.Result.Text);
        }
        finally
        {
            if (!transferred) { process?.Dispose(); Observations.Release(); }
        }
    }

    private static async Task ReleaseAfterExit(Process process, Task completion)
    {
        try { await completion.ConfigureAwait(false); }
        catch (Exception) { /* Observed background pipe/process failure; never affect another process. */ }
        finally { process.Dispose(); Observations.Release(); }
    }

    internal static ProcessStartInfo CreateStartInfo(string directory, IReadOnlyList<string> arguments)
    {
        var executable = FindGit();
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var argument in new[] { "--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null") }) start.ArgumentList.Add(argument);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static string FindGit()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            if (new DriveInfo(Path.GetPathRoot(directory)!).DriveType == DriveType.Network) continue;
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new IOException("An installed Git executable is unavailable.");
    }

    internal static async Task<(string Text, bool Truncated)> DrainBoundedAsync(TextReader reader, int maximum)
    {
        var text = new StringBuilder(Math.Min(maximum, 8192));
        var buffer = new char[8192];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            var retained = Math.Min(count, maximum - text.Length);
            text.Append(buffer, 0, retained);
            truncated |= retained < count;
        }
        return (text.ToString(), truncated);
    }

    public static string State(string file)
    {
        try
        {
            var directory = Path.GetDirectoryName(file)!;
            var repo = Run(directory, "rev-parse", "--show-toplevel");
            if (repo.Code != 0) return "Unavailable";
            var root = repo.Output.Trim();
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var tracked = Run(root, "ls-files", "--cached", "-z", "--", ":(literal)" + relative);
            if (tracked.Code != 0) return "Unavailable";
            if (tracked.Output.Length > 0) return "Tracked (publication unknown)";
            var ignored = Run(root, "check-ignore", "--no-index", "--quiet", "--", relative);
            return ignored.Code == 0 ? "Ignored" : ignored.Code == 1 ? "Untracked" : "Unavailable";
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return "Unavailable"; }
    }
}
