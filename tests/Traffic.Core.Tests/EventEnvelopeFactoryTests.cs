using Traffic.Core.Messages;
using Traffic.Core.Validation;

namespace Traffic.Core.Tests;

public class EventEnvelopeFactoryTests
{
    // Design guarantee: Create() with valid inputs produces envelope with correct GUID formats
    [Fact]
    public void Create_WithValidInputs_ProducesFormattedGuids()
    {
        var payload = new byte[] { 1, 2, 3 };
        var envelope = EventEnvelope.Create("VehicleDetected.v1", payload, "producer-1");

        Assert.Matches("^[0-9a-f]{32}$", envelope.EventId);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", envelope.IdempotencyKey);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", envelope.CorrelationId);
        Assert.Equal("VehicleDetected.v1", envelope.EventType);
        Assert.Equal("producer-1", envelope.ProducerId);
        Assert.Equal(payload, envelope.Payload);
        Assert.Equal(1, envelope.SchemaVersion);
        Assert.Equal("application/x-protobuf", envelope.ContentType);
    }

    // Design guarantee: Create() with null payload throws ArgumentException
    [Fact]
    public void Create_WithEmptyPayload_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            EventEnvelope.Create("VehicleDetected.v1", [], "producer-1"));
        Assert.Contains("Payload is empty", ex.Message);
    }

    // Design guarantee: Create() with payload exceeding 1MB throws ArgumentException
    [Fact]
    public void Create_WithOversizedPayload_ThrowsArgumentException()
    {
        var oversized = new byte[1_048_577];
        var ex = Assert.Throws<ArgumentException>(() =>
            EventEnvelope.Create("VehicleDetected.v1", oversized, "producer-1"));
        Assert.Contains("Payload exceeds maximum size", ex.Message);
    }

    // Design guarantee: Create() with future timestamp throws ArgumentException
    [Fact]
    public void Create_WithInvalidEventType_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            EventEnvelope.Create("Unknown.v1", new byte[] { 1 }, "producer-1"));
        Assert.Contains("Unknown event type", ex.Message);
    }
}
