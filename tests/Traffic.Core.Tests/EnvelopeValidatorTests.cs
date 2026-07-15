using Traffic.Core.Messages;
using Traffic.Core.Validation;

namespace Traffic.Core.Tests;

public class EnvelopeValidatorTests
{
    private static EventEnvelope MakeValid() => new()
    {
        EventType = "VehicleDetected.v1",
        EventId = Guid.NewGuid().ToString(),
        IdempotencyKey = Guid.NewGuid().ToString(),
        ProducerId = "producer-1",
        CorrelationId = Guid.NewGuid().ToString(),
        OccurredAt = DateTime.UtcNow,
        Payload = [1, 2, 3]
    };

    // Design guarantee: empty payload fails validation
    [Fact]
    public void Validate_EmptyPayload_Fails()
    {
        var envelope = MakeValid() with { Payload = [] };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.False(isValid);
        Assert.Contains("empty", error, StringComparison.OrdinalIgnoreCase);
    }

    // Design guarantee: payload > 1MB fails validation
    [Fact]
    public void Validate_PayloadOverOneMb_Fails()
    {
        var envelope = MakeValid() with { Payload = new byte[1_048_577] };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.False(isValid);
        Assert.Contains("exceeds", error, StringComparison.OrdinalIgnoreCase);
    }

    // Design guarantee: payload exactly at 1MB boundary passes (current check is >, not >=)
    [Fact]
    public void Validate_PayloadAtOneMbBoundary_Passes()
    {
        var envelope = MakeValid() with { Payload = new byte[1_048_576] };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.True(isValid);
        Assert.Null(error);
    }

    // Design guarantee: timestamp > 5min in future fails
    [Fact]
    public void Validate_TimestampBeyondFiveMinFuture_Fails()
    {
        var envelope = MakeValid() with { OccurredAt = DateTime.UtcNow.AddMinutes(5).AddSeconds(1) };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.False(isValid);
        Assert.Contains("future", error, StringComparison.OrdinalIgnoreCase);
    }

    // Design guarantee: timestamp exactly at 5-min boundary passes (current check is >, not >=)
    [Fact]
    public void Validate_TimestampAtFiveMinBoundary_Passes()
    {
        var envelope = MakeValid() with { OccurredAt = DateTime.UtcNow.AddMinutes(5) };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.True(isValid);
        Assert.Null(error);
    }

    // Design guarantee: unknown event type fails
    [Fact]
    public void Validate_UnknownEventType_Fails()
    {
        var envelope = MakeValid() with { EventType = "Nonexistent.v1" };
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.False(isValid);
        Assert.Contains("Unknown event type", error);
    }

    // Design guarantee: KnownEventTypes contains exactly "VehicleDetected.v1"
    [Fact]
    public void KnownEventTypes_ContainsExactlyVehicleDetectedV1()
    {
        Assert.Single(EnvelopeValidator.KnownEventTypes);
        Assert.Contains("VehicleDetected.v1", EnvelopeValidator.KnownEventTypes);
    }

    // Design guarantee: fully valid envelope passes
    [Fact]
    public void Validate_ValidEnvelope_Passes()
    {
        var envelope = MakeValid();
        var (isValid, error) = EnvelopeValidator.Validate(envelope);
        Assert.True(isValid);
        Assert.Null(error);
    }
}
