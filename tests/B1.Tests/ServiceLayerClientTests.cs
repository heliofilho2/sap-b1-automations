using System.Net;
using B1.ServiceLayer;
using Xunit;

namespace B1.Tests;

public class ServiceLayerClientTests
{
    [Fact]
    public async Task Logs_in_once_for_many_calls()
    {
        var sap = new StubHandler((_, _) => (HttpStatusCode.OK, "{}"));
        var client = sap.Client();
        await client.GetAsync("Items");
        await client.GetAsync("Items");
        Assert.Equal(new[] { "POST Login", "GET Items", "GET Items" }, sap.Calls);
    }

    [Fact]
    public async Task Logs_in_again_when_the_session_expires()
    {
        var expired = true;
        var sap = new StubHandler((_, _) =>
        {
            if (!expired) return (HttpStatusCode.OK, "{}");
            expired = false;
            return StubHandler.SapError(HttpStatusCode.Unauthorized, 301);
        });
        await sap.Client().GetAsync("Items");
        Assert.Equal(new[] { "POST Login", "GET Items", "POST Login", "GET Items" }, sap.Calls);
    }

    [Fact]
    public async Task Gives_up_when_the_new_session_is_refused_too()
    {
        var sap = new StubHandler((_, _) => StubHandler.SapError(HttpStatusCode.Unauthorized, 301));
        var error = await Assert.ThrowsAsync<ServiceLayerException>(() => sap.Client().GetAsync("Items"));
        Assert.Equal(301, error.Code);
        Assert.Equal(4, sap.Calls.Count);
    }

    [Fact]
    public async Task Follows_every_page()
    {
        var sap = new StubHandler((call, _) => (HttpStatusCode.OK, call == "GET Items"
            ? """{"value":[1,2],"odata.nextLink":"Items?$skip=2"}"""
            : """{"value":[3]}"""));
        var items = new List<int>();
        await foreach (var item in sap.Client().ListAsync("Items")) items.Add(item.GetInt32());
        Assert.Equal(new[] { 1, 2, 3 }, items);
    }

    [Fact]
    public async Task Survives_an_error_that_is_not_json()
    {
        var sap = new StubHandler((_, _) => (HttpStatusCode.BadGateway, "<html>proxy</html>"));
        var error = await Assert.ThrowsAsync<ServiceLayerException>(() => sap.Client().GetAsync("Items"));
        Assert.Equal(HttpStatusCode.BadGateway, error.Status);
    }
}
