using System.Text.Json;
using System.Text.Json.Serialization;

namespace BuildingBlocks.Infrastructure.Web;

/// <summary>
/// Enum trong JSON của HTTP. Đọc chỉ nhận đúng một tên của enum (không phân biệt hoa thường): bộ có sẵn còn nhận
/// số và chuỗi gộp "A,B", rồi cộng các giá trị lại thành một thành viên khác. Ghi thì giao cho bộ có sẵn, để giá
/// trị lạ trong dữ liệu cũ vẫn ra được thay vì lỗi 500.
/// </summary>
public sealed class StrictEnumConverter : JsonConverterFactory
{
    private static readonly JsonStringEnumConverter BuiltIn = new();

    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert),
            BuiltIn.CreateConverter(typeToConvert, options))!;

    private sealed class Converter<T>(JsonConverter<T> writer) : JsonConverter<T> where T : struct, Enum
    {
        private static readonly Dictionary<string, T> Names = Enum.GetNames<T>()
            .ToDictionary(name => name, Enum.Parse<T>, StringComparer.OrdinalIgnoreCase);

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && Names.TryGetValue(reader.GetString()!, out var value)
                ? value
                : throw new JsonException();

        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert,
            JsonSerializerOptions options) =>
            Names.TryGetValue(reader.GetString()!, out var value) ? value : throw new JsonException();

        public override void Write(Utf8JsonWriter output, T value, JsonSerializerOptions options) =>
            writer.Write(output, value, options);

        public override void WriteAsPropertyName(Utf8JsonWriter output, T value, JsonSerializerOptions options) =>
            writer.WriteAsPropertyName(output, value, options);
    }
}
