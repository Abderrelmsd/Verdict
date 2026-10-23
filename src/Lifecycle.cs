namespace Verdict;

public enum VersionStatus { Draft, InReview, Active, Retired }

/// <summary>
/// A rule set: a domain, its scope (jurisdiction EE, document type invoice) and its owner. Verified packs have no tenant; a
/// tenant's rule set either stands alone or overrides a verified one rule by rule (<see cref="BaseRuleSetId"/>).
/// </summary>
public sealed record RuleSet(Guid Id, Guid? Tenant, string Domain, IReadOnlyDictionary<string, string> Scope, string Name)
{
    public Guid? BaseRuleSetId { get; init; }

    public bool IsVerified => Tenant is null;

    internal bool Matches(IReadOnlyDictionary<string, string> scope) =>
        Scope.All(s => scope.TryGetValue(s.Key, out var v) && string.Equals(v, s.Value, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A version of a rule set's definition. Effective from <see cref="EffectiveFrom"/> (inclusive) to <see cref="EffectiveTo"/>
/// (exclusive; null is open). Immutable once active, except that activating a successor closes an open end.
/// </summary>
public sealed record RuleSetVersion(Guid Id, Guid RuleSetId, int Number, VersionStatus Status, DateOnly EffectiveFrom, DateOnly? EffectiveTo, RuleSetDefinition Definition)
{
    public string Hash { get; init; } = Definition.Hash();
    public string Author { get; init; } = "";
    public string? Approver { get; init; }
    public string? ChangeNote { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }

    public bool Covers(DateOnly date) => EffectiveFrom <= date && (EffectiveTo is null || date < EffectiveTo);

    internal bool Overlaps(RuleSetVersion other) =>
        EffectiveFrom < (other.EffectiveTo ?? DateOnly.MaxValue) && other.EffectiveFrom < (EffectiveTo ?? DateOnly.MaxValue);
}

/// <summary>Facts on a date and the outputs a rule set must give; every new version runs them.</summary>
public sealed record TestCase(Guid Id, Guid RuleSetId, string Name, DateOnly Date, IReadOnlyDictionary<string, object?> Facts, IReadOnlyDictionary<string, string?> Expected);

public sealed record TestResult(Guid TestCaseId, string Name, bool Passed, IReadOnlyDictionary<string, string?> Actual, string? Error);

public sealed record TestRun(Guid Id, Guid VersionId, DateTimeOffset At, IReadOnlyList<TestResult> Results)
{
    public bool Passed => Results.All(r => r.Passed);
}
