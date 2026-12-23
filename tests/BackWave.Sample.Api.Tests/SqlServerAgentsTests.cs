using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BackWave.Sample.Api.Tests;

[Trait("Category", "SqlServer")]
public sealed class SqlServerAgentsTests(SqlServerAgentsTests.SqlServerSample sample) : IClassFixture<SqlServerAgentsTests.SqlServerSample>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    public sealed class SqlServerSample : WebApplicationFactory<Program>
    {
        private static readonly string ConnectionString =
            Environment.GetEnvironmentVariable("BACKWAVE_SAMPLE_SQLSERVER_DSN")
            ?? "Server=127.0.0.1,14330;Database=backwave_sample_test;User Id=sa;Password=BackWave!Passw0rd;TrustServerCertificate=true";

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseSetting("BackWave:Store", "SqlServer");
            builder.UseSetting("BackWave:SqlServer:ConnectionString", ConnectionString);
        }
    }

    [Fact]
    public async Task AnApprovedRefund_Completes_AndChargesTheRunsHardBudget()
    {
        using var http = sample.CreateClient();
        var run = await StartAsync(http, "/agents/order-follow-up?orderId=ORD-SQL-1&amount=120");
        var waiting = await UntilStatusAsync(http, run, "Waiting");
        var hash = waiting.GetProperty("wait").GetProperty("approval").GetProperty("actionHash").GetString();

        var approved = await http.PostAsync($"/agents/runs/{run}/approve?approver=bob&actionHash={Uri.EscapeDataString(hash!)}", null);

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal("Posted", (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetString());
        var completed = await UntilStatusAsync(http, run, "Completed");
        Assert.StartsWith("refunded 120.00 as ", completed.GetProperty("state").GetProperty("outcome").GetString());
        var budgets = await http.GetFromJsonAsync<JsonElement>($"/agents/runs/{run}/budgets");
        var budget = Assert.Single(budgets.EnumerateArray(), b => b.GetProperty("unit").GetString() == "usd-cents");
        Assert.Equal(12_000, budget.GetProperty("consumed").GetInt64());
        Assert.Equal(0, budget.GetProperty("reserved").GetInt64());
    }

    [Fact]
    public async Task ACancelOfTheWaitingExecution_EndsTheRunCancelled()
    {
        using var http = sample.CreateClient();
        var run = await StartAsync(http, "/agents/order-follow-up?orderId=ORD-SQL-2&amount=120");
        var waiting = await UntilStatusAsync(http, run, "Waiting");
        var execution = waiting.GetProperty("wait").GetProperty("executionId").GetGuid();

        var cancelled = await http.PostAsync($"/agents/executions/{execution}/controls/Cancel?reason=order%20returned", null);

        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(JsonValueKind.String, (await cancelled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("controlId").ValueKind);
        await UntilStatusAsync(http, run, "Cancelled");
    }

    [Fact]
    public async Task ABrief_FansOutItsSearches_AndCompletes()
    {
        using var http = sample.CreateClient();
        var run = await StartAsync(http, "/agents/brief?subject=durable%20queues");

        var completed = await UntilStatusAsync(http, run, "Completed");

        Assert.StartsWith("durable queues: ", completed.GetProperty("state").GetProperty("brief").GetString());
    }

    [Fact]
    public async Task AShipmentWatch_RollsOverIntoANewSegment_AndCompletes()
    {
        using var http = sample.CreateClient();
        var run = await StartAsync(http, "/agents/shipment-watch?parcel=PCL-SQL-1&checks=12&every=1");

        var completed = await UntilStatusAsync(http, run, "Completed");

        Assert.True(completed.GetProperty("segments").GetArrayLength() == 2, $"12 checks at 10 nodes a segment make 2 segments: {completed}");
    }

    private static async Task<Guid> StartAsync(HttpClient http, string path)
    {
        var started = await http.PostAsync(path, null);
        var body = await started.Content.ReadAsStringAsync();
        Assert.True(started.StatusCode == HttpStatusCode.OK, $"POST {path} answered {(int)started.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("runId").GetGuid();
    }

    private static async Task<JsonElement> UntilStatusAsync(HttpClient http, Guid run, string status)
    {
        var deadline = DateTime.UtcNow + Deadline;
        while (true)
        {
            var read = await http.GetFromJsonAsync<JsonElement>($"/agents/runs/{run}");
            var now = read.GetProperty("status").GetString();
            if (now == status)
            {
                return read;
            }
            Assert.False(now is "Completed" or "Failed" or "Cancelled" or "Drained", $"The run ended {now}, not {status}: {read}");
            Assert.True(DateTime.UtcNow < deadline, $"The run is still {now}, not {status}, after {Deadline.TotalSeconds} s: {read}");
            await Task.Delay(100);
        }
    }
}
