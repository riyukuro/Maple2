using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maple2.Database.Extensions;

// A matrix holds its 16 values as fields, which System.Text.Json does not write (a stored pose read back as {"IsIdentity":
// ...} with no value). It is stored as the 16 values in row order: M11, M12, M13, M14, M21 ... M44.
public sealed class Matrix4x4Converter : JsonConverter<Matrix4x4> {
    public override Matrix4x4 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        if (reader.TokenType == JsonTokenType.StartObject) {
            return ReadStoredObject(ref reader, options);
        }
        if (reader.TokenType != JsonTokenType.StartArray) {
            throw new JsonException($"A matrix is stored as an array of 16 numbers, not {reader.TokenType}.");
        }
        Span<float> values = stackalloc float[16];
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) {
            if (count == 16) {
                throw new JsonException("A matrix is stored as an array of 16 numbers, this one has more.");
            }
            values[count++] = reader.GetSingle();
        }
        if (count != 16) {
            throw new JsonException($"A matrix is stored as an array of 16 numbers, this one has {count}.");
        }
        return new Matrix4x4(
            values[0], values[1], values[2], values[3],
            values[4], values[5], values[6], values[7],
            values[8], values[9], values[10], values[11],
            values[12], values[13], values[14], values[15]);
    }

    // A row stored before (format 2) holds the matrix's properties: {"IsIdentity": true}, {"Translation": {...}} or {}.
    // It reads back as it did then, a zero matrix with only the translation set, instead of failing the row.
    private static Matrix4x4 ReadStoredObject(ref Utf8JsonReader reader, JsonSerializerOptions options) {
        Matrix4x4 matrix = default;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject) {
            string? name = reader.GetString();
            reader.Read();
            if (string.Equals(name, nameof(Matrix4x4.Translation), StringComparison.OrdinalIgnoreCase)) {
                matrix.Translation = JsonSerializer.Deserialize<Vector3>(ref reader, options);
            } else {
                reader.Skip();
            }
        }
        return matrix;
    }

    public override void Write(Utf8JsonWriter writer, Matrix4x4 value, JsonSerializerOptions options) {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.M11);
        writer.WriteNumberValue(value.M12);
        writer.WriteNumberValue(value.M13);
        writer.WriteNumberValue(value.M14);
        writer.WriteNumberValue(value.M21);
        writer.WriteNumberValue(value.M22);
        writer.WriteNumberValue(value.M23);
        writer.WriteNumberValue(value.M24);
        writer.WriteNumberValue(value.M31);
        writer.WriteNumberValue(value.M32);
        writer.WriteNumberValue(value.M33);
        writer.WriteNumberValue(value.M34);
        writer.WriteNumberValue(value.M41);
        writer.WriteNumberValue(value.M42);
        writer.WriteNumberValue(value.M43);
        writer.WriteNumberValue(value.M44);
        writer.WriteEndArray();
    }
}
