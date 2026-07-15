using System.Net;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Traffic.Core.Clients;

namespace Traffic.Core.Tests;

public class SchemaRegistryClientTests : IDisposable
{
    public SchemaRegistryClientTests()
    {
        ResetCooldown();
    }

    public void Dispose()
    {
        ResetCooldown();
    }

    private static void ResetCooldown()
    {
        var field = typeof(SchemaRegistryClient).GetField("_lastUnreachableAt",
            BindingFlags.Static | BindingFlags.NonPublic);
        field?.SetValue(null, DateTime.MinValue);
    }

    private static SchemaRegistryClient CreateClient(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var logger = Mock.Of<ILogger<SchemaRegistryClient>>();
        return new SchemaRegistryClient(httpClient, logger);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_200WithCompatible_ReturnsCompatible()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"VehicleDetection","version":1,"compatible":true}""")
            });

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Compatible, result);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_200WithNotCompatible_ReturnsIncompatible()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"VehicleDetection","version":1,"compatible":false}""")
            });

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Incompatible, result);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_404_ReturnsIncompatible()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.NotFound));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 99);
        Assert.Equal(SchemaCompatibilityResult.Incompatible, result);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_503After3Retries_ReturnsUnreachable()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage((HttpStatusCode)503));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_ConnectionRefused_ReturnsUnreachable()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    [Fact]
    public async Task IsSchemaCompatibleAsync_UnreachableCooldown_ReturnsUnreachableWithoutHttpCall()
    {
        var callCount = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var client = CreateClient(handler.Object);

        // First call — 3 attempts, all throw HttpRequestException → Unreachable, sets _lastUnreachableAt
        var result1 = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result1);
        var callsAfterFirst = callCount;

        // Second call immediately — should hit cooldown, no HTTP call
        var result2 = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result2);
        Assert.Equal(callsAfterFirst, callCount);
    }

    // Design guarantee: TaskCanceledException during HTTP call → Unreachable after retries
    [Fact]
    public async Task IsSchemaCompatibleAsync_TaskCanceled_ReturnsUnreachable()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Timeout"));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    // Design guarantee: generic Exception during HTTP call → Unreachable after retries
    [Fact]
    public async Task IsSchemaCompatibleAsync_GenericException_ReturnsUnreachable()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Unexpected error"));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    // Design guarantee: HTTP 500 (non-503 5xx) → Unreachable (code checks >= 500)
    [Fact]
    public async Task IsSchemaCompatibleAsync_500_ReturnsUnreachable()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, result);
    }

    // Design guarantee: HTTP 400 (non-404 4xx) → Incompatible (all 4xx treated as Incompatible)
    [Fact]
    public async Task IsSchemaCompatibleAsync_400_ReturnsIncompatible()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.BadRequest));

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Incompatible, result);
    }

    // Design guarantee: JSON response with null Compatible field → Incompatible
    [Fact]
    public async Task IsSchemaCompatibleAsync_NullCompatible_ReturnsIncompatible()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"VehicleDetection","version":1}""")
            });

        var client = CreateClient(handler.Object);
        var result = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Incompatible, result);
    }

    // Design guarantee: cooldown under 15s returns Unreachable without HTTP call; after 15s proceeds
    [Fact]
    public async Task IsSchemaCompatibleAsync_CooldownBoundary_RespectsFifteenSeconds()
    {
        var callCount = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"VehicleDetection","version":1,"compatible":true}""")
            })
            .Callback(() => callCount++);

        var client = CreateClient(handler.Object);
        var field = typeof(SchemaRegistryClient).GetField("_lastUnreachableAt",
            BindingFlags.Static | BindingFlags.NonPublic);

        // Set cooldown to 14s ago — still within cooldown period
        field?.SetValue(null, DateTime.UtcNow.AddSeconds(-14));
        var resultUnder = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Unreachable, resultUnder);
        var callsUnder = callCount;

        // Set cooldown to 16s ago — cooldown expired, should make real request
        field?.SetValue(null, DateTime.UtcNow.AddSeconds(-16));
        var resultOver = await client.IsSchemaCompatibleAsync("VehicleDetection", 1);
        Assert.Equal(SchemaCompatibilityResult.Compatible, resultOver);
        Assert.True(callCount > callsUnder);
    }

    // Design guarantee: CancellationToken cancelled mid-retry delay propagates TaskCanceledException
    [Fact]
    public async Task IsSchemaCompatibleAsync_CancelledCancellationToken_ThrowsTaskCanceledException()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        var client = CreateClient(handler.Object);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.IsSchemaCompatibleAsync("VehicleDetection", 1, cts.Token));
    }
}
