using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BackWave.Sample.Api.Tests;

public sealed class ExecutionControlEndpointTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task AnExecutionWithNoJob_TakesTheControl_OnlyWithTheRunIdOfARunThatExists()
    {
        using var http = factory.WithWebHostBuilder(host => host.UseSetting("BackWave:Store", "InMemory")).CreateClient();
        var started = await http.PostAsync("/agents/research", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetGuid();
        var execution = Guid.NewGuid();

        var withoutRun = await http.PostAsync($"/agents/executions/{execution}/controls/Drain", null);
        Assert.Equal(HttpStatusCode.BadRequest, withoutRun.StatusCode);
        Assert.Contains("set AgentControlRequest.RunId", await withoutRun.Content.ReadAsStringAsync());

        var unknownRun = await http.PostAsync($"/agents/executions/{execution}/controls/Drain?runId={Guid.NewGuid()}", null);
        Assert.Equal(HttpStatusCode.BadRequest, unknownRun.StatusCode);
        Assert.Contains("does not exist", await unknownRun.Content.ReadAsStringAsync());

        var withRun = await http.PostAsync($"/agents/executions/{execution}/controls/Drain?runId={runId}", null);
        Assert.Equal(HttpStatusCode.OK, withRun.StatusCode);
        var controls = await http.GetFromJsonAsync<JsonElement>("/agents/controls");
        Assert.Contains(controls.EnumerateArray(), c => c.GetProperty("scope").GetProperty("value").GetString() == execution.ToString("D"));
    }
}
