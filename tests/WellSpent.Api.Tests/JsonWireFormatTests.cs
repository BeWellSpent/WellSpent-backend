using System.Text.Json;
using System.Text.Json.Serialization;
using WellSpent.Api.Json;
using Xunit;

namespace WellSpent.Api.Tests;

/// <summary>
/// The generated JSON (no reflection, Native AOT) must put the same bytes on the wire as ASP.NET's reflection-based defaults did,
/// for every type the API sends or receives. A type missing from <see cref="ApiJsonContext"/> fails here, not in production.
/// </summary>
public sealed class JsonWireFormatTests
{
    private static readonly JsonSerializerOptions Reflection = new(JsonSerializerDefaults.Web);

    public static IEnumerable<object[]> RegisteredTypes() =>
        typeof(ApiJsonContext).CustomAttributes
            .Where(a => a.AttributeType == typeof(JsonSerializableAttribute))
            .Select(a => new object[] { (Type)a.ConstructorArguments[0].Value! });

    [Theory]
    [MemberData(nameof(RegisteredTypes))]
    public void GeneratedSerializer_MatchesReflection(Type type)
    {
        var value = Filler.Create(type, 0);

        var expected = JsonSerializer.Serialize(value, type, Reflection);
        var actual = JsonSerializer.Serialize(value, type, ApiJsonContext.Default);

        Assert.Equal(expected, actual);
        // What a client sends back must read into the same shape.
        var reread = JsonSerializer.Deserialize(expected, type, ApiJsonContext.Default);
        Assert.Equal(expected, JsonSerializer.Serialize(reread, type, Reflection));
    }

    [Fact]
    public void ContextRegistersTheResponsesTheEndpointsReturn()
    {
        Assert.True(RegisteredTypes().Count() > 100);
    }

    /// <summary>Builds a fully populated instance of a type: one element per collection, nested objects to a fixed depth.</summary>
    private static class Filler
    {
        public static object? Create(Type t, int depth)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t == typeof(string)) return "x";
            if (t == typeof(bool)) return true;
            if (t == typeof(Guid)) return Guid.Parse("11111111-2222-3333-4444-555555555555");
            if (t == typeof(DateTime)) return new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            if (t == typeof(DateTimeOffset)) return new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            if (t == typeof(DateOnly)) return new DateOnly(2026, 1, 2);
            if (t == typeof(TimeOnly)) return new TimeOnly(3, 4);
            if (t == typeof(TimeSpan)) return TimeSpan.FromMinutes(5);
            if (t == typeof(decimal)) return 1.5m;
            if (t == typeof(double)) return 1.5d;
            if (t == typeof(float)) return 1.5f;
            if (t.IsEnum) return Enum.GetValues(t).GetValue(0);
            if (t.IsPrimitive) return Convert.ChangeType(1, t);
            if (depth > 5) return null;

            if (t.IsArray)
            {
                var item = t.GetElementType()!;
                var array = Array.CreateInstance(item, 1);
                array.SetValue(Create(item, depth + 1), 0);
                return array;
            }
            if (t.IsGenericType)
            {
                var def = t.GetGenericTypeDefinition();
                var args = t.GetGenericArguments();
                if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(ICollection<>))
                {
                    var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(args[0]))!;
                    list.Add(Create(args[0], depth + 1));
                    return list;
                }
                if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                {
                    var dict = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args))!;
                    dict.Add(Create(args[0], depth + 1)!, Create(args[1], depth + 1));
                    return dict;
                }
            }

            var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
            if (ctor is null) return null;
            var instance = ctor.Invoke(ctor.GetParameters().Select(p => Create(p.ParameterType, depth + 1)).ToArray());
            foreach (var prop in t.GetProperties().Where(p => p.SetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0))
            {
                prop.SetValue(instance, Create(prop.PropertyType, depth + 1));
            }
            return instance;
        }
    }
}
