using System.Text.Json;
using System.Text.Json.Serialization;

namespace Delta.Common.Domain;

public sealed class RiskDecisionJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeof(RiskDecision).IsAssignableFrom(typeToConvert);

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(RiskDecisionJsonConverter<>).MakeGenericType(typeToConvert))!;

    private sealed class RiskDecisionJsonConverter<T> : JsonConverter<T> where T : RiskDecision
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (!root.TryGetProperty("status", out var statusProperty) || statusProperty.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("RiskDecision payload is missing the 'status' discriminator.");
            }

            var status = statusProperty.GetString()?.Trim().Replace('-', '_').ToUpperInvariant();
            return status switch
            {
                "APPROVED" => Cast(new RiskDecision.Approved(
                    root.GetProperty("riskScore").GetDouble(),
                    root.GetProperty("routingTier").GetString() ?? string.Empty,
                    root.GetProperty("evaluationMicros").GetInt64())),
                "REJECTED" => Cast(new RiskDecision.Rejected(
                    root.GetProperty("riskScore").GetDouble(),
                    root.GetProperty("reasonCode").GetString() ?? string.Empty,
                    root.GetProperty("description").GetString() ?? string.Empty,
                    root.GetProperty("evaluationMicros").GetInt64())),
                "MANUAL_REVIEW" => Cast(new RiskDecision.ManualReviewRequired(
                    root.GetProperty("riskScore").GetDouble(),
                    root.GetProperty("reviewQueue").GetString() ?? string.Empty,
                    root.GetProperty("reason").GetString() ?? string.Empty,
                    root.GetProperty("evaluationMicros").GetInt64())),
                _ => throw new JsonException("Unsupported RiskDecision status discriminator.")
            };
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            switch (value)
            {
                case RiskDecision.Approved approved:
                    writer.WriteString("status", "APPROVED");
                    writer.WriteNumber("riskScore", approved.RiskScore);
                    writer.WriteString("routingTier", approved.RoutingTier);
                    writer.WriteNumber("evaluationMicros", approved.EvaluationMicros);
                    break;
                case RiskDecision.Rejected rejected:
                    writer.WriteString("status", "REJECTED");
                    writer.WriteNumber("riskScore", rejected.RiskScore);
                    writer.WriteString("reasonCode", rejected.ReasonCode);
                    writer.WriteString("description", rejected.Description);
                    writer.WriteNumber("evaluationMicros", rejected.EvaluationMicros);
                    break;
                case RiskDecision.ManualReviewRequired manual:
                    writer.WriteString("status", "MANUAL_REVIEW");
                    writer.WriteNumber("riskScore", manual.RiskScore);
                    writer.WriteString("reviewQueue", manual.ReviewQueue);
                    writer.WriteString("reason", manual.Reason);
                    writer.WriteNumber("evaluationMicros", manual.EvaluationMicros);
                    break;
                default:
                    throw new JsonException("Unsupported RiskDecision implementation.");
            }

            writer.WriteEndObject();
        }

        private static T Cast(RiskDecision decision) =>
            decision is T typed ? typed : throw new JsonException("RiskDecision discriminator does not match target type.");
    }
}
