using Traffic.Core.Messages;

namespace Traffic.Core.Tests;

public class EventEnvelopeTests
{
    [Fact]
    public void Create_WithRequiredFields_Succeeds()
    {
        var now = DateTime.UtcNow;
        var envelope = new EventEnvelope
        {
            EventType = "VehicleDetected.v1",
            EventId = Guid.NewGuid().ToString(),
            IdempotencyKey = Guid.NewGuid().ToString(),
            ProducerId = "test",
            CorrelationId = Guid.NewGuid().ToString(),
            OccurredAt = now,
            Payload = [1, 2, 3]
        };

        Assert.Equal("VehicleDetected.v1", envelope.EventType);
        Assert.Equal(now, envelope.OccurredAt, TimeSpan.FromSeconds(1));
        Assert.Equal(1, envelope.SchemaVersion);
        Assert.Equal("application/x-protobuf", envelope.ContentType);
    }

    [Fact]
    public void Defaults_AreCorrect()
    {
        var envelope = new EventEnvelope
        {
            EventType = "test",
            EventId = "id",
            IdempotencyKey = "key",
            ProducerId = "p",
            CorrelationId = "c",
            OccurredAt = DateTime.UtcNow,
            Payload = []
        };

        Assert.Equal(1, envelope.SchemaVersion);
        Assert.Equal("application/x-protobuf", envelope.ContentType);
    }

    [Fact]
    public void Payload_RoundTrip_ByteArray()
    {
        byte[] original = [10, 20, 30, 40, 50];
        var envelope = new EventEnvelope
        {
            EventType = "test",
            EventId = "id",
            IdempotencyKey = "key",
            ProducerId = "p",
            CorrelationId = "c",
            OccurredAt = DateTime.UtcNow,
            Payload = original
        };

        Assert.Equal(original, envelope.Payload);
    }
}
