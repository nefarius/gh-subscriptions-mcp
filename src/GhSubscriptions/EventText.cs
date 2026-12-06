using System.Text;
using System.Text.Json;

namespace GhSubscriptions;

public static class EventText
{
    public static string Format(string sessionId, IReadOnlyList<StoredEvent> events)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("sessionId", sessionId);
            writer.WritePropertyName("events");
            writer.WriteStartArray();
            foreach (var item in events)
            {
                writer.WriteStartObject();
                writer.WriteString("id", item.Id);
                writer.WriteString("subscriptionId", item.SubscriptionId);
                writer.WriteString("kind", item.Kind);
                writer.WriteString("summary", item.Summary);
                writer.WriteString("createdAt", item.CreatedAt);
                writer.WritePropertyName("payload");
                try
                {
                    using var payload = JsonDocument.Parse(item.PayloadJson);
                    payload.RootElement.WriteTo(writer);
                }
                catch (JsonException)
                {
                    writer.WriteStringValue(item.PayloadJson);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
