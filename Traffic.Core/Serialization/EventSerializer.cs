using System.Text.Json;
using Traffic.Core.Messages;

namespace Traffic.Core.Serialization;

public static class EventSerializer
{
    private static readonly JsonSerializerOptions DefaultOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string Serialize(EventEnvelope envelope)
    {
        return JsonSerializer.Serialize(envelope, DefaultOptions);
    }

    public static EventEnvelope? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<EventEnvelope>(json, DefaultOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
