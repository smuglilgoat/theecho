using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class CharacterSettingsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "theecho-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.tempDir))
            Directory.Delete(this.tempDir, recursive: true);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPerCharacter()
    {
        var settings = new CharacterSettings
        {
            RunNotificationsEnabled = false,
            Repair = new RepairSettings { Enabled = true, TriggerPercent = 35, RepairSelf = true },
            SelectedPathFileName = "(1234) Cutter's Cry.json",
            DutyTerritory = 1234,
            TargetRuns = 4,
            TimeLimitMinutes = 45,
            StopItemId = 28,
            StopItemCount = 120,
        };

        Assert.True(CharacterSettingsStore.Save(this.tempDir, "1001", settings, out string? error));
        Assert.Null(error);
        Assert.True(CharacterSettingsStore.Save(this.tempDir, "1002", new CharacterSettings { RunNotificationsEnabled = true }, out error));
        Assert.Null(error);

        CharacterSettings? loaded = CharacterSettingsStore.Load(this.tempDir, "1001");
        Assert.NotNull(loaded);
        Assert.False(loaded!.RunNotificationsEnabled);
        Assert.Equal(35, loaded.Repair.TriggerPercent);
        Assert.True(loaded.Repair.RepairSelf);
        Assert.Equal("(1234) Cutter's Cry.json", loaded.SelectedPathFileName);
        Assert.Equal(1234u, loaded.DutyTerritory);
        Assert.Equal(4, loaded.TargetRuns);
        Assert.Equal(45, loaded.TimeLimitMinutes);
        Assert.Equal(28u, loaded.StopItemId);
        Assert.Equal(120, loaded.StopItemCount);
        Assert.True(CharacterSettingsStore.Load(this.tempDir, "1002")!.RunNotificationsEnabled);
    }

    [Fact]
    public void Load_InvalidIdOrMissingFile_ReturnsNull()
    {
        Assert.Null(CharacterSettingsStore.Load(this.tempDir, "../escape"));
        Assert.Null(CharacterSettingsStore.Load(this.tempDir, "9999"));
        Assert.False(CharacterSettingsStore.Save(this.tempDir, "../escape", new CharacterSettings(), out string? error));
        Assert.NotNull(error);
    }
}
