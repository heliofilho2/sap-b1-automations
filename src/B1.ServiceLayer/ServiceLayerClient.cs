using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace B1.ServiceLayer;

public sealed record ServiceLayerOptions(Uri BaseUrl, string CompanyDb, string UserName, string Password);

/// <summary>Error returned by the Service Layer, with the SAP code (for example -4006).</summary>
public sealed class ServiceLayerException(HttpStatusCode status, int code, string message)
    : Exception($"SAP {code}: {message}")
{
    public HttpStatusCode Status { get; } = status;
    public int Code { get; } = code;
}

/// <summary>
/// Small client for the SAP Business One Service Layer.
/// Logs in on first use, logs in again once when the session expires, and follows result pages.
/// The HttpClient must keep cookies, because the session lives in B1SESSION.
/// </summary>
public sealed class ServiceLayerClient(HttpClient http, ServiceLayerOptions options)
{
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private int _session; // 0 = no session; goes up on every login

    public string CompanyDb => options.CompanyDb;

    public async Task<JsonElement> GetAsync(string path, CancellationToken ct = default) =>
        await ReadAsync(await SendAsync(HttpMethod.Get, path, null, ct), ct);

    public async Task<JsonElement> PostAsync(string path, object? body, CancellationToken ct = default) =>
        await ReadAsync(await SendAsync(HttpMethod.Post, path, body, ct), ct);

    public async Task PatchAsync(string path, object body, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Patch, path, body, ct)).Dispose();

    /// <summary>Reads a whole collection, page by page, without loading it all in memory.</summary>
    public async IAsyncEnumerable<JsonElement> ListAsync(
        string path, [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (string? next = path; next is not null;)
        {
            var page = await GetAsync(next, ct);
            foreach (var item in page.GetProperty("value").EnumerateArray())
                yield return item;

            // v1 answers "odata.nextLink"; v2 answers "@odata.nextLink".
            next = page.TryGetProperty("odata.nextLink", out var link) ||
                   page.TryGetProperty("@odata.nextLink", out link)
                ? link.GetString()
                : null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var session = await EnsureLoginAsync(ct);
            using var request = new HttpRequestMessage(method, new Uri(options.BaseUrl, path));
            if (body is not null)
            {
                // PropertyNamingPolicy null: SAP field names are PascalCase and case-sensitive.
                request.Content = JsonContent.Create(body, options: JsonOptions);
            }

            var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return response;

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
            {
                response.Dispose();
                Interlocked.CompareExchange(ref _session, 0, session);
                continue;
            }

            using (response) throw await ToExceptionAsync(response, ct);
        }
    }

    private async Task<int> EnsureLoginAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _session) is var current and not 0) return current;

        await _loginLock.WaitAsync(ct);
        try
        {
            if (_session != 0) return _session;
            var credentials = new { CompanyDB = options.CompanyDb, options.UserName, options.Password };
            using var response = await http.PostAsJsonAsync(
                new Uri(options.BaseUrl, "Login"), credentials, JsonOptions, ct);
            if (!response.IsSuccessStatusCode) throw await ToExceptionAsync(response, ct);
            return _session = ++_loginCount;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private int _loginCount;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = null };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }
    }

    private static async Task<ServiceLayerException> ToExceptionAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            var error = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("error");
            var code = error.GetProperty("code");
            var message = error.GetProperty("message");
            return new ServiceLayerException(
                response.StatusCode,
                code.ValueKind == JsonValueKind.Number ? code.GetInt32() : int.Parse(code.GetString()!),
                (message.ValueKind == JsonValueKind.Object ? message.GetProperty("value") : message).GetString()!);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return new ServiceLayerException(response.StatusCode, 0, $"HTTP {(int)response.StatusCode}");
        }
    }
}
