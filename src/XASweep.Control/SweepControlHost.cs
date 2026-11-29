using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace XASweep.Control;

public sealed class SweepControlHost : IAsyncDisposable
{
    public const int MaximumBodyBytes = 65536;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly ISweepControl controller;
    private readonly PrivateRendezvous rendezvous;
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly byte[] authorization;
    private readonly WebApplication app;
    private int port;
    private int disposed;
    public SweepRendezvous Identity { get; private set; }

    private SweepControlHost(ISweepControl controller, PrivateRendezvous rendezvous)
    {
        this.controller = controller;
        this.rendezvous = rendezvous;
        using var process = Process.GetCurrentProcess();
        Identity = new(1, "1", "", process.Id, Environment.ProcessPath ?? throw new InvalidOperationException("No process path."),
            process.StartTime.ToUniversalTime(), Guid.NewGuid().ToString("D"), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), DateTime.UtcNow);
        authorization = Encoding.ASCII.GetBytes("Bearer " + Identity.BearerToken);
        // Loading and then clearing web defaults is too late: malformed appsettings
        // or inherited content-root settings can fail before the builder is returned.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(SweepControlHost).Assembly.GetName().Name,
            EnvironmentName = "Production",
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            options.Limits.MaxRequestBodySize = MaximumBodyBytes;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.MaxRequestHeaderCount = 32;
            options.Limits.MaxConcurrentConnections = 16;
            options.Limits.MaxConcurrentUpgradedConnections = 0;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            options.Limits.MinRequestBodyDataRate = new MinDataRate(1024, TimeSpan.FromSeconds(5));
        });
        app = builder.Build();
        app.Run(HandleAsync);
    }

    public static async Task<SweepControlHost> StartAsync(ISweepControl controller, string dataDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(controller);
        var rendezvous = new PrivateRendezvous(dataDirectory);
        SweepControlHost host;
        try { host = new SweepControlHost(controller, rendezvous); }
        catch { rendezvous.Dispose(); throw; }
        try
        {
            await host.app.StartAsync(cancellationToken);
            var addresses = host.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            var origin = addresses.Addresses.Single().TrimEnd('/');
            var uri = new Uri(origin);
            if (uri.Host != "127.0.0.1" || uri.Scheme != "http") throw new InvalidOperationException("Unexpected control binding.");
            host.port = uri.Port;
            host.Identity = host.Identity with { Origin = origin };
            host.rendezvous.Publish(JsonSerializer.Serialize(host.Identity, JsonOptions));
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var cancellationToken = deadline.Token;
        try
        {
            if (context.Connection.RemoteIpAddress is not { } remote || !remote.Equals(IPAddress.Loopback) ||
                context.Request.Host.Host != "127.0.0.1" || context.Request.Host.Port != port)
                throw new SweepControlException(403, "invalid_host", "Only this loopback host is accepted.");
            if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.Keys.Any(key => key.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
                throw new SweepControlException(403, "browser_request", "Browser-origin requests are not accepted.");
            var supplied = context.Request.Headers.Authorization;
            if (supplied.Count != 1 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied[0] ?? ""), authorization))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                throw new SweepControlException(401, "unauthorized", "A valid per-run bearer token is required.");
            }
            if (context.Request.Method != "GET" && context.Request.Method != "POST")
                throw new SweepControlException(405, "method_not_allowed", "Only documented GET and POST routes are supported.");
            if (context.Request.Method == "GET" && (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding")))
                throw new SweepControlException(400, "unexpected_body", "GET requests must not contain a body.");

            var path = context.Request.Path.Value ?? "";
            if (path == "/health" && context.Request.Method == "GET")
            {
                RejectQuery(context, []);
                await ReplyAsync(context, new { status = "ok", apiVersion = "1", Identity.InstanceId, Identity.ProcessId }, cancellationToken);
                return;
            }
            var route = ResolveRoute(context.Request.Method, path);
            var request = context.Request.Method == "POST"
                ? await ReadBodyAsync(context, route.Fields, cancellationToken)
                : ReadQuery(context, route.Action);
            if (route.ProjectId is not null) request = request with { ProjectId = route.ProjectId };
            Validate(route.Action, request);
            if (route.Action == SweepAction.OpenCleanupReview)
                throw new SweepControlException(403, "read_only", "XA Sweep is read-only. Cleanup review and execution actions are disabled.");
            var task = IsRead(route.Action)
                ? controller.ExecuteAsync(route.Action, request, cancellationToken)
                : MutateAsync(route.Action, request, cancellationToken);
            // A timed-out controller retains the mutation lock until it actually exits.
            _ = task.ContinueWith(completed => _ = completed.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            var result = await task.WaitAsync(cancellationToken);
            await ReplyAsync(context, result ?? new { ok = true }, cancellationToken);
        }
        catch (SweepControlException error) { await ErrorAsync(context, error.StatusCode, error.Code, error.Message); }
        catch (JsonException) { await ErrorAsync(context, 400, "invalid_json", "The request must contain a valid JSON object with documented fields."); }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException error) { await ErrorAsync(context, error.StatusCode, "invalid_request", "The HTTP request exceeds a limit or is malformed."); }
        catch (OperationCanceledException)
        {
            if (!context.RequestAborted.IsCancellationRequested)
                await ErrorAsync(context, lifetime.IsCancellationRequested ? 503 : 408, "request_cancelled", "The request was cancelled or exceeded its time limit.");
        }
        catch (Exception) { await ErrorAsync(context, 500, "internal_error", "The control operation failed. Check the application diagnostics."); }
    }

    private async Task<object?> MutateAsync(SweepAction action, SweepRequest request, CancellationToken cancellationToken)
    {
        await mutations.WaitAsync(cancellationToken);
        try { return await controller.ExecuteAsync(action, request, cancellationToken); }
        finally { mutations.Release(); }
    }

    private static bool IsRead(SweepAction action) => action is SweepAction.GetState or SweepAction.GetProjects or SweepAction.GetScan or SweepAction.GetFindings or SweepAction.GetDrives or SweepAction.GetStorageScan or SweepAction.GetStorageChildren;

    private sealed record Route(SweepAction Action, string[] Fields, string? ProjectId = null);

    private static Route ResolveRoute(string method, string path)
    {
        if (method == "GET") return path switch
        {
            "/state" => new(SweepAction.GetState, []),
            "/projects" => new(SweepAction.GetProjects, []),
            "/scan" => new(SweepAction.GetScan, []),
            "/scan/findings" => new(SweepAction.GetFindings, []),
            "/storage/drives" => new(SweepAction.GetDrives, []),
            "/storage/scan" => new(SweepAction.GetStorageScan, []),
            "/storage/children" => new(SweepAction.GetStorageChildren, []),
            _ => throw new SweepControlException(404, "not_found", "No such control route.")
        };
        if (path.Length > 17 && path.StartsWith("/projects/", StringComparison.Ordinal) && path.EndsWith("/select", StringComparison.Ordinal))
        {
            var id = path[10..^7];
            if (id.Length is > 0 and <= 128 && !id.Contains('/') && !id.Contains('\\')) return new(SweepAction.SelectProject, [], id);
        }
        return path switch
        {
            "/projects/import-devhub" => new(SweepAction.ImportDevHub, []),
            "/projects/manual" => new(SweepAction.AddManualProject, ["name", "path"]),
            "/scan" => new(SweepAction.StartScan, ["projectId"]),
            "/scan/cancel" => new(SweepAction.CancelScan, ["operationId"]),
            "/report/export" => new(SweepAction.ExportReport, ["operationId"]),
            "/cleanup/review-open" => new(SweepAction.OpenCleanupReview, ["operationId", "findingIndexes"]),
            "/app/show" => new(SweepAction.ShowApp, []),
            "/app/shutdown" => new(SweepAction.ShutdownApp, []),
            "/storage/scan" => new(SweepAction.StartStorageScan, ["path"]),
            "/storage/cancel" => new(SweepAction.CancelStorageScan, ["operationId"]),
            "/app/page" => new(SweepAction.ShowPage, ["name"]),
            "/desktop/refresh" => new(SweepAction.RefreshDesktop, ["name"]),
            _ => throw new SweepControlException(404, "not_found", "No such control route.")
        };
    }

    private static async Task<SweepRequest> ReadBodyAsync(HttpContext context, string[] allowed, CancellationToken cancellationToken)
    {
        RejectQuery(context, []);
        if (context.Request.ContentLength > MaximumBodyBytes)
            throw new SweepControlException(413, "body_too_large", "The request body exceeds 64 KiB.");
        using var body = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await context.Request.Body.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (body.Length + count > MaximumBodyBytes) throw new SweepControlException(413, "body_too_large", "The request body exceeds 64 KiB.");
            body.Write(buffer, 0, count);
        }
        if (body.Length == 0) return new();
        if (!(context.Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) ?? false))
            throw new SweepControlException(415, "content_type", "Use application/json for request bodies.");
        using var document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) throw new JsonException();
        return document.RootElement.Deserialize<SweepRequest>(JsonOptions) ?? throw new JsonException();
    }

    private static SweepRequest ReadQuery(HttpContext context, SweepAction action)
    {
        if (action is not (SweepAction.GetScan or SweepAction.GetFindings or SweepAction.GetStorageScan or SweepAction.GetStorageChildren))
        {
            RejectQuery(context, []);
            return new();
        }
        RejectQuery(context, action == SweepAction.GetStorageChildren ? ["operationId", "path", "offset", "limit"] : action == SweepAction.GetFindings ? ["operationId", "offset", "limit"] : ["operationId"]);
        var request = new SweepRequest { OperationId = context.Request.Query["operationId"].FirstOrDefault(), Path = context.Request.Query["path"].FirstOrDefault() };
        if (action is SweepAction.GetFindings or SweepAction.GetStorageChildren)
        {
            request = request with { Offset = ReadInteger(context, "offset", 0), Limit = ReadInteger(context, "limit", 100) };
        }
        return request;
    }

    private static int ReadInteger(HttpContext context, string name, int fallback)
    {
        if (!context.Request.Query.TryGetValue(name, out var value)) return fallback;
        if (!int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var result))
            throw new SweepControlException(400, "invalid_parameter", $"{name} must be a nonnegative integer.");
        return result;
    }

    private static void RejectQuery(HttpContext context, string[] allowed)
    {
        foreach (var pair in context.Request.Query)
            if (!allowed.Contains(pair.Key, StringComparer.Ordinal) || pair.Value.Count != 1)
                throw new SweepControlException(400, "invalid_parameter", "Unexpected or repeated query parameter.");
    }

    private static void Validate(SweepAction action, SweepRequest request)
    {
        if (request.ProjectId?.Length > 128 || request.OperationId?.Length > 128 || request.Name?.Length > 256 || request.Path?.Length > 32767)
            throw new SweepControlException(400, "invalid_parameter", "A request field exceeds its limit.");
        if (action is SweepAction.StartScan or SweepAction.SelectProject && string.IsNullOrWhiteSpace(request.ProjectId))
            throw new SweepControlException(400, "project_required", "A catalog project ID is required.");
        if (action is SweepAction.GetScan or SweepAction.GetFindings or SweepAction.CancelScan or SweepAction.ExportReport or SweepAction.OpenCleanupReview or SweepAction.GetStorageScan or SweepAction.GetStorageChildren or SweepAction.CancelStorageScan && string.IsNullOrWhiteSpace(request.OperationId))
            throw new SweepControlException(400, "operation_required", "An exact scan operation ID is required.");
        if (action == SweepAction.AddManualProject && (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Path)))
            throw new SweepControlException(400, "project_required", "A project name and absolute directory path are required.");
        if (action is SweepAction.GetFindings or SweepAction.GetStorageChildren && (request.Offset < 0 || request.Limit is < 1 or > 500))
            throw new SweepControlException(400, "invalid_page", "offset must be nonnegative and limit must be between 1 and 500.");
        if (request.FindingIndexes is { } indexes && (indexes.Length > 500 || indexes.Any(value => value < 0) || indexes.Distinct().Count() != indexes.Length))
            throw new SweepControlException(400, "invalid_selection", "Provide at most 500 unique nonnegative finding indexes.");
    }

    private static async Task ReplyAsync(HttpContext context, object value, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, value, value.GetType(), JsonOptions, cancellationToken);
    }

    private static async Task ErrorAsync(HttpContext context, int status, string code, string message)
    {
        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested) return;
        context.Response.StatusCode = status;
        try { await ReplyAsync(context, new { error = new { code, message } }, context.RequestAborted); }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        rendezvous.Dispose();
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
            lifetime.Dispose();
            CryptographicOperations.ZeroMemory(authorization);
        }
    }
}
