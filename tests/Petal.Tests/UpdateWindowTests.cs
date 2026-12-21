using System.IO;
using Petal.App.Settings;
using Petal.App.Shell;
using Petal.Core.Util;

namespace Petal.Tests;

/// <summary>How the app offers an update by its urgency: a required one can't be skipped.</summary>
[Collection(PdfEditorWindowTests.OneApplication)]
public sealed class UpdateWindowTests
{
    private static UpdateManifest Update(string? urgency) => new()
    {
        Version = "9.1.0",
        Url = "DropWheel-Setup-9.1.0.exe",
        Sha256 = new string('a', 64),
        Size = 1000,
        Urgency = urgency,
        Changes = urgency is null ? null : ["One thing.", "Another."],
    };

    [Theory]
    [InlineData(null, true, "Skip This Version")]
    [InlineData("recommended", true, "Skip This Version")]
    [InlineData("optional", true, "Skip This Version")]
    [InlineData("required", false, "Later")]
    public void A_required_update_comes_back_even_when_skipped(string? urgency, bool skippable, string button) =>
        PdfEditorWindowTests.RunOnInterface(() =>
        {
            var kept = SettingsStore.Current.SkippedVersion;
            SettingsStore.Current.SkippedVersion = "9.1.0";
            try
            {
                var update = Update(urgency);
                Assert.Equal(skippable, UpdateService.Skipped(update));
                var window = (UpdateWindow)typeof(UpdateWindow).GetConstructor(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, [typeof(UpdateManifest)])!
                    .Invoke([update]);
                Assert.Equal(Petal.App.Localization.L.T(button), window.SkipLabelForTest);
                window.Close();
            }
            finally
            {
                SettingsStore.Current.SkippedVersion = kept;
            }
            return Task.CompletedTask;
        });

    [Fact]
    public void Skipping_takes_the_waiting_update_away()
    {
        var kept = SettingsStore.Current.SkippedVersion;
        int withdrawn = 0;
        Action count = () => withdrawn++;
        UpdateService.Withdrawn += count;
        try
        {
            var update = Update("recommended");
            UpdateService.Offer(update);
            Assert.Same(update, UpdateService.Waiting);
            UpdateService.Skip(update);
            Assert.Null(UpdateService.Waiting);
            Assert.Equal(1, withdrawn);
            Assert.Equal("9.1.0", SettingsStore.Current.SkippedVersion);
        }
        finally
        {
            UpdateService.Withdrawn -= count;
            SettingsStore.Current.SkippedVersion = kept;
            SettingsStore.Save();
        }
    }

    [Fact]
    public void Installers_of_this_version_or_older_are_cleared_away()
    {
        var folder = Path.Combine(Path.GetTempPath(), "petal-update-tidy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var name in new[] { "DropWheel-Setup-1.20.0.exe", "DropWheel-Setup-1.27.0.exe", "DropWheel-Setup-1.28.0.exe", "DropWheel-Setup-1.29.0.exe.part" })
                File.WriteAllBytes(Path.Combine(folder, name), [1]);
            UpdateService.Tidy(folder, new Version(1, 28, 0));
            Assert.Equal(["DropWheel-Setup-1.29.0.exe.part"], Directory.GetFiles(folder).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
