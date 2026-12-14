using System.Drawing;
using System.Text.Json;
using LanChat.WinForms.Controls;
using Xunit;

namespace LanChat.Tests;

public sealed class ThemeSerializerTests
{
    [Fact]
    public async Task ThemeCanRoundTripThroughManagerAndSerializerOnNet48()
    {
        var path = TemporaryPath();
        var previous = ThemeManager.GetCurrentThemeName();
        var theme = new ThemeDefinition
        {
            Name = Guid.NewGuid().ToString("N"),
            Description = "N\u1ec1n t\u00f9y ch\u1ec9nh",
            Background = Color.FromArgb(18, 52, 86),
            Primary = Color.FromArgb(128, 17, 34, 51)
        };
        theme.AddSpecialColor(Color.White, Color.FromArgb(0, 21, 22, 23));

        try
        {
            await ThemeSerializer.SaveThemeAsync(theme, path);
            await ThemeManager.SetThemeFromJsonAsync(path);
            Assert.Equal(theme.Name, ThemeManager.GetCurrentThemeName());

            await ThemeManager.SaveCurrentThemeAsync(path);
            var json = File.ReadAllText(path);
            Assert.Contains("\"#123456\"", json);
            Assert.Contains("\"#80112233\"", json);
            var restored = await ThemeSerializer.LoadThemeAsync(path);

            Assert.Equal(theme.Name, restored.Name);
            Assert.Equal(theme.Description, restored.Description);
            Assert.Equal(theme.Background!.Value.ToArgb(), restored.Background!.Value.ToArgb());
            Assert.Equal(theme.Primary!.Value.ToArgb(), restored.Primary!.Value.ToArgb());
            Assert.Null(restored.Border);
            var pair = Assert.Single(restored.SpecialColors);
            Assert.Equal(theme.SpecialColors[0].Light.ToArgb(), pair.Light.ToArgb());
            Assert.Equal(theme.SpecialColors[0].Dark.ToArgb(), pair.Dark.ToArgb());
        }
        finally
        {
            if (previous is not null && ThemeManager.GetTheme(previous) is not null)
                ThemeManager.SetCurrentTheme(previous);
            ThemeManager.Unregister(theme.Name);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ThemeLoadReportsMissingOrMalformedFilesWithoutRegisteringATheme()
    {
        var path = TemporaryPath();
        var namesBefore = ThemeManager.GetRegisteredThemeNames().ToArray();
        var selectedBefore = ThemeManager.GetCurrentThemeName();
        try
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() => ThemeManager.SetThemeFromJsonAsync(path));
            File.WriteAllText(path, "{\"Name\":");
            await Assert.ThrowsAsync<JsonException>(() => ThemeManager.SetThemeFromJsonAsync(path));
            Assert.Equal(namesBefore, ThemeManager.GetRegisteredThemeNames().ToArray());
            Assert.Equal(selectedBefore, ThemeManager.GetCurrentThemeName());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string TemporaryPath() =>
        Path.Combine(Path.GetTempPath(), $"LanChat.ThemeTests-{Guid.NewGuid():N}.json");
}
