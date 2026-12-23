using TheEcho.Core.Sync;

namespace TheEcho.Tests;

public sealed class AutoDutyConfigInspectorTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "theecho-tests-" + Guid.NewGuid().ToString("N"));

    public AutoDutyConfigInspectorTests() => Directory.CreateDirectory(this.tempDir);

    [Fact]
    public void GetConfigPath_UsesSiblingAutoDutyDirectory()
    {
        string path = AutoDutyConfigInspector.GetConfigPath(Path.Combine(this.tempDir, "TheEcho"));

        Assert.Equal(Path.Combine(this.tempDir, "AutoDuty", "AutoDutyConfigV2.json"), path);
        Assert.Equal(
            Path.Combine(this.tempDir, "AutoDuty", "paths"),
            AutoDutyConfigInspector.GetPathsDirectory(Path.Combine(this.tempDir, "TheEcho")));
    }

    [Fact]
    public void ListPraetoriumPathFiles_FallsBackToPreferredWhenMissing()
    {
        Assert.Equal(
            [SessionDefaults.PreferredPraetoriumPathFile],
            AutoDutyConfigInspector.ListPraetoriumPathFiles(Path.Combine(this.tempDir, "missing")));
    }

    [Fact]
    public void ListPraetoriumPathFiles_IncludesPreferredAndOrdersNames()
    {
        string dir = Path.Combine(this.tempDir, "paths");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "(1044) The Praetorium.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "(1044) The Praetorium - W2W B.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "(1044) The Praetorium - W2W A.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "(9999) Other.json"), "{}");

        IReadOnlyList<string> files = AutoDutyConfigInspector.ListPraetoriumPathFiles(dir);

        Assert.Equal(
            [
                "(1044) The Praetorium - W2W A.json",
                "(1044) The Praetorium - W2W B.json",
                SessionDefaults.PreferredPraetoriumPathFile,
            ],
            files);
    }

    [Fact]
    public void ListDutyPathFiles_AndTerritories_HandleOtherDuties()
    {
        string dir = Path.Combine(this.tempDir, "paths");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "(1044) The Praetorium.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "(1234) Cutter's Cry.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "(1234) Cutter's Cry alt.json"), "{}");

        Assert.Equal(
            ["(1234) Cutter's Cry alt.json", "(1234) Cutter's Cry.json"],
            AutoDutyConfigInspector.ListDutyPathFiles(dir, 1234));
        Assert.Equal([1044u, 1234u], AutoDutyConfigInspector.ListDutyTerritories(dir));
        Assert.True(AutoDutyConfigInspector.TryParsePathTerritory("(1044) The Praetorium.json", out uint parsed));
        Assert.Equal(1044u, parsed);
        Assert.False(AutoDutyConfigInspector.TryParsePathTerritory("bad.json", out _));
    }

    [Fact]
    public void EnsurePathFile_WritesAndOverwritesContent()
    {
        string dir = Path.Combine(this.tempDir, "paths");
        string first = Convert.ToBase64String("first"u8.ToArray());
        string second = Convert.ToBase64String("second"u8.ToArray());

        Assert.True(AutoDutyConfigInspector.EnsurePathFile(dir, "(1044) Test.json", first, out string? error));
        Assert.Null(error);
        Assert.Equal("first", File.ReadAllText(Path.Combine(dir, "(1044) Test.json")));

        Assert.True(AutoDutyConfigInspector.EnsurePathFile(dir, "(1044) Test.json", second, out error));
        Assert.Null(error);
        Assert.Equal("second", File.ReadAllText(Path.Combine(dir, "(1044) Test.json")));
    }

    [Fact]
    public void EnsurePathFile_RejectsTraversalAndBadBase64()
    {
        string dir = Path.Combine(this.tempDir, "paths");

        Assert.False(AutoDutyConfigInspector.EnsurePathFile(dir, "../(1044) Escape.json", "dGVzdA==", out string? error));
        Assert.NotNull(error);
        Assert.False(AutoDutyConfigInspector.EnsurePathFile(dir, "(1044) Test.json", "not base64!", out error));
        Assert.NotNull(error);
        Assert.False(AutoDutyConfigInspector.EnsurePathFile(dir, "(1044) Test.json", string.Empty, out error));
        Assert.NotNull(error);
    }

    [Fact]
    public void InspectFile_MissingFile_DefaultsToNotHosted()
    {
        AutoDutyConfigState state = AutoDutyConfigInspector.InspectFile(Path.Combine(this.tempDir, "missing.json"));

        Assert.False(state.FileFound);
        Assert.False(state.Host);
        Assert.Equal(AutoDutyConfigInspector.DefaultPipeName, state.PipeName);
        Assert.Null(state.Error);
    }

    [Fact]
    public void InspectFile_ReadsHostAndPipeCaseInsensitively()
    {
        string path = this.WriteConfig("""{"multibox":{"Host":true,"PipeName":"CustomPipe"}}""");

        AutoDutyConfigState state = AutoDutyConfigInspector.InspectFile(path);

        Assert.True(state.FileFound);
        Assert.True(state.Host);
        Assert.Equal("CustomPipe", state.PipeName);
        Assert.Null(state.Error);
    }

    [Fact]
    public void InspectFile_WithoutMultibox_HasDefaults()
    {
        string path = this.WriteConfig("""{"profiles":[]}""");

        AutoDutyConfigState state = AutoDutyConfigInspector.InspectFile(path);

        Assert.True(state.FileFound);
        Assert.False(state.Host);
        Assert.Equal(AutoDutyConfigInspector.DefaultPipeName, state.PipeName);
        Assert.Null(state.Error);
    }

    [Fact]
    public void InspectFile_MalformedJson_ReportsError()
    {
        string path = this.WriteConfig("{not json");

        AutoDutyConfigState state = AutoDutyConfigInspector.InspectFile(path);

        Assert.True(state.FileFound);
        Assert.False(state.IsUsable);
        Assert.NotNull(state.Error);
    }

    [Fact]
    public void IsPipePresent_NonWindowsOrMissingPipe_IsFalse()
    {
        Assert.False(AutoDutyConfigInspector.IsPipePresent("TheEchoDoesNotExist"));
    }

    [Fact]
    public void PreflightReport_AggregatesChecks()
    {
        var report = new PreflightReport();
        report.Add("a", "Check A", true);
        report.Add("b", "Check B", false, "broken");

        Assert.False(report.Passed);
        Assert.Equal("Check B: broken", report.FailureSummary);
        Assert.Contains("FAIL Check B (broken)", report.ToLogString());

        var empty = new PreflightReport();
        Assert.False(empty.Passed);

        var ok = new PreflightReport();
        ok.Add("a", "Check A", true);
        Assert.True(ok.Passed);
        Assert.Null(ok.FirstFailure);
        Assert.Equal(string.Empty, ok.FailureSummary);
    }

    private string WriteConfig(string json)
    {
        string path = Path.Combine(this.tempDir, "AutoDutyConfigV2.json");
        File.WriteAllText(path, json);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(this.tempDir))
            Directory.Delete(this.tempDir, recursive: true);
    }
}
