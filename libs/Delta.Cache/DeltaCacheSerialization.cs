using System.Text.Json;
using Delta.Common.Domain;

namespace Delta.Cache;

public static class DeltaJsonSerializer
{
    public static JsonSerializerOptions Options => DeltaJson.Options;
}

public static class Distribute
{
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, DeltaJson.Options);
}
