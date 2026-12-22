using System.Text.Json;
using System.Text.Json.Serialization;

namespace WellSpent.Infrastructure.Persistence.Json;

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class LocalizedTextJsonContext : JsonSerializerContext;

/// <summary>jsonb text (locale to string) for Dapper rows; source-generated so it needs no reflection.</summary>
internal static class LocalizedTextJson
{
    public static string Write(Dictionary<string, string> text) =>
        JsonSerializer.Serialize(text, LocalizedTextJsonContext.Default.DictionaryStringString);

    public static Dictionary<string, string> Read(string json) =>
        JsonSerializer.Deserialize(json, LocalizedTextJsonContext.Default.DictionaryStringString) ?? new();
}
