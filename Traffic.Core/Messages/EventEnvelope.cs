using Traffic.Core.Enums;
using Traffic.Core.Validation;

namespace Traffic.Core.Messages
{
    public sealed record EventEnvelope
    {
        public required string EventType { get; init; }
        public required string EventId { get; init; }
        public required string IdempotencyKey { get; init; }
        public required string ProducerId { get; init; }
        public required string CorrelationId { get; init; }
        public int SchemaVersion { get; init; } = VersionInfo.CurrentSchemaVersion;
        public required DateTime OccurredAt { get; init; }
        public required byte[] Payload { get; init; }
        public string ContentType { get; init; } = ContentTypes.Protobuf;

        public static EventEnvelope Create(string eventType, byte[] payload, string producerId)
        {
            var envelope = new EventEnvelope
            {
                EventType = eventType,
                EventId = Guid.NewGuid().ToString("N"),
                IdempotencyKey = Guid.NewGuid().ToString("D"),
                ProducerId = producerId,
                CorrelationId = Guid.NewGuid().ToString("D"),
                OccurredAt = DateTime.UtcNow,
                Payload = payload,
                ContentType = ContentTypes.Protobuf
            };

            var (isValid, error) = EnvelopeValidator.Validate(envelope);
            if (!isValid)
            {
                throw new ArgumentException($"Invalid envelope: {error}", nameof(envelope));
            }

            return envelope;
        }
    }
}
