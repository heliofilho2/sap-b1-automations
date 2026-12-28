using System.Net;
using System.Text.Json;
using B1.Automations;
using B1.ServiceLayer;

const string Usage = """
    Usage: B1.Automations <rates|job|memos> [--dry-run]

      rates   check and repair today's USD rate in every company
      job     run a critical job with retries and result checks (demo job)
      memos   sync journal entry memos from a CSV file in the first company
    """;

var dryRun = args.Contains("--dry-run");
var command = args.FirstOrDefault(a => !a.StartsWith('-'));

var settings = JsonSerializer.Deserialize<Settings>(
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")),
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

// Secrets come from the environment, never from the file.
var user = Environment.GetEnvironmentVariable("B1_USER") ?? "demo";
var password = Environment.GetEnvironmentVariable("B1_PASSWORD") ?? "demo";
var webhook = Environment.GetEnvironmentVariable("B1_WEBHOOK");

using var plainHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
INotifier notifier = webhook is null ? new ConsoleNotifier() : new WebhookNotifier(plainHttp, new Uri(webhook));

// One HttpClient per company: each session cookie belongs to a single database.
ServiceLayerClient Connect(string db) => new(
    new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { Timeout = TimeSpan.FromSeconds(60) },
    new ServiceLayerOptions(new Uri(settings.ServiceLayer), db, user, password));

switch (command)
{
    case "rates":
        IRateSource source = settings.FixedRate is { } rate ? new FixedRateSource(rate) : new PtaxRateSource(plainHttp);
        var results = await new RateGuard(source, notifier)
            .RunAsync(settings.Companies.Select(Connect), DateOnly.FromDateTime(DateTime.Today), dryRun);
        Console.WriteLine($"{results.Count(r => r.Status is RateStatus.Ok or RateStatus.Fixed)} of {results.Count} companies ready");
        return results.Any(r => r.Status == RateStatus.Failed) ? 1 : 0;

    case "job":
        var report = await new JobWatchdog(notifier, maxAttempts: 4, firstDelay: TimeSpan.FromSeconds(1))
            .RunAsync(new FlakyDemoJob());
        return report.Succeeded ? 0 : 1;

    case "memos":
        using (var file = File.OpenText(Path.Combine(AppContext.BaseDirectory, "memos.sample.csv")))
        {
            var sync = await new MemoSync(Connect(settings.Companies[0])).RunAsync(MemoSync.ReadCsv(file), dryRun);
            Console.WriteLine($"{sync.Updated} {(dryRun ? "to update" : "updated")}, {sync.AlreadyRight} already right");
            foreach (var error in sync.Errors) Console.WriteLine($"  {error}");
            return sync.Errors.Count == 0 ? 0 : 1;
        }

    default:
        Console.Error.WriteLine(Usage);
        return 2;
}

internal sealed record Settings(string ServiceLayer, string[] Companies, decimal? FixedRate);
