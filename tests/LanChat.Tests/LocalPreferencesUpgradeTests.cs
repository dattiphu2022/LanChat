using System.Text.Json;
using LanChat.Application;
using LanChat.WinForms;
using Xunit;

namespace LanChat.Tests;

public sealed class LocalPreferencesUpgradeTests
{
    private static (NodeOptions Options, NetworkEntry Network, string NetworkJson) CreateCatalogFixture()
    {
        var directory = Path.Combine(Path.GetTempPath(), "LanChat.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var network = new NetworkEntry(Guid.NewGuid(), "Mạng riêng thử nghiệm");
        var declinedDefault = new NetworkEntry(Guid.NewGuid(), "Mạng mặc định không dùng");
        var settings = JsonSerializer.Serialize(new SavedNetworks([network], declinedDefault, FirstPrivateCodeHandled: true));
        // Suppress any default provisioning; do not read a deployment's invitation or start a network.
        File.WriteAllText(Path.Combine(directory, "networks.json"), settings);
        return (new NodeOptions { DataDirectory = directory }, network, settings);
    }

    [Theory]
    [InlineData("{\"MessageFontSize\":13,\"Density\":255,\"Theme\":255,\"UnreadReminderMinutes\":121,\"HideNotificationContent\":true,\"SaveSystemResources\":true}", true)]
    [InlineData("{\"MessageFontSize\":", false)]
    public async Task LoadingOldOrMalformedPreferencesPreservesPrivateNetworksAndUsesSafeDefaults(string json, bool validDocument)
    {
        var (options, network, savedNetworks) = CreateCatalogFixture();
        var prefsPath = Path.Combine(options.DataDirectory, "ui-preferences.json");
        File.WriteAllText(prefsPath, json);
        var catalog = new NetworkCatalog(options);
        await catalog.LoadAsync();

        Assert.Equal(network, Assert.Single(catalog.Entries));
        Assert.True(catalog.FirstPrivateCodeHandled);
        var correct = new UiPreferences(HideNotificationContent: validDocument, SaveSystemResources: validDocument);
        Assert.Equal(correct, catalog.UiPreferences);
        Assert.Equal(validDocument, options.ResourceSaving.Enabled);
        Assert.Equal(savedNetworks, File.ReadAllText(Path.Combine(options.DataDirectory, "networks.json")));
        Assert.Equal(json, File.ReadAllText(prefsPath)); // Opening settings never clobbers the original file.
    }

    [Fact]
    public async Task SavingPreferencesWhenTemporaryFileIsUnavailablePreservesPreviousSettingsAndCanRetry()
    {
        var (options, _, _) = CreateCatalogFixture();
        var catalog = new NetworkCatalog(options);
        var original = new UiPreferences(12, UiDensity.Compact, HideNotificationContent: true, Theme: UiTheme.Dark);
        var change = original with { MessageFontSize = 14, Density = UiDensity.Comfortable, SaveSystemResources = true };
        await catalog.SaveUiPreferencesAsync(original);
        var path = Path.Combine(options.DataDirectory, "ui-preferences.json");
        var before = File.ReadAllText(path);
        var blockingDirectory = path + ".tmp";
        Directory.CreateDirectory(blockingDirectory);
        try
        {
            var error = await Record.ExceptionAsync(() => catalog.SaveUiPreferencesAsync(change));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            Assert.Equal(original, catalog.UiPreferences);
            Assert.False(options.ResourceSaving.Enabled);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally { Directory.Delete(blockingDirectory); }

        await catalog.SaveUiPreferencesAsync(change);
        var reloadedOptions = new NodeOptions { DataDirectory = options.DataDirectory };
        var restarted = new NetworkCatalog(reloadedOptions);
        await restarted.LoadAsync();
        Assert.Equal(change, restarted.UiPreferences);
        Assert.True(reloadedOptions.ResourceSaving.Enabled);
        Assert.False(File.Exists(blockingDirectory));
        Assert.False(Directory.Exists(blockingDirectory));
    }
}
