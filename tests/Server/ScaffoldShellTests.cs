using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Server.Tests;

public class ScaffoldShellTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task ServesBuiltAngularShellAndJavascript()
    {
        var webRoot = Environment.GetEnvironmentVariable("UPS_TEST_WEB_ROOT");
        Assert.False(string.IsNullOrWhiteSpace(webRoot));

        using var host = factory.WithWebHostBuilder(builder => builder.UseWebRoot(webRoot));
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("<title>UPS Label Formatter</title>", html);
        Assert.Contains("<app-root></app-root>", html);
        var script = Assert.Single(Directory.GetFiles(webRoot, "main-*.js"));
        using var scriptResponse = await client.GetAsync("/" + Path.GetFileName(script));
        scriptResponse.EnsureSuccessStatusCode();
        Assert.Equal("text/javascript", scriptResponse.Content.Headers.ContentType?.MediaType);
    }
}
