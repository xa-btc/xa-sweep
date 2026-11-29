using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace XASweep.Core;

/// <summary>Read-only DevHub project discovery. No database access, builds, scans, or cleanup.</summary>
public sealed class DevHubClient : IDevHubProjectSource
{
    private static readonly Uri Origin = new("http://127.0.0.1:21100");
    private const int MaximumResponseBytes = 8 * 1024 * 1024;
    private readonly Func<HttpMessageHandler> handlerFactory;
    private readonly Func<DevHubConnection> connectionFactory;

    public DevHubClient() : this(CreateHandler, DiscoverConnection) { }

    internal DevHubClient(Func<HttpMessageHandler> handlerFactory, Func<DevHubConnection> connectionFactory)
    {
        this.handlerFactory = handlerFactory;
        this.connectionFactory = connectionFactory;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    };

    public async Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var totalTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        cancellationToken = totalTimeout.Token;
        var connection = connectionFactory();
        if (connection.Origin != Origin || !IsToken(connection.Token)) throw new InvalidDataException("DevHub connection metadata is invalid.");
        using var client = new HttpClient(handlerFactory()) { BaseAddress = Origin, Timeout = Timeout.InfiniteTimeSpan };
        using (var health = await GetAsync(client, "/api/health", connection.Token, cancellationToken).ConfigureAwait(false))
        {
            if (!IsSuccess(health.RootElement) || RequiredString(health.RootElement, "app") != "XA DevHub")
                throw new InvalidDataException("DevHub health did not identify a healthy XA DevHub instance.");
        }
        var initial = await ReadListAsync(client, connection.Token, cancellationToken).ConfigureAwait(false);
        var projects = new List<DevHubProject>(initial.Count);
        foreach (var entry in initial)
        {
            using var detail = await GetAsync(client, $"/api/projects/{entry.Id}", connection.Token, cancellationToken).ConfigureAwait(false);
            var root = detail.RootElement;
            if (!IsSuccess(root) || RequiredId(root) != entry.Id || RequiredString(root, "name") != entry.Name || RequiredString(root, "updated_at") != entry.UpdatedAt)
                throw new InvalidDataException($"DevHub project {entry.Id} changed or returned an incomplete record. Retry the import.");
            if (!root.TryGetProperty("path", out var path) || path.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidDataException($"DevHub project {entry.Id} did not return its configured folder. The catalog was preserved.");
            projects.Add(new(entry.Id, entry.Name, path.GetString(), entry.Archived));
        }
        var final = await ReadListAsync(client, connection.Token, cancellationToken).ConfigureAwait(false);
        if (!initial.OrderBy(entry => entry.Id).SequenceEqual(final.OrderBy(entry => entry.Id)))
            throw new InvalidDataException("The DevHub project list changed during import. The catalog was preserved; retry the import.");
        return projects;
    }

    private static async Task<List<ProjectListEntry>> ReadListAsync(HttpClient client, string token, CancellationToken cancellationToken)
    {
        using var document = await GetAsync(client, "/api/projects", token, cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("DevHub did not return a complete project array.");
        var projects = new List<ProjectListEntry>();
        var ids = new HashSet<long>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (projects.Count >= 10000) throw new InvalidDataException("DevHub project list exceeds the bounded import limit. The catalog was preserved.");
            var id = RequiredId(element);
            var name = RequiredString(element, "name");
            if (!ids.Add(id) || string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("DevHub returned an invalid or duplicate project identity.");
            if (!element.TryGetProperty("archived", out var archived)) throw new InvalidDataException("DevHub omitted project archive status.");
            var archiveValue = archived.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when archived.TryGetInt32(out var number) && number is 0 or 1 => number == 1,
                _ => throw new InvalidDataException("DevHub returned an invalid project archive status.")
            };
            projects.Add(new(id, name, archiveValue, RequiredString(element, "updated_at")));
        }
        return projects;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string route, string token, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Add("X-DevHub-Token", token);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"DevHub {route} returned HTTP {(int)response.StatusCode}. The project catalog was preserved.", null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType != "application/json") throw new InvalidDataException("DevHub returned an unexpected response format.");
        if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw new InvalidDataException("DevHub response exceeds the supported size.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaximumResponseBytes) throw new InvalidDataException("DevHub response exceeds the supported size.");
            buffer.Write(chunk, 0, read);
        }
        try
        {
            var document = JsonDocument.Parse(buffer.ToArray());
            try { JsonSafety.RejectDuplicateProperties(document.RootElement); return document; }
            catch { document.Dispose(); throw; }
        }
        catch (JsonException) { throw new InvalidDataException("DevHub returned invalid JSON. The project catalog was preserved."); }
    }

    private static DevHubConnection DiscoverConnection()
    {
        var configured = Environment.GetEnvironmentVariable("DEVHUB_TOKEN_PATH");
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(directory) && string.IsNullOrWhiteSpace(configured)) throw new IOException("LocalAppData is unavailable for DevHub discovery.");
        var path = string.IsNullOrWhiteSpace(configured) ? Path.Combine(directory, "XA DevHub", "api", "api-token-v1-21100.json") : configured;
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new IOException("DevHub API discovery requires an absolute local file path.");
        if (!File.Exists(path)) throw new IOException("DevHub API discovery is unavailable. Start XA DevHub and retry the import.");
        using var stream = PathSafety.OpenRead(path);
        if (stream.Length is <= 0 or > 4096) throw new InvalidDataException("DevHub API discovery file has an invalid size.");
        var buffer = new byte[4097];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (read is <= 0 or > 4096) throw new InvalidDataException("DevHub API discovery file changed or has an invalid size.");
        return ParseConnection(buffer.AsMemory(0, read), IsDevHubProcess);
    }

    internal static DevHubConnection ParseConnection(ReadOnlyMemory<byte> bytes, Func<int, bool> isDevHubProcess)
    {
        if (bytes.Length is <= 0 or > 4096) throw new InvalidDataException("DevHub API discovery file has an invalid size.");
        try
        {
            using var document = JsonDocument.Parse(bytes);
            JsonSafety.RejectDuplicateProperties(document.RootElement);
            var root = document.RootElement;
            if (RequiredString(root, "schema") != "xa-devhub.api-rendezvous/v1" || RequiredString(root, "origin") != Origin.GetLeftPart(UriPartial.Authority))
                throw new InvalidDataException("DevHub API discovery does not identify the expected local instance.");
            if (!root.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var processId) || processId <= 0 || !isDevHubProcess(processId))
                throw new InvalidDataException("DevHub API discovery is stale; its DevHub process is not running.");
            var token = RequiredString(root, "token");
            if (!IsToken(token)) throw new InvalidDataException("DevHub API discovery contains invalid authentication metadata.");
            return new(Origin, token);
        }
        catch (JsonException) { throw new InvalidDataException("DevHub API discovery is invalid JSON."); }
        catch (InvalidOperationException) { throw new InvalidDataException("DevHub API discovery contains invalid metadata."); }
    }

    private static bool IsDevHubProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && string.Equals(process.ProcessName, "devhub", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool IsToken(string token) => token.Length == 64 && token.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool IsSuccess(JsonElement element) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
    private static long RequiredId(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var value) || value <= 0)
            throw new InvalidDataException("DevHub returned an invalid project ID.");
        return value;
    }
    private static string RequiredString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("DevHub returned incomplete metadata.");
        return value.GetString()!;
    }

    private sealed record ProjectListEntry(long Id, string Name, bool Archived, string UpdatedAt);
}

// Avoid record-generated ToString(), which would otherwise expose the bearer token in diagnostics.
internal sealed class DevHubConnection(Uri origin, string token)
{
    internal Uri Origin { get; } = origin;
    internal string Token { get; } = token;
}
