using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace OrderService.Tests;

public class EndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public EndpointTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_returns_200_and_status()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"status\":\"healthy\"}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Version_defaults_to_dev()
    {
        Environment.SetEnvironmentVariable("APP_VERSION", null);

        Assert.Equal("dev", await _client.GetStringAsync("/version"));
    }

    [Fact]
    public async Task Version_reads_APP_VERSION()
    {
        Environment.SetEnvironmentVariable("APP_VERSION", "1.2.3");
        try
        {
            Assert.Equal("1.2.3", await _client.GetStringAsync("/version"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APP_VERSION", null);
        }
    }
}
