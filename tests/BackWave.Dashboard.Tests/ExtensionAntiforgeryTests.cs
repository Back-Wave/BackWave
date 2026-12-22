using System.Net;
using System.Text.RegularExpressions;
using BackWave.Monitor;
using BackWave.Operations;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Dashboard.Tests;

/// <summary>
/// An extension guards its write action with its own permission, not one of the four base write
/// permissions. A caller who holds only that permission must get a page whose form carries an
/// antiforgery token, so the POST passes the guard. The base posture stays read-only for everyone else.
/// </summary>
public sealed class ExtensionAntiforgeryTests
{
    private static ValueTask<bool> Allow(HttpContext _) => ValueTask.FromResult(true);
    private static ValueTask<bool> Deny(HttpContext _) => ValueTask.FromResult(false);

    private sealed class ArchiveExtension(Func<HttpContext, ValueTask<bool>> authorizeArchive) : IDashboardExtension
    {
        private int _archived;
        public int Archived => Volatile.Read(ref _archived);

        public IEnumerable<DashboardPageRoute> PageRoutes() =>
        [
            new DashboardPageRoute
            {
                Template = "reports",
                Component = typeof(ReportsPage),
                LoadAsync = async page =>
                {
                    var canArchive = await authorizeArchive(page.Http);
                    return new Dictionary<string, object?>
                    {
                        [nameof(ReportsPage.BasePath)] = page.BasePath,
                        [nameof(ReportsPage.ArchiveActions)] = canArchive ? page.ActionsWithAntiforgery() : null,
                    };
                },
            },
        ];

        public IEnumerable<DashboardActionRoute> ActionRoutes() =>
        [
            new DashboardActionRoute
            {
                Template = "reports/archive",
                Permission = _ => authorizeArchive,
                HandleAsync = action =>
                {
                    Interlocked.Increment(ref _archived);
                    return Task.FromResult(action.BasePath + "/reports");
                },
            },
        ];
    }

    private sealed class ReportsPage : ComponentBase
    {
        [Parameter] public string BasePath { get; set; } = "";
        [Parameter] public DashboardActions? ArchiveActions { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "main");
            builder.AddContent(1, "Reports");
            if (ArchiveActions is { } actions)
            {
                builder.OpenElement(2, "form");
                builder.AddAttribute(3, "method", "post");
                builder.AddAttribute(4, "action", BasePath + "/reports/archive");
                builder.OpenElement(5, "input");
                builder.AddAttribute(6, "type", "hidden");
                builder.AddAttribute(7, "name", actions.AntiforgeryFieldName);
                builder.AddAttribute(8, "value", actions.AntiforgeryToken);
                builder.CloseElement();
                builder.CloseElement();
            }
            builder.CloseElement();
        }
    }

    private static async Task<InMemoryJobStore> StoreWithACancellableJobAsync()
    {
        var store = new InMemoryJobStore();
        await store.EnqueueAsync(
            new NewJob(Guid.NewGuid(), "send-email", "{}"u8.ToArray(), "default", DateTimeOffset.UtcNow),
            now: DateTimeOffset.UtcNow);
        return store;
    }

    private static async Task<(WebApplication App, HttpClient Http)> StartAsync(
        ArchiveExtension extension, BackWaveDashboardOptions options)
    {
        var store = await StoreWithACancellableJobAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new BackWaveMonitor(store, registry: null));
        builder.Services.AddSingleton(new BackWaveOperator(store));
        builder.Services.AddAntiforgery();
        builder.Services.AddSingleton<IDashboardExtension>(extension);

        var app = builder.Build();
        app.UseBackWaveDashboard("/backwave", options);
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    [Fact]
    public async Task NoPermission_PageCarriesNoTokenAndSetsNoCookie_AndThePostIs403()
    {
        var extension = new ArchiveExtension(Deny);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions());
        await using (app)
        {
            var page = await GetPageAsync(http, "/backwave/reports");
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Equal("", page.Token);
            Assert.Equal("", page.Cookie);

            var post = await PostAsync(http, "/backwave/reports/archive", page.Cookie, page.Token);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            Assert.Equal(0, extension.Archived);
        }
    }

    [Fact]
    public async Task BaseWritePermissionOnly_TheExtensionPostIs403()
    {
        var extension = new ArchiveExtension(Deny);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions { AuthorizeCancel = Allow });
        await using (app)
        {
            var jobs = await GetPageAsync(http, "/backwave/jobs");
            Assert.NotEqual("", jobs.Token);

            var post = await PostAsync(http, "/backwave/reports/archive", jobs.Cookie, jobs.Token);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            Assert.Equal(0, extension.Archived);
        }
    }

    [Fact]
    public async Task ExtensionPermissionOnly_PageCarriesAToken_AndThePostWithItPassesTheGuard()
    {
        var extension = new ArchiveExtension(Allow);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions());
        await using (app)
        {
            var page = await GetPageAsync(http, "/backwave/reports");
            Assert.NotEqual("", page.Token);
            Assert.NotEqual("", page.Cookie);

            var post = await PostAsync(http, "/backwave/reports/archive", page.Cookie, page.Token);
            Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
            Assert.Equal("/backwave/reports", post.Headers.Location?.OriginalString);
            Assert.Equal(1, extension.Archived);
        }
    }

    [Fact]
    public async Task ExtensionPermissionOnly_ThePostWithoutAToken_Is400()
    {
        var extension = new ArchiveExtension(Allow);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions());
        await using (app)
        {
            var page = await GetPageAsync(http, "/backwave/reports");

            var post = await PostAsync(http, "/backwave/reports/archive", page.Cookie, token: "");
            Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
            Assert.Equal(0, extension.Archived);
        }
    }

    [Fact]
    public async Task BaseAndExtensionPermissions_ThePostPassesTheGuard()
    {
        var extension = new ArchiveExtension(Allow);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions { AuthorizeCancel = Allow });
        await using (app)
        {
            var page = await GetPageAsync(http, "/backwave/reports");
            Assert.NotEqual("", page.Token);

            var post = await PostAsync(http, "/backwave/reports/archive", page.Cookie, page.Token);
            Assert.Equal(HttpStatusCode.SeeOther, post.StatusCode);
            Assert.Equal(1, extension.Archived);
        }
    }

    [Fact]
    public async Task ViewDenied_BlocksTheExtensionPageAndPost_EvenWithTheExtensionPermission()
    {
        var extension = new ArchiveExtension(Allow);
        var (app, http) = await StartAsync(extension, new BackWaveDashboardOptions { AuthorizeView = Deny });
        await using (app)
        {
            var page = await GetPageAsync(http, "/backwave/reports");
            Assert.Equal(HttpStatusCode.Forbidden, page.Status);
            Assert.Equal("", page.Cookie);

            var post = await PostAsync(http, "/backwave/reports/archive", cookie: "", token: "");
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            Assert.Equal(0, extension.Archived);
        }
    }

    [Fact]
    public async Task BuiltInPage_WithNoBaseWriteGrant_MintsNoTokenAndSetsNoCookie_EvenWithTheExtensionPermission()
    {
        var (app, http) = await StartAsync(new ArchiveExtension(Allow), new BackWaveDashboardOptions());
        await using (app)
        {
            var jobs = await GetPageAsync(http, "/backwave/jobs");
            Assert.Equal(HttpStatusCode.OK, jobs.Status);
            Assert.Equal("", jobs.Token);
            Assert.Equal("", jobs.Cookie);
        }
    }

    [Fact]
    public void ActionsWithAntiforgery_WithoutAntiforgeryServices_ThrowsNamingExtensions()
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        var page = new DashboardPageContext(
            http, new Dictionary<string, string>(), DashboardActions.None, new BackWaveDashboardOptions(), "/backwave");

        var error = Assert.Throws<InvalidOperationException>(() => page.ActionsWithAntiforgery());
        Assert.Contains("AddAntiforgery()", error.Message);
        Assert.Contains("extension", error.Message);
    }

    private static async Task<(HttpStatusCode Status, string Cookie, string Token)> GetPageAsync(HttpClient http, string path)
    {
        var response = await http.GetAsync(path);
        response.Headers.TryGetValues("Set-Cookie", out var setCookies);
        var cookie = (setCookies ?? [])
            .FirstOrDefault(c => c.Contains(".AspNetCore.Antiforgery"))?.Split(';')[0] ?? "";
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        return (response.StatusCode, cookie, token);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient http, string path, string cookie, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (cookie.Length > 0)
        {
            request.Headers.Add("Cookie", cookie);
        }
        request.Content = new FormUrlEncodedContent(token.Length == 0
            ? []
            : [new KeyValuePair<string, string>("__RequestVerificationToken", token)]);
        return http.SendAsync(request);
    }
}
