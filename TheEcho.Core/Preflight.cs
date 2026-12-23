namespace TheEcho.Core.Sync;

public sealed record PreflightCheck(string Id, string Label, bool Ok, string? Detail = null);

public sealed class PreflightReport
{
    private readonly List<PreflightCheck> checks = [];

    public IReadOnlyList<PreflightCheck> Checks => this.checks;

    public bool Passed => this.checks.Count > 0 && this.checks.All(c => c.Ok);

    public PreflightCheck? FirstFailure => this.checks.FirstOrDefault(c => !c.Ok);

    public string FailureSummary => this.FirstFailure is { } failure
        ? $"{failure.Label}: {failure.Detail ?? "failed"}"
        : string.Empty;

    public void Add(string id, string label, bool ok, string? detail = null) =>
        this.checks.Add(new PreflightCheck(id, label, ok, detail));

    public string ToLogString() => string.Join(
        " | ",
        this.checks.Select(c => $"{(c.Ok ? "OK" : "FAIL")} {c.Label}{(c.Detail is null ? string.Empty : $" ({c.Detail})")}"));
}
