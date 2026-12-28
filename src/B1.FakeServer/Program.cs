// A tiny stand-in for the SAP Business One Service Layer, so the automations run without SAP.
// Only the endpoints this repository uses. In memory: every restart brings the demo problems back.
using System.Collections.Concurrent;
using System.Text.Json;

var app = WebApplication.CreateBuilder(args).Build();
var sessions = new ConcurrentDictionary<string, string>();
var rates = new ConcurrentDictionary<(string Db, string Currency, string Date), decimal>();
var entries = new ConcurrentDictionary<int, Entry>
{
    [101] = new("NF 4501", new() { [0] = "frete", [1] = "frete" }),
    [102] = new("Fees", new() { [0] = "Bank fee, December", [1] = "" }),
};

// DEMO_BR has today's rate, DEMO_US has none and DEMO_MX has zero.
var today = DateTime.Today.ToString("yyyyMMdd");
rates[("DEMO_BR", "USD", today)] = 5.4321m;
rates[("DEMO_MX", "USD", today)] = 0m;

var api = app.MapGroup("/b1s/v1");

api.MapPost("/Login", (JsonElement body, HttpContext http) =>
{
    if (body.GetProperty("Password").GetString() != "demo")
        return Error(401, -304, "Fail to get DB Credentials from SLD");
    var id = Guid.NewGuid().ToString();
    sessions[id] = body.GetProperty("CompanyDB").GetString()!;
    http.Response.Cookies.Append("B1SESSION", id, new CookieOptions { Path = "/b1s", HttpOnly = true });
    return Results.Json(new { SessionId = id, SessionTimeout = 30 });
});

api.MapPost("/SBOBobService_GetCurrencyRate", (JsonElement body, HttpContext http) =>
    Company(http) is not { } db ? Expired()
    : rates.TryGetValue((db, Text(body, "Currency"), Text(body, "Date")), out var rate) ? Results.Json(rate)
    : Error(400, -4006, "Update the exchange rate"));

api.MapPost("/SBOBobService_SetCurrencyRate", (JsonElement body, HttpContext http) =>
{
    if (Company(http) is not { } db) return Expired();
    rates[(db, Text(body, "Currency"), Text(body, "RateDate"))] = body.GetProperty("Rate").GetDecimal();
    return Results.NoContent();
});

api.MapGet("/JournalEntries({id:int})", (int id, HttpContext http) =>
    Company(http) is null ? Expired()
    : !entries.TryGetValue(id, out var e) ? Error(404, -2028, "No matching records found (ODBC -2028)")
    : Results.Json(new Dictionary<string, object>
    {
        ["JdtNum"] = id,
        ["Memo"] = e.Memo,
        ["JournalEntryLines"] = e.Lines.Select(l => new Dictionary<string, object> { ["Line_ID"] = l.Key, ["LineMemo"] = l.Value }),
    }));

api.MapPatch("/JournalEntries({id:int})", (int id, JsonElement body, HttpContext http) =>
{
    if (Company(http) is null) return Expired();
    if (!entries.TryGetValue(id, out var e)) return Error(404, -2028, "No matching records found (ODBC -2028)");
    if (body.TryGetProperty("Memo", out var memo)) entries[id] = e = e with { Memo = memo.GetString()! };
    if (body.TryGetProperty("JournalEntryLines", out var lines))
        foreach (var line in lines.EnumerateArray())
            e.Lines[line.GetProperty("Line_ID").GetInt32()] = line.GetProperty("LineMemo").GetString()!;
    return Results.NoContent();
});

app.Run("http://localhost:50000");

string? Company(HttpContext http) =>
    http.Request.Cookies["B1SESSION"] is { } id && sessions.TryGetValue(id, out var db) ? db : null;

static string Text(JsonElement body, string name) => body.GetProperty(name).GetString()!;
static IResult Expired() => Error(401, 301, "Invalid session or session already timeout.");
static IResult Error(int status, int code, string message) =>
    Results.Json(new { error = new { code, message = new { lang = "en-us", value = message } } }, statusCode: status);

internal sealed record Entry(string Memo, SortedDictionary<int, string> Lines);
