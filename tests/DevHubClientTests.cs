using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class DevHubClientTests
{
    private const string FakeToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Health = "{\"ok\":true,\"app\":\"XA DevHub\"}";
    private const string List = "[{\"id\":27,\"name\":\"Website\",\"archived\":1,\"updated_at\":\"v1\"},{\"id\":28,\"name\":\"Missing\",\"archived\":0,\"updated_at\":\"v1\"}]";
    private const string Detail = "{\"ok\":true,\"id\":27,\"name\":\"Website\",\"path\":null,\"updated_at\":\"v1\"}";

    [Fact]
    public async Task ImportsEveryListedProjectIncludingArchivedWithAuthenticatedExactReads()
    {
        var handler = new ScriptedHandler([
            ("/api/health", Health), ("/api/projects", List), ("/api/projects/27", Detail),
            ("/api/projects/28", "{\"ok\":true,\"id\":28,\"name\":\"Missing\",\"path\":\"C:\\\\absent\",\"updated_at\":\"v1\",\"build_command\":\"DO NOT RUN OR PERSIST\"}"),
            ("/api/projects", List)
        ]);
        var projects = await Client(handler).GetProjectsAsync();
        Assert.Equal(2, projects.Count);
        Assert.True(projects[0].Archived);
        Assert.Null(projects[0].RootPath);
        Assert.False(projects[1].Archived);
        Assert.Equal("C:\\absent", projects[1].RootPath);
        Assert.Equal(0, handler.Remaining);
        Assert.DoesNotContain("DO NOT RUN OR PERSIST", JsonSerializer.Serialize(projects), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[{\"id\":27,\"name\":\"Website\"}]")]
    [InlineData("[{\"id\":0,\"name\":\"Website\",\"archived\":0,\"updated_at\":\"v1\"}]")]
    [InlineData("[{\"id\":27,\"name\":\"Website\",\"archived\":2,\"updated_at\":\"v1\"}]")]
    [InlineData("[{\"id\":27,\"name\":\"Website\",\"archived\":0,\"updated_at\":\"v1\"},{\"id\":27,\"name\":\"Duplicate\",\"archived\":0,\"updated_at\":\"v1\"}]")]
    [InlineData("[{\"id\":99,\"id\":27,\"name\":\"Website\",\"archived\":0,\"updated_at\":\"v1\"}]")]
    public async Task MalformedListFailsWithoutRequestingAnyDetails(string list)
    {
        var handler = new ScriptedHandler([("/api/health", Health), ("/api/projects", list)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetProjectsAsync());
        Assert.Equal(0, handler.Remaining);
    }

    [Theory]
    [InlineData("{\"ok\":true,\"id\":27,\"name\":\"Website\",\"updated_at\":\"v1\"}")]
    [InlineData("{\"ok\":true,\"id\":99,\"name\":\"Website\",\"path\":null,\"updated_at\":\"v1\"}")]
    [InlineData("{\"ok\":false,\"id\":27,\"name\":\"Website\",\"path\":null,\"updated_at\":\"v1\"}")]
    [InlineData("{\"ok\":true,\"id\":27,\"name\":\"Changed\",\"path\":null,\"updated_at\":\"v1\"}")]
    [InlineData("{\"ok\":true,\"id\":27,\"name\":\"Website\",\"path\":null,\"updated_at\":\"v2\"}")]
    [InlineData("{\"ok\":true,\"id\":27,\"name\":\"Website\",\"path\":{},\"updated_at\":\"v1\"}")]
    [InlineData("{\"ok\":true,\"id\":27,\"name\":\"Website\",\"path\":null,\"path\":\"C:\\\\duplicate\",\"updated_at\":\"v1\"}")]
    public async Task IncompleteOrChangedDetailPreservesPreviousCatalog(string detail)
    {
        using var fixture = new CatalogFixture();
        var handler = new ScriptedHandler([("/api/health", Health), ("/api/projects", List), ("/api/projects/27", detail)]);
        var catalog = new ProjectCatalogService(fixture.Data, Client(handler));
        catalog.AddManual("Keep", fixture.Root);
        var bytes = File.ReadAllBytes(catalog.CatalogPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ImportDevHubAsync());
        Assert.Equal(bytes, File.ReadAllBytes(catalog.CatalogPath));
    }

    [Fact]
    public async Task CensusDriftAfterDetailsAbortsImport()
    {
        var one = "[{\"id\":27,\"name\":\"Website\",\"archived\":1,\"updated_at\":\"v1\"}]";
        var handler = new ScriptedHandler([("/api/health", Health), ("/api/projects", one), ("/api/projects/27", Detail), ("/api/projects", "[]")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetProjectsAsync());
        Assert.Equal(0, handler.Remaining);
    }

    [Fact]
    public async Task HttpRedirectFailureNeverFollowsLocationOrExposesToken()
    {
        var handler = new ScriptedHandler([("/api/health", "unexpected")]) { Status = HttpStatusCode.Redirect };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Client(handler).GetProjectsAsync());
        Assert.Equal(HttpStatusCode.Redirect, error.StatusCode);
        Assert.DoesNotContain(FakeToken, error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, handler.Remaining);
        using var nativeHandler = DevHubClient.CreateHandler();
        Assert.False(nativeHandler.AllowAutoRedirect);
        Assert.False(nativeHandler.UseProxy);
        Assert.False(nativeHandler.UseCookies);
    }

    [Theory]
    [InlineData("text/html", "{}", false)]
    [InlineData("application/json", "invalid", false)]
    [InlineData("application/json", "{}", true)]
    public async Task WrongFormatMalformedAndOversizedResponsesFail(string contentType, string body, bool oversized)
    {
        var handler = new ScriptedHandler([("/api/health", body)]) { ContentType = contentType, Oversized = oversized };
        await Assert.ThrowsAsync<InvalidDataException>(() => Client(handler).GetProjectsAsync());
    }

    [Fact]
    public void DiscoveryRequiresExactOriginSchemaLiveIdentityAndLowercaseToken()
    {
        var bytes = Discovery();
        var valid = DevHubClient.ParseConnection(bytes, id => id == 42);
        Assert.Equal(new Uri("http://127.0.0.1:21100"), valid.Origin);
        Assert.DoesNotContain(FakeToken, valid.ToString()!, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => DevHubClient.ParseConnection(bytes, _ => false));
        foreach (var invalid in new[] {
            Discovery(origin: "https://example.com"), Discovery(origin: "http://127.0.0.1:21101"),
            Discovery(origin: "http://127.0.0.1:21100/path"), Discovery(schema: "unknown"),
            Discovery(pid: 0), Discovery(token: FakeToken.ToUpperInvariant()), Discovery(token: "short"),
            Encoding.UTF8.GetBytes("{}"), Encoding.UTF8.GetBytes("invalid"), new byte[4097]
        }) Assert.Throws<InvalidDataException>(() => DevHubClient.ParseConnection(invalid, _ => true));
    }

    [Fact]
    public async Task CancellationBeforeDiscoveryAndNonLoopbackConnectionsCannotSendRequests()
    {
        var called = false;
        var canceled = new DevHubClient(() => throw new InvalidOperationException(), () => { called = true; throw new IOException(); });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.GetProjectsAsync(cancellation.Token));
        Assert.False(called);
        var unsafeClient = new DevHubClient(() => throw new InvalidOperationException(), () => new(new Uri("https://example.com"), FakeToken));
        await Assert.ThrowsAsync<InvalidDataException>(() => unsafeClient.GetProjectsAsync());
    }

    [Fact]
    public void DuplicateDiscoveryPropertiesCannotOverrideTheValidatedIdentity()
    {
        var json = Encoding.UTF8.GetString(Discovery());
        var duplicate = Encoding.UTF8.GetBytes(json[..^1] + ",\"pid\":99}");
        Assert.Throws<InvalidDataException>(() => DevHubClient.ParseConnection(duplicate, _ => true));
    }

    private static DevHubClient Client(ScriptedHandler handler) => new(() => handler, () => new(new Uri("http://127.0.0.1:21100"), FakeToken));
    private static byte[] Discovery(string origin = "http://127.0.0.1:21100", string schema = "xa-devhub.api-rendezvous/v1", int pid = 42, string token = FakeToken) => JsonSerializer.SerializeToUtf8Bytes(new { schema, origin, pid, token });

    private sealed class ScriptedHandler(IEnumerable<(string Route, string Json)> responses) : HttpMessageHandler
    {
        private readonly Queue<(string Route, string Json)> responses = new(responses);
        internal int Remaining => responses.Count;
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        internal string ContentType { get; init; } = "application/json";
        internal bool Oversized { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("127.0.0.1", request.RequestUri!.Host);
            Assert.Equal(21100, request.RequestUri.Port);
            Assert.Equal(FakeToken, Assert.Single(request.Headers.GetValues("X-DevHub-Token")));
            Assert.NotEmpty(responses);
            var expected = responses.Dequeue();
            Assert.Equal(expected.Route, request.RequestUri.AbsolutePath);
            var result = new HttpResponseMessage(Status) { Content = new StringContent(expected.Json, Encoding.UTF8, ContentType) };
            if (Oversized) result.Content.Headers.ContentLength = 8 * 1024 * 1024 + 1;
            result.Headers.Location = new Uri("https://example.com/do-not-send-token");
            return Task.FromResult(result);
        }
    }
}
