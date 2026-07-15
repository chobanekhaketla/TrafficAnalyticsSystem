using Traffic.Core.Messages;
using Traffic.Core.Serialization;

namespace Traffic.Core.Tests;

public class EventSerializerTests
{
    private static EventEnvelope MakeEnvelope() => new()
    {
        EventType = "VehicleDetected.v1",
        EventId = "e1a2b3c4d5f6a7b8c9d0e1f2a3b4c5d6",
        IdempotencyKey = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d",
        ProducerId = "camera-01",
        CorrelationId = "f1e2d3c4-b5a6-4c7d-8e9f-0a1b2c3d4e5f",
        SchemaVersion = 2,
        OccurredAt = new DateTime(2025, 6, 15, 10, 30, 0, DateTimeKind.Utc),
        Payload = [10, 20, 30, 40],
        ContentType = "application/x-protobuf"
    };

    // Design guarantee: Serialize → Deserialize round-trip preserves all fields
    [Fact]
    public void RoundTrip_PreservesAllFields()
    {
        var original = MakeEnvelope();
        var json = EventSerializer.Serialize(original);
        var deserialized = EventSerializer.Deserialize(json);

        Assert.NotNull(deserialized);
        Assert.Equal(original.EventType, deserialized.EventType);
        Assert.Equal(original.EventId, deserialized.EventId);
        Assert.Equal(original.IdempotencyKey, deserialized.IdempotencyKey);
        Assert.Equal(original.ProducerId, deserialized.ProducerId);
        Assert.Equal(original.CorrelationId, deserialized.CorrelationId);
        Assert.Equal(original.SchemaVersion, deserialized.SchemaVersion);
        Assert.Equal(original.OccurredAt, deserialized.OccurredAt);
        Assert.Equal(original.Payload, deserialized.Payload);
        Assert.Equal(original.ContentType, deserialized.ContentType);
    }

    // Design guarantee: malformed JSON returns null, doesn't throw
    [Fact]
    public void Deserialize_MalformedJson_ReturnsNull()
    {
        var result = EventSerializer.Deserialize("{{{not valid json");
        Assert.Null(result);
    }

    // Design guarantee: JSON missing required properties returns null
    [Fact]
    public void Deserialize_MissingRequiredProperties_ReturnsNull()
    {
        var json = """{"SchemaVersion":1,"ContentType":"application/json"}""";
        var result = EventSerializer.Deserialize(json);
        Assert.Null(result);
    }

    // Design guarantee: case-insensitive property names deserialize correctly
    [Fact]
    public void Deserialize_CaseInsensitivePropertyNames_Succeeds()
    {
        var json = """
        {
            "eventtype": "vehicledetected.v1",
            "eventid": "11111111-2222-3333-4444-555555555555",
            "idempotencykey": "aaaa-bbbb-cccc-dddd",
            "producerid": "cam-01",
            "correlationid": "ffff-gggg-hhhh-iiii",
            "occurredat": "2025-01-01T00:00:00Z",
            "payload": "AQID",
            "contenttype": "application/json"
        }
        """;
        var result = EventSerializer.Deserialize(json);
        Assert.NotNull(result);
        Assert.Equal("vehicledetected.v1", result.EventType);
        Assert.Equal("cam-01", result.ProducerId);
    }
}
