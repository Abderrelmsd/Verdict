using System.Collections.Concurrent;

namespace Verdict;

/// <summary>
/// Where rule sets live. Every call names the acting tenant: a tenant sees its own rows and the verified packs (no tenant) and
/// writes only its own; <c>null</c> is the operator, who writes the verified packs.
/// </summary>
public interface IVerdictStore
{
    Task<RuleSet?> RuleSetAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default);

    /// <summary>The verified rule sets of a domain and the tenant's own.</summary>
    Task<IReadOnlyList<RuleSet>> RuleSetsAsync(Guid? tenant, string domain, CancellationToken cancellationToken = default);

    /// <summary>Tenant rule sets overriding a verified one, across tenants (operator path, to tell them about base changes).</summary>
    Task<IReadOnlyList<RuleSet>> OverridesOfAsync(Guid baseRuleSetId, CancellationToken cancellationToken = default);

    Task AddRuleSetAsync(Guid? tenant, RuleSet ruleSet, CancellationToken cancellationToken = default);

    Task<RuleSetVersion?> VersionAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RuleSetVersion>> VersionsAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default);

    /// <summary>Inserts or updates versions together. An active version's definition never changes; overlapping active ranges are refused.</summary>
    Task SaveVersionsAsync(Guid? tenant, IReadOnlyList<RuleSetVersion> versions, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TestCase>> TestCasesAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default);

    Task SaveTestCaseAsync(Guid? tenant, TestCase testCase, CancellationToken cancellationToken = default);

    Task SaveTestRunAsync(Guid? tenant, TestRun run, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TestRun>> TestRunsAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default);
}

/// <summary>An in-memory store with the same visibility and integrity rules as the Postgres one (tests, local tools).</summary>
public sealed class InMemoryVerdictStore : IVerdictStore
{
    private readonly ConcurrentDictionary<Guid, RuleSet> _ruleSets = new();
    private readonly ConcurrentDictionary<Guid, RuleSetVersion> _versions = new();
    private readonly ConcurrentDictionary<Guid, TestCase> _tests = new();
    private readonly ConcurrentDictionary<Guid, TestRun> _runs = new();
    private readonly Lock _lock = new();

    private static bool Visible(Guid? tenant, RuleSet r) => r.Tenant is null || r.Tenant == tenant;

    private RuleSet Writable(Guid? tenant, Guid ruleSetId) =>
        _ruleSets.TryGetValue(ruleSetId, out var r) && r.Tenant == tenant ? r : throw new VerdictException("The rule set does not exist or is not the caller's.");

    public Task<RuleSet?> RuleSetAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_ruleSets.TryGetValue(id, out var r) && Visible(tenant, r) ? r : null);

    public Task<IReadOnlyList<RuleSet>> RuleSetsAsync(Guid? tenant, string domain, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RuleSet>>(_ruleSets.Values.Where(r => r.Domain == domain && Visible(tenant, r)).OrderBy(r => r.Id).ToList());

    public Task<IReadOnlyList<RuleSet>> OverridesOfAsync(Guid baseRuleSetId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RuleSet>>(_ruleSets.Values.Where(r => r.BaseRuleSetId == baseRuleSetId).OrderBy(r => r.Id).ToList());

    public Task AddRuleSetAsync(Guid? tenant, RuleSet ruleSet, CancellationToken cancellationToken = default)
    {
        if (ruleSet.Tenant != tenant) throw new VerdictException("A rule set belongs to the tenant that adds it.");
        if (!_ruleSets.TryAdd(ruleSet.Id, ruleSet)) throw new VerdictException("The rule set exists already.");
        return Task.CompletedTask;
    }

    public Task<RuleSetVersion?> VersionAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_versions.TryGetValue(id, out var v) && _ruleSets.TryGetValue(v.RuleSetId, out var r) && Visible(tenant, r) ? v : null);

    public Task<IReadOnlyList<RuleSetVersion>> VersionsAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RuleSetVersion>>(_ruleSets.TryGetValue(ruleSetId, out var r) && Visible(tenant, r)
            ? _versions.Values.Where(v => v.RuleSetId == ruleSetId).OrderBy(v => v.Number).ToList()
            : []);

    public Task SaveVersionsAsync(Guid? tenant, IReadOnlyList<RuleSetVersion> versions, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var after = new Dictionary<Guid, RuleSetVersion>(_versions);
            foreach (var v in versions)
            {
                Writable(tenant, v.RuleSetId);
                if (after.TryGetValue(v.Id, out var existing) && existing.Status is VersionStatus.Active or VersionStatus.Retired && existing.Hash != v.Hash)
                    throw new VerdictException($"Version {existing.Number} is {existing.Status.ToString().ToLowerInvariant()}; its rules cannot change.");
                if (existing is null && after.Values.Any(x => x.RuleSetId == v.RuleSetId && x.Number == v.Number)) throw new VerdictException($"Version {v.Number} exists already.");
                after[v.Id] = v;
            }

            foreach (var group in after.Values.Where(v => v.Status == VersionStatus.Active).GroupBy(v => v.RuleSetId))
            {
                var active = group.OrderBy(v => v.EffectiveFrom).ToList();
                for (var i = 1; i < active.Count; i++)
                    if (active[i - 1].Overlaps(active[i])) throw new VerdictException("Two active versions of a rule set would overlap.");
            }

            foreach (var v in versions) _versions[v.Id] = v;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TestCase>> TestCasesAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TestCase>>(_ruleSets.TryGetValue(ruleSetId, out var r) && Visible(tenant, r)
            ? _tests.Values.Where(t => t.RuleSetId == ruleSetId).OrderBy(t => t.Name, StringComparer.Ordinal).ToList()
            : []);

    public Task SaveTestCaseAsync(Guid? tenant, TestCase testCase, CancellationToken cancellationToken = default)
    {
        Writable(tenant, testCase.RuleSetId);
        _tests[testCase.Id] = testCase;
        return Task.CompletedTask;
    }

    public Task SaveTestRunAsync(Guid? tenant, TestRun run, CancellationToken cancellationToken = default)
    {
        _runs[run.Id] = run;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TestRun>> TestRunsAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<TestRun>>(_runs.Values.Where(r => r.VersionId == versionId).OrderBy(r => r.At).ToList());
}
