using Microsoft.Extensions.Options;

namespace Verdict;

/// <summary>
/// Writing rules: rule sets, drafts compiled on save, test cases, test runs, Draft → In review → Active → Retired, with an approver
/// other than the author. Every call names the acting tenant (<c>null</c> for the operator, who looks after verified packs).
/// </summary>
public interface IVerdictAuthoring
{
    Task<RuleSet> CreateRuleSetAsync(Guid? tenant, string domain, IReadOnlyDictionary<string, string> scope, string name, Guid? baseRuleSetId = null, CancellationToken cancellationToken = default);

    Task<RuleSetVersion> SaveDraftAsync(Guid? tenant, Guid ruleSetId, RuleSetDefinition definition, DateOnly effectiveFrom, DateOnly? effectiveTo, string author, string? changeNote = null, CancellationToken cancellationToken = default);

    Task<RuleSetVersion> UpdateDraftAsync(Guid? tenant, Guid versionId, RuleSetDefinition definition, DateOnly effectiveFrom, DateOnly? effectiveTo, CancellationToken cancellationToken = default);

    Task<TestCase> AddTestCaseAsync(Guid? tenant, Guid ruleSetId, string name, DateOnly date, IReadOnlyDictionary<string, object?> facts, IReadOnlyDictionary<string, string?> expected, CancellationToken cancellationToken = default);

    Task<TestRun> RunTestsAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>Runs the tests; the version goes to review only when there are enough and all pass.</summary>
    Task<(RuleSetVersion Version, TestRun Run)> SubmitAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default);

    Task<RuleSetVersion> RejectAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>Activates a reviewed version. An open-ended predecessor that starts earlier is closed on the new start; any other overlap is refused.</summary>
    Task<RuleSetVersion> ApproveAsync(Guid? tenant, Guid versionId, string approver, CancellationToken cancellationToken = default);

    Task<RuleSetVersion> RetireAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default);
}

/// <summary>Rules added, removed and changed between two definitions, by name.</summary>
public sealed record RuleSetDiff(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> Changed, bool OtherwiseChanged, IReadOnlyList<string> TablesChanged)
{
    public static RuleSetDiff Compare(RuleSetDefinition from, RuleSetDefinition to)
    {
        string J(object? o) => System.Text.Json.JsonSerializer.Serialize(o, RuleSetDefinition.Json);
        var a = from.Rules.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var b = to.Rules.ToDictionary(r => r.Name, StringComparer.Ordinal);
        return new RuleSetDiff(
            b.Keys.Where(k => !a.ContainsKey(k)).ToList(),
            a.Keys.Where(k => !b.ContainsKey(k)).ToList(),
            b.Keys.Where(k => a.TryGetValue(k, out var r) && J(r) != J(b[k])).ToList(),
            J(from.Otherwise) != J(to.Otherwise),
            from.Tables.Keys.Union(to.Tables.Keys).Where(k => J(from.Tables.GetValueOrDefault(k)) != J(to.Tables.GetValueOrDefault(k))).Order(StringComparer.Ordinal).ToList());
    }
}

internal sealed class VerdictAuthoring(
    DomainRegistry domains, IVerdictStore store, VerdictCache cache, IEnumerable<IVerdictObserver> observers, IOptions<VerdictOptions> options, TimeProvider time) : IVerdictAuthoring
{
    public async Task<RuleSet> CreateRuleSetAsync(Guid? tenant, string domain, IReadOnlyDictionary<string, string> scope, string name, Guid? baseRuleSetId = null, CancellationToken cancellationToken = default)
    {
        var d = domains.Get(domain);
        var errors = scope.Keys.Where(k => !d.ScopeKeys.Contains(k)).Select(k => $"'{k}' is not a scope key of '{domain}'.").ToList();
        if (string.IsNullOrWhiteSpace(name)) errors.Add("A rule set needs a name.");
        if (baseRuleSetId is { } baseId)
        {
            var @base = await store.RuleSetAsync(tenant, baseId, cancellationToken);
            if (tenant is null) errors.Add("Only a tenant overrides a verified rule set.");
            else if (@base is null || !@base.IsVerified || @base.Domain != domain) errors.Add("The base must be a verified rule set of the same domain.");
        }

        if (errors.Count > 0) throw new VerdictValidationException(errors);
        var ruleSet = new RuleSet(Guid.CreateVersion7(), tenant, domain, scope, name) { BaseRuleSetId = baseRuleSetId };
        await store.AddRuleSetAsync(tenant, ruleSet, cancellationToken);
        cache.Invalidate(ruleSet.Id);
        return ruleSet;
    }

    public async Task<RuleSetVersion> SaveDraftAsync(Guid? tenant, Guid ruleSetId, RuleSetDefinition definition, DateOnly effectiveFrom, DateOnly? effectiveTo, string author, string? changeNote = null, CancellationToken cancellationToken = default)
    {
        var ruleSet = await Own(tenant, ruleSetId, cancellationToken);
        Check(ruleSet, definition, effectiveFrom, effectiveTo);
        var number = (await store.VersionsAsync(tenant, ruleSetId, cancellationToken)).Select(v => v.Number).DefaultIfEmpty(0).Max() + 1;
        var version = new RuleSetVersion(Guid.CreateVersion7(), ruleSetId, number, VersionStatus.Draft, effectiveFrom, effectiveTo, definition)
        {
            Author = author, ChangeNote = changeNote, CreatedAt = time.GetUtcNow(),
        };
        await store.SaveVersionsAsync(tenant, [version], cancellationToken);
        return version;
    }

    public async Task<RuleSetVersion> UpdateDraftAsync(Guid? tenant, Guid versionId, RuleSetDefinition definition, DateOnly effectiveFrom, DateOnly? effectiveTo, CancellationToken cancellationToken = default)
    {
        var (ruleSet, version) = await OwnVersion(tenant, versionId, cancellationToken);
        if (version.Status != VersionStatus.Draft) throw new VerdictException("Only a draft can be edited.");
        Check(ruleSet, definition, effectiveFrom, effectiveTo);
        var updated = version with { Definition = definition, Hash = definition.Hash(), EffectiveFrom = effectiveFrom, EffectiveTo = effectiveTo };
        await store.SaveVersionsAsync(tenant, [updated], cancellationToken);
        return updated;
    }

    public async Task<TestCase> AddTestCaseAsync(Guid? tenant, Guid ruleSetId, string name, DateOnly date, IReadOnlyDictionary<string, object?> facts, IReadOnlyDictionary<string, string?> expected, CancellationToken cancellationToken = default)
    {
        var ruleSet = await Own(tenant, ruleSetId, cancellationToken);
        var domain = domains.Get(ruleSet.Domain);
        CompiledRuleSet.Facts(domain, facts);
        var unknown = expected.Keys.Where(k => domain.Outputs.All(o => o.Name != k)).Select(k => $"Unknown output '{k}'.").ToList();
        if (unknown.Count > 0) throw new VerdictValidationException(unknown);
        var test = new TestCase(Guid.CreateVersion7(), ruleSetId, name, date, facts, expected);
        await store.SaveTestCaseAsync(tenant, test, cancellationToken);
        return test;
    }

    public async Task<TestRun> RunTestsAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default)
    {
        var (ruleSet, version) = await OwnVersion(tenant, versionId, cancellationToken);
        var domain = domains.Get(ruleSet.Domain);
        var results = new List<TestResult>();
        // A test belongs to the law of its date: it runs against the versions whose range holds that date.
        foreach (var test in (await store.TestCasesAsync(tenant, ruleSet.Id, cancellationToken)).Where(t => version.Covers(t.Date)))
        {
            try
            {
                var definition = await DefinitionForTestAsync(tenant, ruleSet, version, test.Date, cancellationToken);
                var compiled = CompiledRuleSet.Compile(domain, definition, options.Value, Guarded(ruleSet));
                var (matches, _) = await compiled.EvaluateAsync(CompiledRuleSet.Facts(domain, test.Facts), test.Date, cancellationToken);
                var actual = matches.Count > 0 ? matches[0].Outputs : new Dictionary<string, string?>();
                var passed = test.Expected.All(e => actual.TryGetValue(e.Key, out var a) ? a == e.Value : e.Value is null);
                results.Add(new TestResult(test.Id, test.Name, passed, actual, null));
            }
            catch (VerdictException e)
            {
                results.Add(new TestResult(test.Id, test.Name, false, new Dictionary<string, string?>(), e.Message));
            }
        }

        var run = new TestRun(Guid.CreateVersion7(), version.Id, time.GetUtcNow(), results);
        await store.SaveTestRunAsync(tenant, run, cancellationToken);
        return run;
    }

    public async Task<(RuleSetVersion Version, TestRun Run)> SubmitAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default)
    {
        var (ruleSet, version) = await OwnVersion(tenant, versionId, cancellationToken);
        if (version.Status != VersionStatus.Draft) throw new VerdictException("Only a draft can be submitted.");
        var run = await RunTestsAsync(tenant, versionId, cancellationToken);
        var minimum = domains.Get(ruleSet.Domain).MinimumTestCases;
        if (run.Results.Count < minimum) throw new VerdictValidationException([$"At least {minimum} test case(s) are needed before review."]);
        if (!run.Passed) throw new VerdictValidationException(run.Results.Where(r => !r.Passed).Select(r => $"Test '{r.Name}' failed{(r.Error is null ? "" : ": " + r.Error)}.").ToList());
        var submitted = version with { Status = VersionStatus.InReview };
        await store.SaveVersionsAsync(tenant, [submitted], cancellationToken);
        return (submitted, run);
    }

    public async Task<RuleSetVersion> RejectAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default)
    {
        var (_, version) = await OwnVersion(tenant, versionId, cancellationToken);
        if (version.Status != VersionStatus.InReview) throw new VerdictException("Only a version in review can be sent back.");
        var draft = version with { Status = VersionStatus.Draft };
        await store.SaveVersionsAsync(tenant, [draft], cancellationToken);
        return draft;
    }

    public async Task<RuleSetVersion> ApproveAsync(Guid? tenant, Guid versionId, string approver, CancellationToken cancellationToken = default)
    {
        var (ruleSet, version) = await OwnVersion(tenant, versionId, cancellationToken);
        if (version.Status != VersionStatus.InReview) throw new VerdictException("Only a version in review can be approved.");
        if (string.Equals(approver, version.Author, StringComparison.OrdinalIgnoreCase)) throw new VerdictException("The author cannot approve their own version.");

        var now = time.GetUtcNow();
        var active = version with { Status = VersionStatus.Active, Approver = approver, ActivatedAt = now };
        var changes = new List<RuleSetVersion>();
        foreach (var other in (await store.VersionsAsync(tenant, ruleSet.Id, cancellationToken)).Where(v => v.Status == VersionStatus.Active && v.Overlaps(active)))
        {
            if (other.EffectiveTo is null && other.EffectiveFrom < active.EffectiveFrom) changes.Add(other with { EffectiveTo = active.EffectiveFrom });
            else throw new VerdictException($"Version {other.Number} is active from {other.EffectiveFrom:yyyy-MM-dd} and would overlap; retire it or change the dates.");
        }

        changes.Add(active);
        await store.SaveVersionsAsync(tenant, changes, cancellationToken);
        foreach (var v in changes) cache.Invalidate(v.Id);
        cache.Invalidate(ruleSet.Id);

        var overriding = ruleSet.IsVerified ? (await store.OverridesOfAsync(ruleSet.Id, cancellationToken)).Select(r => r.Tenant!.Value).Distinct().ToList() : [];
        foreach (var observer in observers) await observer.ActivatedAsync(ruleSet, active, overriding, cancellationToken);
        return active;
    }

    public async Task<RuleSetVersion> RetireAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default)
    {
        var (_, version) = await OwnVersion(tenant, versionId, cancellationToken);
        if (version.Status != VersionStatus.Active) throw new VerdictException("Only an active version can be retired.");
        var retired = version with { Status = VersionStatus.Retired };
        await store.SaveVersionsAsync(tenant, [retired], cancellationToken);
        cache.Invalidate(version.Id);
        return retired;
    }

    private void Check(RuleSet ruleSet, RuleSetDefinition definition, DateOnly from, DateOnly? to)
    {
        if (to is { } end && end <= from) throw new VerdictValidationException(["The version must end after it starts."]);
        // An override is compiled alone here (its replaced rules may lean on the base's tables); the merge is checked by its tests.
        CompiledRuleSet.Compile(domains.Get(ruleSet.Domain), definition, options.Value, Guarded(ruleSet));
    }

    private bool Guarded(RuleSet ruleSet) => !ruleSet.IsVerified || options.Value.GuardVerifiedPacks;

    private async Task<RuleSetDefinition> DefinitionForTestAsync(Guid? tenant, RuleSet ruleSet, RuleSetVersion version, DateOnly date, CancellationToken cancellationToken)
    {
        if (ruleSet.BaseRuleSetId is not { } baseId) return version.Definition;
        var baseVersion = (await store.VersionsAsync(tenant, baseId, cancellationToken)).FirstOrDefault(v => v.Status == VersionStatus.Active && v.Covers(date));
        return baseVersion is null ? version.Definition : RuleSetDefinition.Merge(baseVersion.Definition, version.Definition);
    }

    private async Task<RuleSet> Own(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken)
    {
        var ruleSet = await store.RuleSetAsync(tenant, ruleSetId, cancellationToken);
        if (ruleSet is null || ruleSet.Tenant != tenant) throw new VerdictException("The rule set does not exist or is not the caller's.");
        return ruleSet;
    }

    private async Task<(RuleSet, RuleSetVersion)> OwnVersion(Guid? tenant, Guid versionId, CancellationToken cancellationToken)
    {
        var version = await store.VersionAsync(tenant, versionId, cancellationToken) ?? throw new VerdictException("The version does not exist.");
        return (await Own(tenant, version.RuleSetId, cancellationToken), version);
    }
}
