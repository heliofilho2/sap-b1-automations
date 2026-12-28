using System.Data.Common;

namespace B1.Automations;

/// <summary>A job that can run without errors and still do nothing, so it also reports what it produced.</summary>
public interface IWatchedJob
{
    string Name { get; }
    Task RunAsync(CancellationToken ct);
    Task<int> CountResultsAsync(CancellationToken ct);
}

public sealed record JobReport(string Job, bool Succeeded, int Attempts, int Rows, string? Error);

/// <summary>
/// Runs a critical job, checks that it really produced rows, waits and tries again when it did not,
/// and tells people only once, at the end.
/// </summary>
public sealed class JobWatchdog(
    INotifier notifier, int maxAttempts, TimeSpan firstDelay, Func<TimeSpan, CancellationToken, Task>? wait = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;

    public async Task<JobReport> RunAsync(IWatchedJob job, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        string? error = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                // A timeout can hide a job that finished: look before running it again.
                var rows = attempt > 1 ? await job.CountResultsAsync(ct) : 0;
                if (rows == 0)
                {
                    await job.RunAsync(ct);
                    rows = await job.CountResultsAsync(ct);
                }

                if (rows > 0)
                {
                    await notifier.SendAsync($"{job.Name}: ok, {rows} rows on attempt {attempt}", ct);
                    return new(job.Name, true, attempt, rows, null);
                }
                error = "finished without errors but produced no rows";
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                error = e.Message;
            }

            // 1x, 2x, 4x... gives a busy server time to breathe.
            if (attempt < maxAttempts) await _wait(firstDelay * Math.Pow(2, attempt - 1), ct);
        }

        await notifier.SendAsync($"{job.Name}: FAILED after {maxAttempts} attempts - {error}", ct);
        return new(job.Name, false, maxAttempts, 0, error);
    }
}

/// <summary>Runs a stored procedure through any ADO.NET driver (HANA, SQL Server).</summary>
public sealed class ProcedureJob(
    string name, Func<DbConnection> connect, string callSql, string countSql, TimeSpan timeout) : IWatchedJob
{
    public string Name => name;

    public Task RunAsync(CancellationToken ct) =>
        ExecuteAsync(callSql, command => command.ExecuteNonQueryAsync(ct), ct);

    public Task<int> CountResultsAsync(CancellationToken ct) =>
        ExecuteAsync(countSql, async command => Convert.ToInt32(await command.ExecuteScalarAsync(ct)), ct);

    private async Task<int> ExecuteAsync(string sql, Func<DbCommand, Task<int>> execute, CancellationToken ct)
    {
        await using var connection = connect();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = (int)timeout.TotalSeconds;
        return await execute(command);
    }
}

/// <summary>Demo job: times out, then runs empty, then works.</summary>
public sealed class FlakyDemoJob : IWatchedJob
{
    private int _runs;
    public string Name => "nightly-margins";

    public Task RunAsync(CancellationToken ct) =>
        ++_runs == 1 ? throw new TimeoutException("statement timed out") : Task.CompletedTask;

    public Task<int> CountResultsAsync(CancellationToken ct) => Task.FromResult(_runs >= 3 ? 1523 : 0);
}
