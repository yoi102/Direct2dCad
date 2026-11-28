using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Direct2dCad.AI.Contracts;

/// <summary>
/// Writes heterogeneous tool schemas and results without constructing generic
/// System.Text.Json converters at runtime. Native clients preserve the tool DTO
/// property metadata in their linker descriptor. Settings and storage use generated contexts.
/// </summary>
public static class CadJson
{
    private sealed record CachedProperty(
        PropertyInfo Property,
        string? ExplicitName,
        JsonIgnoreCondition? IgnoreCondition);

    private static readonly ConcurrentDictionary<Type, CachedProperty[]> PropertyCache = new();

    public static string Serialize<T>(T value, JsonSerializerOptions? options = null)
    {
        var buffer = WriteToBuffer(value, options);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static JsonElement SerializeToElement<T>(T value, JsonSerializerOptions? options = null)
    {
        var buffer = WriteToBuffer(value, options);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    public static JsonNode? SerializeToNode<T>(T value, JsonSerializerOptions? options = null)
    {
        var buffer = WriteToBuffer(value, options);
        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return JsonNode.Parse(ref reader);
    }

    private static ArrayBufferWriter<byte> WriteToBuffer<T>(T value, JsonSerializerOptions? options)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = options?.WriteIndented ?? false });
        Write(writer, value, options, new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
        writer.Flush();
        return buffer;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = "Native client roots the tool schema/result DTO assemblies through NativeRoots.xml; getters use reflection invocation without runtime code generation.")]
    private static CachedProperty[] GetProperties(Type type) =>
        PropertyCache.GetOrAdd(type, static target =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<CachedProperty>();
            for (var current = target; current is not null && current != typeof(object); current = current.BaseType)
            {
                foreach (var property in current.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (property.GetIndexParameters().Length != 0 || property.GetMethod?.IsPublic != true)
                        continue;
                    if (!seen.Add(property.Name))
                        continue;
                    var ignored = property.GetCustomAttribute<JsonIgnoreAttribute>();
                    if (ignored?.Condition == JsonIgnoreCondition.Always)
                        continue;
                    var explicitName = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;
                    list.Add(new CachedProperty(property, explicitName, ignored?.Condition));
                }
            }
            return list.ToArray();
        });

    private static bool IsDefaultValue(object? item) => item switch
    {
        null => true,
        bool value => !value,
        byte value => value == 0,
        sbyte value => value == 0,
        short value => value == 0,
        ushort value => value == 0,
        int value => value == 0,
        uint value => value == 0,
        long value => value == 0,
        ulong value => value == 0,
        float value => value == 0f,
        double value => value == 0d,
        decimal value => value == 0m,
        char value => value == '\0',
        Guid value => value == Guid.Empty,
        DateTime value => value == default,
        DateTimeOffset value => value == default,
        Enum value => Convert.ToInt64(value, CultureInfo.InvariantCulture) == 0,
        _ => false
    };

    private static void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions? options, HashSet<object> visited, int depth)
    {
        if (depth > (options?.MaxDepth is > 0 ? options.MaxDepth : 64))
            throw new JsonException("JSON depth budget exceeded.");
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                element.WriteTo(writer);
                return;
            case JsonNode node:
                node.WriteTo(writer, options);
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case char character:
                writer.WriteStringValue(character.ToString());
                return;
            case bool boolean:
                writer.WriteBooleanValue(boolean);
                return;
            case byte number:
                writer.WriteNumberValue(number);
                return;
            case sbyte number:
                writer.WriteNumberValue(number);
                return;
            case short number:
                writer.WriteNumberValue(number);
                return;
            case ushort number:
                writer.WriteNumberValue(number);
                return;
            case int number:
                writer.WriteNumberValue(number);
                return;
            case uint number:
                writer.WriteNumberValue(number);
                return;
            case long number:
                writer.WriteNumberValue(number);
                return;
            case ulong number:
                writer.WriteNumberValue(number);
                return;
            case float number:
                writer.WriteNumberValue(number);
                return;
            case double number:
                writer.WriteNumberValue(number);
                return;
            case decimal number:
                writer.WriteNumberValue(number);
                return;
            case Guid guid:
                writer.WriteStringValue(guid);
                return;
            case DateTime date:
                writer.WriteStringValue(date);
                return;
            case DateTimeOffset date:
                writer.WriteStringValue(date);
                return;
            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                return;
            case Enum enumeration:
                writer.WriteNumberValue(Convert.ToInt64(enumeration, CultureInfo.InvariantCulture));
                return;
        }
        var runtimeType = value.GetType();
        if (!runtimeType.IsValueType && !visited.Add(value))
            throw new JsonException("A JSON object cycle was detected.");
        try
        {
            if (value is IDictionary dictionary)
            {
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? throw new JsonException("Null dictionary key."));
                    Write(writer, entry.Value, options, visited, depth + 1);
                }
                writer.WriteEndObject();
                return;
            }
            if (value is IEnumerable sequence)
            {
                writer.WriteStartArray();
                foreach (var item in sequence)
                    Write(writer, item, options, visited, depth + 1);
                writer.WriteEndArray();
                return;
            }
            writer.WriteStartObject();
            foreach (var entry in GetProperties(runtimeType))
            {
                var item = entry.Property.GetValue(value);
                var ignoreCondition = entry.IgnoreCondition ?? options?.DefaultIgnoreCondition;
                if (ignoreCondition == JsonIgnoreCondition.WhenWritingNull && item is null)
                    continue;
                if (ignoreCondition == JsonIgnoreCondition.WhenWritingDefault && IsDefaultValue(item))
                    continue;
                var name = entry.ExplicitName
                    ?? options?.PropertyNamingPolicy?.ConvertName(entry.Property.Name)
                    ?? entry.Property.Name;
                writer.WritePropertyName(name);
                Write(writer, item, options, visited, depth + 1);
            }
            writer.WriteEndObject();
        }
        finally
        {
            if (!runtimeType.IsValueType)
                visited.Remove(value);
        }
    }
}
