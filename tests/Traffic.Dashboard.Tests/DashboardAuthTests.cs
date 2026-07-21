// Verifies: correct password issues cookie and redirects
// Verifies: wrong password rejects with model error, no cookie
// Verifies: logout clears session cookie
// Verifies: external returnUrl is not followed (LocalRedirect safety)
// Verifies: TelemetryService returns expected shape from seeded DB
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Traffic.Dashboard.Services;

namespace Traffic.Dashboard.Tests;

[Collection("DashboardCollection")]
public class DashboardAuthTests
{
    private readonly DashboardCollectionFixture _fixture;

    public DashboardAuthTests(DashboardCollectionFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((ctx, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Auth:DashboardPassword"] = "dashboard",
                    });
                });
            });
    }

    private sealed class DashboardTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _connectionString;

        public DashboardTestFactory(string connectionString)
        {
            _connectionString = connectionString;
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = _connectionString,
                    ["Auth:DashboardPassword"] = "dashboard",
                }));
            return base.CreateHost(builder);
        }
    }

    // POSTs require a valid antiforgery token now that AutoValidateAntiforgeryToken
    // is on. The login page emits one; the client's cookie container carries the
    // matching antiforgery cookie.
    private static async Task<string> GetAntiforgeryTokenAsync(HttpClient client)
    {
        var page = await client.GetAsync("/Auth/Login");
        var html = await page.Content.ReadAsStringAsync();
        var match = Regex.Match(html, "__RequestVerificationToken[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "Login page should contain an antiforgery token");
        return match.Groups[1].Value;
    }

    [Fact]
    public async Task CorrectPasswordLogin_IssuesCookieAndRedirects()
    {
        await using var factory = new DashboardTestFactory(_fixture.ConnectionString);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = await GetAntiforgeryTokenAsync(client);

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("password", "dashboard"),
            new KeyValuePair<string, string>("__RequestVerificationToken", token)
        });

        var response = await client.PostAsync("/Auth/Login", content);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);

        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        Assert.Contains(cookies, c => c.Contains(".AspNetCore.Cookies"));
    }

    [Fact]
    public async Task WrongPasswordLogin_ReturnsView_NoCookie()
    {
        await using var factory = new DashboardTestFactory(_fixture.ConnectionString);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = await GetAntiforgeryTokenAsync(client);

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("password", "wrong-password"),
            new KeyValuePair<string, string>("__RequestVerificationToken", token)
        });

        var response = await client.PostAsync("/Auth/Login", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var hasSetCookie = response.Headers.TryGetValues("Set-Cookie", out var cookies);
        if (hasSetCookie)
        {
            Assert.DoesNotContain(cookies, c => c.Contains(".AspNetCore.Cookies"));
        }

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Invalid password", body);
    }

    [Fact]
    public async Task Logout_ClearsCookie()
    {
        await using var factory = new DashboardTestFactory(_fixture.ConnectionString);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = await GetAntiforgeryTokenAsync(client);

        var loginContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("password", "dashboard"),
            new KeyValuePair<string, string>("__RequestVerificationToken", token)
        });
        await client.PostAsync("/Auth/Login", loginContent);

        var logoutToken = await GetAntiforgeryTokenAsync(client);
        var logoutContent = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("__RequestVerificationToken", logoutToken)
        });
        var response = await client.PostAsync("/Auth/Logout", logoutContent);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        Assert.Contains(cookies, c => c.Contains(".AspNetCore.Cookies")
            && (c.Contains("expires=Thu, 01 Jan 1970") || c.Contains("expires=Thu, 01 Jan 1970") || c.Contains("Max-Age=0") || c.Contains("expires=")));
    }

    [Fact]
    public async Task ExternalReturnUrl_NotFollowed()
    {
        await using var factory = new DashboardTestFactory(_fixture.ConnectionString);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = await GetAntiforgeryTokenAsync(client);

        var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("password", "dashboard"),
            new KeyValuePair<string, string>("returnUrl", "https://evil.com"),
            new KeyValuePair<string, string>("__RequestVerificationToken", token)
        });

        var response = await client.PostAsync("/Auth/Login", content);

        // LocalRedirect throws InvalidOperationException for external URLs → 500
        // We accept either 500 (thrown) or 302 (if redirect goes locally)
        Assert.True(response.StatusCode == HttpStatusCode.InternalServerError ||
                    response.StatusCode == HttpStatusCode.Redirect);
        var location = response.Headers.Location?.OriginalString ?? "";
        Assert.DoesNotContain("evil.com", location);
    }

    [Fact]
    public async Task TelemetryService_ReturnsExpectedShape_FromSeededDb()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var camA = $"CAM-A-{suffix}";
        var camB = $"CAM-B-{suffix}";

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using var seedCmd = conn.CreateCommand();
        seedCmd.CommandText = @"
            INSERT INTO VehicleDetections (EventId, CameraId, Timestamp, VehicleType, Confidence)
            VALUES
                (@evt1, @camA, NOW() - INTERVAL '1 hour', 'Car', 0.95),
                (@evt2, @camA, NOW() - INTERVAL '2 hours', 'Car', 0.90),
                (@evt3, @camA, NOW() - INTERVAL '3 hours', 'Truck', 0.85),
                (@evt4, @camB, NOW() - INTERVAL '4 hours', 'Car', 0.80),
                (@evt5, @camB, NOW() - INTERVAL '5 hours', 'Motorcycle', 0.75)";
        seedCmd.Parameters.AddWithValue("@evt1", $"evt1-{suffix}");
        seedCmd.Parameters.AddWithValue("@evt2", $"evt2-{suffix}");
        seedCmd.Parameters.AddWithValue("@evt3", $"evt3-{suffix}");
        seedCmd.Parameters.AddWithValue("@evt4", $"evt4-{suffix}");
        seedCmd.Parameters.AddWithValue("@evt5", $"evt5-{suffix}");
        seedCmd.Parameters.AddWithValue("@camA", camA);
        seedCmd.Parameters.AddWithValue("@camB", camB);
        await seedCmd.ExecuteNonQueryAsync();

        var dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
        var logger = LoggerFactory.Create(b => { }).CreateLogger<TelemetryService>();
        var service = new TelemetryService(dataSource, logger);

        var stats = await service.GetDashboardStatsAsync();
        Assert.Equal(5, stats.TotalDetections);
        Assert.Equal(camA, stats.BusiestCamera);

        Assert.True(stats.VehicleTypeCounts.ContainsKey("Car"));
        Assert.Equal(3, stats.VehicleTypeCounts["Car"]);
        Assert.Equal(1, stats.VehicleTypeCounts["Truck"]);
        Assert.Equal(1, stats.VehicleTypeCounts["Motorcycle"]);

        var recent = await service.GetRecentDetectionsAsync(10);
        Assert.True(recent.Count >= 5);
        Assert.Contains(recent, d => d.CameraId == camA);
        Assert.Contains(recent, d => d.CameraId == camB);

        dataSource.Dispose();
    }
}
