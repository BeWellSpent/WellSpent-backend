using System.Text.Json.Serialization;

namespace WellSpent.Api.Errors;

/// <summary>
/// The middleware's long-standing wire format is PascalCase ("Code"/"Message"), unlike the contract's camelCase;
/// kept exactly as it was when serialization moved off reflection.
/// </summary>
[JsonSerializable(typeof(ErrorBody))]
internal sealed partial class ErrorBodyJsonContext : JsonSerializerContext;
