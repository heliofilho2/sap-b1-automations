using System.Net;
using B1.Automations;
using Xunit;

namespace B1.Tests;

public class RateGuardTests
{
    private static readonly DateOnly Day = new(2026, 12, 28);

    /// <summary>A company whose rate starts as given (null = not set) and accepts updates.</summary>
    private static StubHandler Company(string? rate, bool keepsWrites = true) => new((call, body) =>
    {
        if (call.Contains("Set"))
        {
            if (keepsWrites) rate = body.Split("\"Rate\":")[1].Split(',')[0];
            return (HttpStatusCode.NoContent, "");
        }
        return rate is null ? StubHandler.SapError(HttpStatusCode.BadRequest, -4006) : (HttpStatusCode.OK, rate);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("0.0")]
    public async Task Repairs_a_missing_or_zero_rate(string? before)
    {
        var spy = new SpyNotifier();
        var result = await new RateGuard(new FixedRateSource(5.43m), spy).RunAsync([Company(before).Client()], Day, false);
        Assert.Equal(RateStatus.Fixed, result[0].Status);
        Assert.Single(spy.Messages);
    }

    [Fact]
    public async Task Stays_quiet_when_everything_is_fine()
    {
        var spy = new SpyNotifier();
        var sap = Company("5.40");
        await new RateGuard(new FixedRateSource(5.43m), spy).RunAsync([sap.Client()], Day, false);
        Assert.Empty(spy.Messages);
        Assert.DoesNotContain(sap.Calls, c => c.Contains("Set"));
    }

    [Fact]
    public async Task Dry_run_never_writes()
    {
        var sap = Company(null);
        var result = await new RateGuard(new FixedRateSource(5.43m), new SpyNotifier()).RunAsync([sap.Client()], Day, true);
        Assert.Equal(RateStatus.WouldFix, result[0].Status);
        Assert.DoesNotContain(sap.Calls, c => c.Contains("Set"));
    }

    [Fact]
    public async Task Reports_a_write_that_did_not_stay()
    {
        var result = await new RateGuard(new FixedRateSource(5.43m), new SpyNotifier())
            .RunAsync([Company(null, keepsWrites: false).Client()], Day, false);
        Assert.Equal(RateStatus.Failed, result[0].Status);
    }

    [Fact]
    public async Task One_broken_company_does_not_stop_the_others()
    {
        var broken = new StubHandler((_, _) => (HttpStatusCode.InternalServerError, "down"));
        var result = await new RateGuard(new FixedRateSource(5.43m), new SpyNotifier())
            .RunAsync([broken.Client("A"), Company(null).Client("B")], Day, false);
        Assert.Equal(new[] { RateStatus.Failed, RateStatus.Fixed }, result.Select(r => r.Status));
    }
}

public class JobWatchdogTests
{
    private sealed class Job(params Func<int>[] runs) : IWatchedJob
    {
        private int _rows;
        public int Runs { get; private set; }
        public string Name => "job";
        public Task RunAsync(CancellationToken ct) { _rows = runs[Runs++](); return Task.CompletedTask; }
        public Task<int> CountResultsAsync(CancellationToken ct) => Task.FromResult(_rows);
    }

    private readonly List<double> _waits = [];
    private readonly SpyNotifier _spy = new();
    private JobWatchdog Watchdog(int attempts) => new(_spy, attempts, TimeSpan.FromMinutes(1),
        (delay, _) => { _waits.Add(delay.TotalMinutes); return Task.CompletedTask; });

    [Fact]
    public async Task Retries_errors_and_empty_runs_waiting_longer_each_time()
    {
        var report = await Watchdog(4).RunAsync(new Job(() => throw new TimeoutException(), () => 0, () => 7));
        Assert.True(report.Succeeded);
        Assert.Equal(3, report.Attempts);
        Assert.Equal(new[] { 1d, 2d }, _waits);
        Assert.Single(_spy.Messages);
    }

    [Fact]
    public async Task Fails_with_a_reason_when_no_attempt_produces_rows()
    {
        var report = await Watchdog(2).RunAsync(new Job(() => 0, () => 0));
        Assert.False(report.Succeeded);
        Assert.Contains("no rows", report.Error);
        Assert.Contains("FAILED", _spy.Messages.Single());
    }

    private sealed class SlowJob : IWatchedJob
    {
        public int Runs { get; private set; }
        public string Name => "slow";
        public Task RunAsync(CancellationToken ct) { Runs++; throw new TimeoutException(); }
        public Task<int> CountResultsAsync(CancellationToken ct) => Task.FromResult(9);
    }

    [Fact]
    public async Task Does_not_run_twice_when_the_timeout_hid_a_success()
    {
        var job = new SlowJob();
        var report = await Watchdog(3).RunAsync(job);
        Assert.True(report.Succeeded);
        Assert.Equal(1, job.Runs);
    }
}

public class MemoSyncTests
{
    private static StubHandler Entry() => new((call, _) =>
        call.StartsWith("PATCH") ? (HttpStatusCode.NoContent, "")
        : call.Contains("(9)") ? StubHandler.SapError(HttpStatusCode.NotFound, -2028)
        : (HttpStatusCode.OK, """{"JdtNum":1,"Memo":"old","JournalEntryLines":[{"Line_ID":0,"LineMemo":"right"}]}"""));

    [Fact]
    public async Task Sends_only_entries_that_changed()
    {
        var sap = Entry();
        var report = await new MemoSync(sap.Client()).RunAsync([new(1, null, "new"), new(2, 0, "right")], false);
        Assert.Equal(1, report.Updated);
        Assert.Equal(1, report.AlreadyRight);
        Assert.Single(sap.Calls, c => c.StartsWith("PATCH"));
    }

    [Fact]
    public async Task Bad_rows_become_errors_and_the_rest_goes_on()
    {
        var report = await new MemoSync(Entry().Client()).RunAsync(
            [new(9, null, "x"), new(1, 5, "x"), new(2, null, new string('x', 51)), new(3, null, "new")], false);
        Assert.Equal(3, report.Errors.Count);
        Assert.Equal(1, report.Updated);
    }

    [Fact]
    public async Task Dry_run_never_writes()
    {
        var sap = Entry();
        await new MemoSync(sap.Client()).RunAsync([new(1, null, "new")], true);
        Assert.DoesNotContain(sap.Calls, c => c.StartsWith("PATCH"));
    }

    [Fact]
    public void Reads_the_csv()
    {
        var rows = MemoSync.ReadCsv(new StringReader("entry;line;memo\n1;;Header; with separator\n\n2;3;Line")).ToList();
        Assert.Equal(new MemoChange(1, null, "Header; with separator"), rows[0]);
        Assert.Equal(new MemoChange(2, 3, "Line"), rows[1]);
    }

    [Fact]
    public void Says_which_csv_row_is_wrong()
    {
        var error = Assert.Throws<FormatException>(() => MemoSync.ReadCsv(new StringReader("h\n1;;ok\nbroken")).ToList());
        Assert.Contains("row 3", error.Message);
    }
}
