using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanChat.WinForms.Controls;

/// <summary>
/// Lớp tiện ích để lưu và tải theme từ file JSON.
/// Cho phép người dùng tạo và lưu trữ các theme tùy chỉnh.
/// </summary>
public static class ThemeSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new ColorConverter() }
    };

    /// <summary>
    /// Lưu theme hiện tại ra file JSON.
    /// </summary>
    public static async Task SaveThemeAsync(ThemeDefinition theme, string path)
    {
        if (theme == null) throw new ArgumentNullException(nameof(theme));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is empty.", nameof(path));

        var json = JsonSerializer.Serialize(theme, JsonOptions);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        using var writer = new StreamWriter(stream);
        await writer.WriteAsync(json).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Tải theme từ file JSON.
    /// </summary>
    public static async Task<ThemeDefinition> LoadThemeAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is empty.", nameof(path));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync().ConfigureAwait(false);
        var theme = JsonSerializer.Deserialize<ThemeDefinition>(json, JsonOptions)
            ?? throw new JsonException("Theme file is empty or invalid.");

        return theme;
    }

    /// <summary>
    /// Chuyển đổi màu sắc sang định dạng hex.
    /// </summary>
    private sealed class ColorConverter : JsonConverter<Color>
    {
        public override Color Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var hex = reader.GetString() ?? string.Empty;
            if (hex.StartsWith("#", StringComparison.Ordinal)) hex = hex.Substring(1);
            if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
                return Color.FromArgb(unchecked((int)0xFF000000) | rgb);
            if (hex.Length == 8 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var ab))
                return Color.FromArgb(ab);
            return Color.Black;
        }

        public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.A == byte.MaxValue
                ? $"#{value.R:X2}{value.G:X2}{value.B:X2}"
                : $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}");
        }
    }
}