using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using XASweep.Control;
using Xunit;

namespace XASweep.Control.Tests;

public sealed class ControlHostTests
{
    [Fact]
    public async Task EveryRouteIncludingHealthRequiresPerRunBearer()
    {
        await using var fixture = await Fixture.StartAsync();
        foreach (var path in new[] { "/health", "/state", "/projects", "/scan?operationId=scan-1", "/scan/findings?operationId=scan-1", "/storage/drives", "/storage/scan?operationId=storage-1", "/storage/children?operationId=storage-1" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        foreach (var path in new[] { "/scan", "/scan/cancel", "/projects/import-devhub", "/projects/manual", "/projects/abc/select", "/report/export", "/cleanup/review-open", "/app/show", "/app/shutdown", "/storage/scan", "/storage/cancel", "/app/page", "/desktop/refresh" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = Json("{}") };
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        fixture.Authorize();
        using var health = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var document = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.Equal(fixture.Host.Identity.InstanceId, document.RootElement.GetProperty("instanceId").GetString());
        Assert.Empty(fixture.Controller.Calls);
        fixture.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
        using var invalid = await fixture.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
    }

    [Fact]
    public async Task AmbientKestrelConfigurationCannotAddNetworkListeners()
    {
        const string variable = "Kestrel__Endpoints__External__Url";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "http://0.0.0.0:0");
            await using var fixture = await Fixture.StartAsync();
            var origin = new Uri(fixture.Host.Identity.Origin);
            Assert.Equal("127.0.0.1", origin.Host);
            fixture.Authorize();
            using var response = await fixture.Client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Theory]
    [InlineData("ASPNETCORE_CONTENTROOT")]
    [InlineData("DOTNET_CONTENTROOT")]
    public async Task MissingAmbientContentRootCannotDisableControlStartup(string variable)
    {
        var previous = Environment.GetEnvironmentVariable(variable);
        var missing = Path.Combine(Path.GetTempPath(), "XASweep-absent-content-root-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(missing));
        try
        {
            Environment.SetEnvironmentVariable(variable, missing);
            await using var fixture = await Fixture.StartAsync();
            Assert.Equal("127.0.0.1", new Uri(fixture.Host.Identity.Origin).Host);
            using var denied = await fixture.Client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            fixture.Authorize();
            using var response = await fixture.Client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(Directory.Exists(missing));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Production.json")]
    public async Task MalformedWorkingDirectorySettingsCannotDisableControlStartup(string fileName)
    {
        var previousDirectory = Environment.CurrentDirectory;
        var directory = Path.Combine(Path.GetTempPath(), "XASweep-ControlStartupFixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        const string malformed = "{ deliberately invalid JSON retained for startup regression";
        await File.WriteAllTextAsync(path, malformed);
        try
        {
            Environment.CurrentDirectory = directory;
            await using var fixture = await Fixture.StartAsync();
            Assert.Equal("127.0.0.1", new Uri(fixture.Host.Identity.Origin).Host);
            fixture.Authorize();
            using var response = await fixture.Client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(malformed, await File.ReadAllTextAsync(path));
        }
        finally { Environment.CurrentDirectory = previousDirectory; }
    }

    [Theory]
    [InlineData("Host", "evil.example")]
    [InlineData("Host", "localhost")]
    [InlineData("Origin", "http://127.0.0.1")]
    [InlineData("Origin", "null")]
    [InlineData("Sec-Fetch-Site", "same-origin")]
    [InlineData("Sec-Fetch-Mode", "cors")]
    public async Task BrowserAndForeignHostRequestsAreRejected(string header, string value)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Add(header, value);
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fixture.Controller.Calls);
    }

    [Fact]
    public async Task RoutesDispatchExactHandlesAndSelections()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        foreach (var row in new[]
        {
            ("/projects/import-devhub", "{}", SweepAction.ImportDevHub),
            ("/projects/manual", "{\"name\":\"Example\",\"path\":\"C:\\\\Example\"}", SweepAction.AddManualProject),
            ("/projects/catalog-1/select", "{}", SweepAction.SelectProject),
            ("/scan", "{\"projectId\":\"catalog-1\"}", SweepAction.StartScan),
            ("/scan/cancel", "{\"operationId\":\"scan-1\"}", SweepAction.CancelScan),
            ("/report/export", "{\"operationId\":\"scan-1\"}", SweepAction.ExportReport),
            ("/app/show", "{}", SweepAction.ShowApp),
            ("/storage/scan", "{\"path\":\"C:\\\\Example\"}", SweepAction.StartStorageScan),
            ("/storage/cancel", "{\"operationId\":\"storage-1\"}", SweepAction.CancelStorageScan),
            ("/app/page", "{\"name\":\"storage\"}", SweepAction.ShowPage),
            ("/desktop/refresh", "{\"name\":\"apps\"}", SweepAction.RefreshDesktop),
            ("/app/shutdown", "{}", SweepAction.ShutdownApp)
        })
        {
            using var response = await fixture.Client.PostAsync(row.Item1, Json(row.Item2));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(row.Item3, fixture.Controller.Calls.Last().Action);
        }
        using var findings = await fixture.Client.GetAsync("/scan/findings?operationId=scan-1&offset=30&limit=20");
        Assert.Equal(HttpStatusCode.OK, findings.StatusCode);
        var call = fixture.Controller.Calls.Last();
        Assert.Equal(SweepAction.GetFindings, call.Action);
        Assert.Equal("scan-1", call.Request.OperationId);
        Assert.Equal(30, call.Request.Offset);
        Assert.Equal(20, call.Request.Limit);
        Assert.Equal("catalog-1", fixture.Controller.Calls.Single(value => value.Action == SweepAction.SelectProject).Request.ProjectId);
    }

    [Fact]
    public async Task StorageQueriesKeepExactHandlePathAndBoundedPage()
    {
        await using var fixture = await Fixture.StartAsync(); fixture.Authorize();
        using var drives = await fixture.Client.GetAsync("/storage/drives");
        Assert.Equal(HttpStatusCode.OK, drives.StatusCode);
        Assert.Equal(SweepAction.GetDrives, fixture.Controller.Calls.Last().Action);
        using var scan = await fixture.Client.GetAsync("/storage/scan?operationId=storage-1");
        Assert.Equal(HttpStatusCode.OK, scan.StatusCode);
        Assert.Equal(SweepAction.GetStorageScan, fixture.Controller.Calls.Last().Action);
        using var children = await fixture.Client.GetAsync("/storage/children?operationId=storage-1&path=C%3A%5CExample&offset=2&limit=5");
        Assert.Equal(HttpStatusCode.OK, children.StatusCode);
        var call = fixture.Controller.Calls.Last();
        Assert.Equal(SweepAction.GetStorageChildren, call.Action);
        Assert.Equal("storage-1", call.Request.OperationId);
        Assert.Equal(@"C:\Example", call.Request.Path);
        Assert.Equal(2, call.Request.Offset); Assert.Equal(5, call.Request.Limit);
        foreach (var path in new[] { "/storage/scan", "/storage/children?operationId=storage-1&limit=501", "/storage/drives?path=C%3A", "/storage/children?operationId=storage-1&path=a&path=b" })
        {
            using var rejected = await fixture.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
    }

    [Theory]
    [InlineData("/scan", "{}", 400)]
    [InlineData("/scan", "[]", 400)]
    [InlineData("/scan", "{", 400)]
    [InlineData("/scan", "{\"projectId\":\"a\",\"projectId\":\"b\"}", 400)]
    [InlineData("/scan", "{\"path\":\"C:\\\\arbitrary\"}", 400)]
    [InlineData("/scan", "{\"projectId\":1}", 400)]
    [InlineData("/report/export", "{\"operationId\":\"one\",\"path\":\"C:\\\\out.json\"}", 400)]
    [InlineData("/cleanup/review-open", "{\"operationId\":\"one\",\"findingIndexes\":[1,1]}", 400)]
    [InlineData("/cleanup/review-open", "{\"operationId\":\"one\",\"findingIndexes\":[-1]}", 400)]
    [InlineData("/cleanup/execute", "{}", 404)]
    [InlineData("/projects/select", "{}", 404)]
    [InlineData("/projects//select", "{}", 404)]
    [InlineData("/execute", "{}", 404)]
    public async Task UnsupportedBodiesAndExecutionRoutesNeverReachController(string path, string body, int expected)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        using var response = await fixture.Client.PostAsync(path, Json(body));
        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Empty(fixture.Controller.Calls);
    }

    [Fact]
    public async Task CleanupReviewIsBlockedByHostEvenIfControllerWouldAcceptIt()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        using var response = await fixture.Client.PostAsync("/cleanup/review-open", Json("{\"operationId\":\"scan-1\",\"findingIndexes\":[1]}"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("read_only", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty(fixture.Controller.Calls);
    }

    [Fact]
    public async Task RequestDeadlineBoundsNoncooperativeControllerAndHealthRemainsAvailable()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Controller.Handler = (_, _, _) => completion.Task;
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await fixture.Client.GetAsync("/state").WaitAsync(TimeSpan.FromSeconds(40));
            Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
            Assert.InRange(timer.Elapsed.TotalSeconds, 25, 40);
            using var health = await fixture.Client.GetAsync("/health").WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally { completion.TrySetResult(new { finished = true }); }
    }

    [Theory]
    [InlineData("/scan")]
    [InlineData("/scan?operationId=one&operationId=two")]
    [InlineData("/scan/findings?operationId=one&limit=501")]
    [InlineData("/scan/findings?operationId=one&limit=0")]
    [InlineData("/scan/findings?operationId=one&offset=-1")]
    [InlineData("/scan/findings?operationId=one&offset=2147483648")]
    [InlineData("/scan/findings?operationId=one&path=C:")]
    [InlineData("/state?operationId=one")]
    public async Task QueriesMustUseExactHandleAndBoundedPages(string path)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        using var response = await fixture.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fixture.Controller.Calls);
    }

    [Fact]
    public async Task MethodContentTypeAndBodyLimitsAreEnforced()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        using var put = await fixture.Client.PutAsync("/app/show", Json("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        using var text = await fixture.Client.PostAsync("/app/show", new StringContent("{}", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        using var oversized = await fixture.Client.PostAsync("/app/show", Json(new string(' ', SweepControlHost.MaximumBodyBytes + 1)));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Post, "/app/show")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', SweepControlHost.MaximumBodyBytes + 1))))
        };
        chunkedRequest.Headers.TransferEncodingChunked = true;
        chunkedRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var chunked = await fixture.Client.SendAsync(chunkedRequest);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        }
        catch (HttpRequestException)
        {
            // Kestrel can close an oversized chunked upload before a JSON response can be sent.
        }
        using var getWithBody = new HttpRequestMessage(HttpMethod.Get, "/health") { Content = Json("{}") };
        using var getResponse = await fixture.Client.SendAsync(getWithBody);
        Assert.Equal(HttpStatusCode.BadRequest, getResponse.StatusCode);
        Assert.Empty(fixture.Controller.Calls);
    }

    [Fact]
    public async Task ControllerFailuresHaveStableErrorsWithoutStackOrSecret()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        fixture.Controller.Handler = (_, _, _) => throw new SweepControlException(409, "busy", "A scan is active.");
        using var busy = await fixture.Client.PostAsync("/app/show", Json("{}"));
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        using var busyJson = JsonDocument.Parse(await busy.Content.ReadAsStringAsync());
        Assert.Equal("busy", busyJson.RootElement.GetProperty("error").GetProperty("code").GetString());
        fixture.Controller.Handler = (_, _, _) => throw new InvalidOperationException("PRIVATE DIAGNOSTIC");
        using var failed = await fixture.Client.GetAsync("/state");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var body = await failed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE DIAGNOSTIC", body);
        Assert.False(body.Contains(fixture.Host.Identity.BearerToken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MutationsAreSerializedWhileReadsRemainAvailable()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = 0;
        var maximum = 0;
        fixture.Controller.Handler = async (action, _, cancellationToken) =>
        {
            if (action == SweepAction.GetState) return new { available = true };
            var active = Interlocked.Increment(ref current);
            maximum = Math.Max(maximum, active);
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            Interlocked.Decrement(ref current);
            return new { ok = true };
        };
        var first = fixture.Client.PostAsync("/app/show", Json("{}"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Client.PostAsync("/app/show", Json("{}"));
        using var read = await fixture.Client.GetAsync("/state").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        release.SetResult();
        using var firstResponse = await first;
        using var secondResponse = await second;
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(1, maximum);
    }

    [Fact]
    public async Task CancellationReachesControllerAndReleasesMutationLock()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Controller.Handler = async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { cancelled.SetResult(); throw; }
            return null;
        };
        using var cancellation = new CancellationTokenSource();
        var request = fixture.Client.PostAsync("/app/show", Json("{}"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Controller.Handler = (_, _, _) => Task.FromResult<object?>(new { recovered = true });
        using var recovered = await fixture.Client.PostAsync("/app/show", Json("{}"));
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    }

    [Fact]
    public async Task CancelledRequestCannotOverlapAnotherMutationWhenControllerHasNotExited()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Authorize();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.Controller.Handler = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await release.Task;
            }
            return new { ok = true };
        };
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Client.PostAsync("/app/show", Json("{}"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
        var second = fixture.Client.PostAsync("/app/show", Json("{}"));
        try
        {
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.False(second.IsCompleted);
        }
        finally { release.SetResult(); }
        using var response = await second;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RendezvousIsPrivateMatchesProcessAndCannotBeOverwrittenBySecondHost()
    {
        await using var fixture = await Fixture.StartAsync();
        var path = Path.Combine(fixture.Directory, "control.json");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(Environment.ProcessId, root.GetProperty("processId").GetInt32());
        Assert.Equal(Environment.ProcessPath, root.GetProperty("processPath").GetString());
        Assert.Equal(Process.GetCurrentProcess().StartTime.ToUniversalTime(), root.GetProperty("processStartUtc").GetDateTime());
        Assert.True(root.GetProperty("bearerToken").GetString() is { Length: 64 });
        var sid = WindowsIdentity.GetCurrent().User!;
        var acl = new FileInfo(path).GetAccessControl();
        Assert.Equal(sid, acl.GetOwner(typeof(SecurityIdentifier)));
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            Assert.Equal(sid, rule.IdentityReference);
        await Assert.ThrowsAsync<IOException>(() => SweepControlHost.StartAsync(new Controller(), fixture.Directory));
        Assert.Equal(fixture.Host.Identity.InstanceId, JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.GetProperty("instanceId").GetString());
    }

    [Fact]
    public async Task DisposalRemovesOnlyItsExactRendezvousAndNewRunRotatesToken()
    {
        await using var fixture = await Fixture.StartAsync();
        var path = Path.Combine(fixture.Directory, "control.json");
        var previous = fixture.Host.Identity.BearerToken;
        await fixture.Host.DisposeAsync();
        Assert.False(File.Exists(path));
        await using var next = await SweepControlHost.StartAsync(new Controller(), fixture.Directory);
        Assert.False(string.Equals(previous, next.Identity.BearerToken, StringComparison.Ordinal));
        await File.WriteAllTextAsync(path, "{\"instanceId\":\"replacement\"}");
        await next.DisposeAsync();
        Assert.Equal("{\"instanceId\":\"replacement\"}", await File.ReadAllTextAsync(path));
    }

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private sealed class Controller : ISweepControl
    {
        public ConcurrentQueue<(SweepAction Action, SweepRequest Request)> Calls { get; } = new();
        public Func<SweepAction, SweepRequest, CancellationToken, Task<object?>> Handler { get; set; } =
            (action, request, _) => Task.FromResult<object?>(new { action = action.ToString(), request });
        public Task<object?> ExecuteAsync(SweepAction action, SweepRequest request, CancellationToken cancellationToken)
        {
            Calls.Enqueue((action, request));
            return Handler(action, request, cancellationToken);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string Directory { get; init; }
        public required SweepControlHost Host { get; init; }
        public required HttpClient Client { get; init; }
        public required Controller Controller { get; init; }
        public static async Task<Fixture> StartAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "XASweep-ControlTests", Guid.NewGuid().ToString("N"));
            var controller = new Controller();
            var host = await SweepControlHost.StartAsync(controller, directory);
            return new Fixture
            {
                Directory = directory, Host = host, Controller = controller,
                Client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(host.Identity.Origin) }
            };
        }
        public void Authorize() => Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Host.Identity.BearerToken);
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            // Retain the synthetic fixture directory and evidence; no recursive cleanup.
        }
    }
}
