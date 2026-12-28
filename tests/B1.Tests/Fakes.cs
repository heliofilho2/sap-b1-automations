using System.Net;
using System.Text;
using B1.Automations;
using B1.ServiceLayer;

namespace B1.Tests;

/// <summary>Answers requests with a function and records them, so tests need no network.</summary>
internal sealed class StubHandler(Func<string, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
{
    public List<string> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var key = $"{request.Method} {Uri.UnescapeDataString(request.RequestUri!.PathAndQuery.Replace("/b1s/v1/", ""))}";
        Calls.Add(key);
        var (status, text) = key == "POST Login" ? (HttpStatusCode.OK, "{}") : answer(key, body);
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    public ServiceLayerClient Client(string db = "TEST") =>
        new(new HttpClient(this), new ServiceLayerOptions(new Uri("http://sap.test/b1s/v1/"), db, "u", "p"));

    public static (HttpStatusCode, string) SapError(HttpStatusCode status, int code) =>
        (status, "{\"error\":{\"code\":" + code + ",\"message\":{\"lang\":\"en-us\",\"value\":\"boom\"}}}");
}

internal sealed class SpyNotifier : INotifier
{
    public List<string> Messages { get; } = [];
    public Task SendAsync(string message, CancellationToken ct = default)
    {
        Messages.Add(message);
        return Task.CompletedTask;
    }
}
