using System.Text.Json;
using B1.ServiceLayer;

namespace B1.Automations;

/// <summary>One line to fix. LineId null means the header memo.</summary>
public sealed record MemoChange(int JournalEntry, int? LineId, string Memo);

public sealed record MemoReport(int Updated, int AlreadyRight, IReadOnlyList<string> Errors);

/// <summary>
/// Brings journal entry memos in line with a list, sending only what is different.
/// Running it twice changes nothing the second time.
/// </summary>
public sealed class MemoSync(ServiceLayerClient company)
{
    public const int MaxMemoLength = 50; // SAP refuses longer memos.

    public async Task<MemoReport> RunAsync(
        IEnumerable<MemoChange> changes, bool dryRun, CancellationToken ct = default)
    {
        int updated = 0, right = 0;
        var errors = new List<string>();

        foreach (var entry in changes.GroupBy(c => c.JournalEntry))
        {
            var path = $"JournalEntries({entry.Key})";
            try
            {
                var current = await company.GetAsync($"{path}?$select=JdtNum,Memo,JournalEntryLines", ct);
                var body = BuildPatch(current, entry);
                if (body.Count == 0) { right++; continue; }
                if (!dryRun) await company.PatchAsync(path, body, ct);
                updated++;
            }
            catch (Exception e) when (e is ServiceLayerException or ArgumentException)
            {
                errors.Add($"entry {entry.Key}: {e.Message}");
            }
        }
        return new(updated, right, errors);
    }

    private static Dictionary<string, object> BuildPatch(JsonElement current, IEnumerable<MemoChange> changes)
    {
        var lines = current.GetProperty("JournalEntryLines").EnumerateArray()
            .ToDictionary(l => l.GetProperty("Line_ID").GetInt32(), l => l.GetProperty("LineMemo").GetString());
        var body = new Dictionary<string, object>();
        var newLines = new List<object>();

        foreach (var change in changes)
        {
            if (change.Memo.Length > MaxMemoLength)
                throw new ArgumentException($"memo has {change.Memo.Length} characters, the limit is {MaxMemoLength}");

            if (change.LineId is not { } id)
            {
                if (current.GetProperty("Memo").GetString() != change.Memo) body["Memo"] = change.Memo;
            }
            else if (!lines.TryGetValue(id, out var memo))
                throw new ArgumentException($"line {id} does not exist");
            else if (memo != change.Memo)
                newLines.Add(new { Line_ID = id, LineMemo = change.Memo });
        }

        if (newLines.Count > 0) body["JournalEntryLines"] = newLines;
        return body;
    }

    /// <summary>Reads "entry;line;memo". An empty line column means the header.</summary>
    public static IEnumerable<MemoChange> ReadCsv(TextReader reader)
    {
        reader.ReadLine(); // header
        for (var number = 2; reader.ReadLine() is { } row; number++)
        {
            if (string.IsNullOrWhiteSpace(row)) continue;
            var cells = row.Split(';', 3);
            if (cells.Length != 3 || !int.TryParse(cells[0], out var entry))
                throw new FormatException($"row {number}: expected entry;line;memo");
            int? line = null;
            if (cells[1].Trim().Length > 0)
                line = int.TryParse(cells[1], out var id) ? id : throw new FormatException($"row {number}: invalid line");
            yield return new(entry, line, cells[2].Trim());
        }
    }
}
