using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maple2.Database.Extensions;

// System.Text.Json writes only properties, and a ValueTuple holds only fields: left to itself it stores a tuple as {}
// and reads it back as its default. A pair is stored as {"Item1": a, "Item2": b}.
public sealed class ValueTupleConverterFactory : JsonConverterFactory {
    public override bool CanConvert(Type typeToConvert) {
        return typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(ValueTuple<,>);
    }

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) {
        Type[] arguments = typeToConvert.GetGenericArguments();
        return (JsonConverter) Activator.CreateInstance(typeof(PairConverter<,>).MakeGenericType(arguments))!;
    }

    private sealed class PairConverter<T1, T2> : JsonConverter<(T1, T2)> {
        public override (T1, T2) Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            if (reader.TokenType != JsonTokenType.StartObject) {
                throw new JsonException($"A pair is stored as an object, not {reader.TokenType}.");
            }
            T1? first = default;
            T2? second = default;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject) {
                string? name = reader.GetString();
                reader.Read();
                if (string.Equals(name, "Item1", StringComparison.OrdinalIgnoreCase)) {
                    first = JsonSerializer.Deserialize<T1>(ref reader, options);
                } else if (string.Equals(name, "Item2", StringComparison.OrdinalIgnoreCase)) {
                    second = JsonSerializer.Deserialize<T2>(ref reader, options);
                } else {
                    reader.Skip();
                }
            }
            return (first!, second!);
        }

        public override void Write(Utf8JsonWriter writer, (T1, T2) value, JsonSerializerOptions options) {
            writer.WriteStartObject();
            writer.WritePropertyName("Item1");
            JsonSerializer.Serialize(writer, value.Item1, options);
            writer.WritePropertyName("Item2");
            JsonSerializer.Serialize(writer, value.Item2, options);
            writer.WriteEndObject();
        }
    }
}
