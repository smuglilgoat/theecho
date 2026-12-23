using System.Text.Json;

namespace TheEcho.Core.Sync;

public sealed class CharacterSettings
{
    public bool RunNotificationsEnabled { get; set; } = true;
    public RepairSettings Repair { get; set; } = new() { Enabled = true, TriggerPercent = 50 };
    public string SelectedPathFileName { get; set; } = SessionDefaults.PreferredPraetoriumPathFile;
    public uint DutyTerritory { get; set; } = SessionDefaults.DefaultDutyTerritory;
    public int TargetRuns { get; set; } = 1;
    public int TimeLimitMinutes { get; set; }
    public uint StopItemId { get; set; }
    public int StopItemCount { get; set; }
}

public static class CharacterSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static CharacterSettings? Load(string directory, string contentId)
    {
        if (!IsValidContentId(contentId) || string.IsNullOrWhiteSpace(directory))
            return null;
        string path = Path.Combine(directory, $"{contentId}.json");
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<CharacterSettings>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static bool Save(string directory, string contentId, CharacterSettings settings, out string? error)
    {
        error = null;
        if (!IsValidContentId(contentId) || string.IsNullOrWhiteSpace(directory))
        {
            error = "Invalid character or settings directory.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"{contentId}.json");
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsValidContentId(string contentId) =>
        !string.IsNullOrWhiteSpace(contentId) &&
        contentId != "0" &&
        contentId.All(char.IsLetterOrDigit);
}
