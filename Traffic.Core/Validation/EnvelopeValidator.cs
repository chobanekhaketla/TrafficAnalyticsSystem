using Traffic.Core.Messages;

namespace Traffic.Core.Validation;

public static class EnvelopeValidator
{
    private const int MaxPayloadSizeBytes = 1_048_576; // 1 MB

    public static readonly IReadOnlySet<string> KnownEventTypes =
        new HashSet<string>(["VehicleDetected.v1"]);

    public static (bool IsValid, string? Error) Validate(EventEnvelope envelope)
    {
        if (envelope.Payload == null || envelope.Payload.Length == 0)
        {
            return (false, "Payload is empty.");
        }

        if (envelope.Payload.Length > MaxPayloadSizeBytes)
        {
            return (false, $"Payload exceeds maximum size of {MaxPayloadSizeBytes} bytes.");
        }

        if (envelope.OccurredAt > DateTime.UtcNow.AddMinutes(5))
        {
            return (false, "OccurredAt timestamp is in the future (beyond 5-minute tolerance).");
        }

        if (!KnownEventTypes.Contains(envelope.EventType))
        {
            return (false, $"Unknown event type '{envelope.EventType}'.");
        }

        return (true, null);
    }
}
