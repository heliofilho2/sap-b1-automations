using System.Globalization;
using System.Text;
using System.Text.Json;
using B1.ServiceLayer;

namespace B1.Automations;

public interface IRateSource
{
    /// <summary>Last known rate on or before the date, or null when there is none.</summary>
    Task<decimal?> GetAsync(DateOnly date, CancellationToken ct = default);
}

/// <summary>Official USD selling rate (PTAX) from Banco Central do Brasil.</summary>
public sealed class PtaxRateSource(HttpClient http) : IRateSource
{
    private const string Url =
        "https://olinda.bcb.gov.br/olinda/servico/PTAX/versao/v1/odata/" +
        "CotacaoDolarPeriodo(dataInicial=@i,dataFinalCotacao=@f)" +
        "?@i='{0:MM-dd-yyyy}'&@f='{1:MM-dd-yyyy}'&$top=1&$orderby=dataHoraCotacao%20desc&$format=json";

    public async Task<decimal?> GetAsync(DateOnly date, CancellationToken ct = default)
    {
        // There is no PTAX on weekends and holidays, so look back a few days.
        var url = string.Format(CultureInfo.InvariantCulture, Url, date.AddDays(-7), date);
        var json = JsonSerializer.Deserialize<JsonElement>(await http.GetStringAsync(url, ct));
        var rows = json.GetProperty("value");
        return rows.GetArrayLength() == 0 ? null : rows[0].GetProperty("cotacaoVenda").GetDecimal();
    }
}

public sealed class FixedRateSource(decimal? rate) : IRateSource
{
    public Task<decimal?> GetAsync(DateOnly date, CancellationToken ct = default) => Task.FromResult(rate);
}

public enum RateStatus { Ok, Fixed, WouldFix, Failed }

public sealed record RateResult(string Company, RateStatus Status, decimal? Rate, string? Error = null);

/// <summary>
/// Checks the day's exchange rate in every company and repairs the ones that are missing or zero.
/// Without a rate, SAP Business One refuses to open documents in foreign currency.
/// </summary>
public sealed class RateGuard(IRateSource source, INotifier notifier, string currency = "USD")
{
    private const int RateNotSet = -4006;

    public async Task<IReadOnlyList<RateResult>> RunAsync(
        IEnumerable<ServiceLayerClient> companies, DateOnly date, bool dryRun, CancellationToken ct = default)
    {
        var results = new List<RateResult>();
        foreach (var company in companies)
            results.Add(await CheckAsync(company, date, dryRun, ct));

        // Silence means everything is fine: only report when there is something to read.
        if (results.Any(r => r.Status != RateStatus.Ok))
            await notifier.SendAsync(Describe(date, results), ct);
        return results;
    }

    private async Task<RateResult> CheckAsync(
        ServiceLayerClient company, DateOnly date, bool dryRun, CancellationToken ct)
    {
        try
        {
            if (await ReadAsync(company, date, ct) is { } current and > 0)
                return new(company.CompanyDb, RateStatus.Ok, current);

            if (await source.GetAsync(date, ct) is not { } rate || rate <= 0)
                return new(company.CompanyDb, RateStatus.Failed, null, "no rate available from the source");

            if (dryRun) return new(company.CompanyDb, RateStatus.WouldFix, rate);

            await company.PostAsync("SBOBobService_SetCurrencyRate",
                new { Currency = currency, Rate = rate, RateDate = Format(date) }, ct);

            // Trust, but verify: read it back instead of assuming the write worked.
            var saved = await ReadAsync(company, date, ct);
            return saved == rate
                ? new(company.CompanyDb, RateStatus.Fixed, rate)
                : new(company.CompanyDb, RateStatus.Failed, saved, "the rate was sent but did not stay");
        }
        // One broken company must not stop the others.
        catch (Exception e) when (e is ServiceLayerException or HttpRequestException or JsonException
                                  || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new(company.CompanyDb, RateStatus.Failed, null, e.Message);
        }
    }

    private async Task<decimal?> ReadAsync(ServiceLayerClient company, DateOnly date, CancellationToken ct)
    {
        try
        {
            var value = await company.PostAsync("SBOBobService_GetCurrencyRate",
                new { Currency = currency, Date = Format(date) }, ct);
            return value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;
        }
        catch (ServiceLayerException e) when (e.Code == RateNotSet)
        {
            return null;
        }
    }

    private static string Format(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private string Describe(DateOnly date, IEnumerable<RateResult> results)
    {
        var text = new StringBuilder($"{currency} rate for {date:yyyy-MM-dd}");
        foreach (var r in results)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n  {r.Company}: {r.Status}");
            if (r.Rate is { } rate) text.Append(CultureInfo.InvariantCulture, $" ({rate:0.0000})");
            if (r.Error is not null) text.Append($" - {r.Error}");
        }
        return text.ToString();
    }
}
