using System.Text.Json;

namespace TheEcho.Core.Sync;

public sealed record AutoDutyConfigState(bool FileFound, bool Host, string PipeName, string? Error)
{
    public bool IsUsable => this.Error is null;
}

public static class AutoDutyConfigInspector
{
    public const string DefaultPipeName = "AutoDutyPipe";
    public const string PreferredPraetoriumPathFile = SessionDefaults.PreferredPraetoriumPathFile;

    public static string GetAutoDutyDirectory(string echoConfigDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(echoConfigDirectory);
        string? parent = Path.GetDirectoryName(echoConfigDirectory);
        if (string.IsNullOrEmpty(parent))
            throw new ArgumentException("Echo config directory has no parent.", nameof(echoConfigDirectory));
        return Path.Combine(parent, "AutoDuty");
    }

    public static string GetConfigPath(string echoConfigDirectory) =>
        Path.Combine(GetAutoDutyDirectory(echoConfigDirectory), "AutoDutyConfigV2.json");

    public static string GetPathsDirectory(string echoConfigDirectory) =>
        Path.Combine(GetAutoDutyDirectory(echoConfigDirectory), "paths");

    public const int MaxPathFileBytes = 512 * 1024;

    public static bool EnsurePathFile(
        string pathsDirectory,
        string pathFileName,
        string pathFileBase64,
        out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pathFileName) ||
            Path.GetFileName(pathFileName) != pathFileName ||
            !pathFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Invalid AutoDuty path file name: {pathFileName}";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(pathFileBase64);
        }
        catch (FormatException)
        {
            error = $"AutoDuty path file content is not valid base64: {pathFileName}";
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > MaxPathFileBytes)
        {
            error = $"AutoDuty path file size is invalid ({bytes.Length} bytes): {pathFileName}";
            return false;
        }

        try
        {
            Directory.CreateDirectory(pathsDirectory);
            string target = Path.Combine(pathsDirectory, pathFileName);
            if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                File.WriteAllBytes(target, bytes);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Writing AutoDuty path file failed ({pathFileName}): {ex.Message}";
            return false;
        }
    }

    public static IReadOnlyList<string> ListPraetoriumPathFiles(string pathsDirectory) =>
        ListDutyPathFiles(pathsDirectory, SessionDefaults.DefaultDutyTerritory);

    public static IReadOnlyList<string> ListDutyPathFiles(string pathsDirectory, uint territoryType)
    {
        List<string> files = [];
        if (Directory.Exists(pathsDirectory))
        {
            files = Directory.EnumerateFiles(pathsDirectory, $"({territoryType})*.json")
                .Select(path => Path.GetFileName(path)!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (territoryType == SessionDefaults.DefaultDutyTerritory &&
            !files.Contains(SessionDefaults.PreferredPraetoriumPathFile, StringComparer.OrdinalIgnoreCase))
        {
            files.Insert(0, SessionDefaults.PreferredPraetoriumPathFile);
        }

        return files;
    }

    public static IReadOnlyList<uint> ListDutyTerritories(string pathsDirectory)
    {
        if (!Directory.Exists(pathsDirectory))
            return [SessionDefaults.DefaultDutyTerritory];

        var territories = new SortedSet<uint> { SessionDefaults.DefaultDutyTerritory };
        foreach (string path in Directory.EnumerateFiles(pathsDirectory, "(*.json"))
        {
            if (TryParsePathTerritory(Path.GetFileName(path), out uint territory) && territory != 0)
                territories.Add(territory);
        }

        return [.. territories];
    }

    public static bool TryParsePathTerritory(string? pathFileName, out uint territoryType)
    {
        territoryType = 0;
        if (string.IsNullOrWhiteSpace(pathFileName) || !pathFileName.StartsWith('('))
            return false;
        int close = pathFileName.IndexOf(')');
        if (close <= 1)
            return false;
        return uint.TryParse(
            pathFileName.AsSpan(1, close - 1),
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out territoryType);
    }

    public static AutoDutyConfigState InspectFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            return new AutoDutyConfigState(false, false, DefaultPipeName, null);

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(root, "multibox", out JsonElement multibox) ||
                multibox.ValueKind != JsonValueKind.Object)
            {
                return new AutoDutyConfigState(true, false, DefaultPipeName, null);
            }

            bool host = TryGetProperty(multibox, "host", out JsonElement hostElement) &&
                        hostElement.ValueKind is JsonValueKind.True or JsonValueKind.False &&
                        hostElement.GetBoolean();
            string pipeName = TryGetProperty(multibox, "pipeName", out JsonElement pipeElement) &&
                              pipeElement.ValueKind == JsonValueKind.String &&
                              !string.IsNullOrWhiteSpace(pipeElement.GetString())
                ? pipeElement.GetString()!
                : DefaultPipeName;
            return new AutoDutyConfigState(true, host, pipeName, null);
        }
        catch (Exception ex)
        {
            return new AutoDutyConfigState(true, false, DefaultPipeName, ex.Message);
        }
    }

    public static bool IsPipePresent(string pipeName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(pipeName))
            return false;

        try
        {
            string target = pipeName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? pipeName[..^4]
                : pipeName;
            foreach (string path in Directory.EnumerateFiles(@"\\.\pipe\"))
            {
                if (string.Equals(Path.GetFileName(path), target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // Pipe enumeration is best-effort; preflight still has the config warning.
        }

        return false;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
