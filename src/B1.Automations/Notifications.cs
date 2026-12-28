using System.Net.Http.Json;

namespace B1.Automations;

public interface INotifier
{
    Task SendAsync(string message, CancellationToken ct = default);
}

public sealed class ConsoleNotifier : INotifier
{
    public Task SendAsync(string message, CancellationToken ct = default)
    {
        Console.WriteLine(message);
        return Task.CompletedTask;
    }
}

/// <summary>Posts {"text": "..."} to an incoming webhook (Slack, Teams and Google Chat accept this shape).</summary>
public sealed class WebhookNotifier(HttpClient http, Uri url) : INotifier
{
    public async Task SendAsync(string message, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(url, new { text = message }, ct);
        response.EnsureSuccessStatusCode();
    }
}
