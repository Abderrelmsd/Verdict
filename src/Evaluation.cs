using Microsoft.Extensions.Options;

namespace Verdict;

/// <summary>A question to a domain: whose rules (tenant), which rule set (scope), the day, and the facts.</summary>
public sealed record VerdictRequest(Guid? Tenant, string Domain, IReadOnlyDictionary<string, string> Scope, DateOnly Date, IReadOnlyDictionary<string, object?> Facts)
{
    /// <summary>Return every rule's outcome, not only the ones that fired.</summary>
    public bool Explain { get; init; }
}

/// <summary>Which rules decided: the version, and the tenant override merged over it when there is one.</summary>
public sealed record VerdictSource(Guid RuleSetId, Guid VersionId, int Version, string Hash, bool Verified)
{
    public Guid? OverrideRuleSetId { get; init; }
    public Guid? OverrideVersionId { get; init; }
    public int? OverrideVersion { get; init; }
    public string? OverrideHash { get; init; }

    /// <summary><c>pack:sales.tax/3</c> or <c>tenant:sales.tax/1+pack:sales.tax/3</c>, to store on a document line.</summary>
    public string Describe(string domain) =>
        (OverrideVersion is { } o ? $"tenant:{domain}/{o}+" : "") + (Verified ? "pack" : "tenant") + $":{domain}/{Version}";
}

/// <summary>What a legally relevant decision keeps: enough to show, years later, why it came out as it did.</summary>
public sealed record VerdictSnapshot(string Domain, DateOnly Date, IReadOnlyDictionary<string, string?> Facts, VerdictSource Source, IReadOnlyList<string> RulesFired, IReadOnlyDictionary<string, string?> Outputs);

public sealed record VerdictMatch(string Rule, IReadOnlyDictionary<string, string?> Outputs);

public sealed record VerdictResult(bool Found, VerdictSource? Source, IReadOnlyList<VerdictMatch> Matches, IReadOnlyList<RuleTrace> Trace)
{
    /// <summary>The deciding outputs (first match; in AllMatches mode, the first match's).</summary>
    public IReadOnlyDictionary<string, string?> Outputs => Matches.Count > 0 ? Matches[0].Outputs : new Dictionary<string, string?>();

    public IReadOnlyList<string> RulesFired => Matches.Select(m => m.Rule).Where(r => r.Length > 0).ToList();

    public VerdictSnapshot? Snapshot { get; init; }

    public string? Output(string name) => Outputs.TryGetValue(name, out var v) ? v : null;

    internal static VerdictResult NotFound { get; } = new(false, null, [], []);
}

/// <summary>Asks a domain's rules.</summary>
public interface IVerdict
{
    Task<VerdictResult> EvaluateAsync(VerdictRequest request, CancellationToken cancellationToken = default);
}

internal sealed class VerdictEngine(DomainRegistry domains, IVerdictStore store, VerdictCache cache, IOptions<VerdictOptions> options) : IVerdict
{
    internal sealed record Resolution(RuleSet RuleSet, RuleSetVersion Version, RuleSet? Override, RuleSetVersion? OverrideVersion);

    private sealed record Candidates(IReadOnlyList<(RuleSet RuleSet, IReadOnlyList<RuleSetVersion> Active)> RuleSets);

    public async Task<VerdictResult> EvaluateAsync(VerdictRequest request, CancellationToken cancellationToken = default)
    {
        var domain = domains.Get(request.Domain);
        var facts = CompiledRuleSet.Facts(domain, request.Facts);
        var resolution = await ResolveAsync(request, cancellationToken);
        if (resolution is null) return VerdictResult.NotFound;

        var compiled = Compile(domain, resolution);
        var (matches, trace) = await compiled.EvaluateAsync(facts, request.Date, cancellationToken);
        var source = new VerdictSource(resolution.RuleSet.Id, resolution.Version.Id, resolution.Version.Number, resolution.Version.Hash, resolution.RuleSet.IsVerified)
        {
            OverrideRuleSetId = resolution.Override?.Id,
            OverrideVersionId = resolution.OverrideVersion?.Id,
            OverrideVersion = resolution.OverrideVersion?.Number,
            OverrideHash = resolution.OverrideVersion?.Hash,
        };

        var result = new VerdictResult(true, source, matches.Select(m => new VerdictMatch(m.Rule, m.Outputs)).ToList(),
            request.Explain ? trace : trace.Where(t => t.Matched || t.Error is not null).ToList());
        return domain.LegallyRelevant
            ? result with
            {
                Snapshot = new VerdictSnapshot(domain.Id, request.Date, facts.ToDictionary(f => f.Key, f => CompiledRuleSet.Text(f.Value)), source, result.RulesFired, result.Outputs),
            }
            : result;
    }

    internal CompiledRuleSet Compile(VerdictDomain domain, Resolution resolution)
    {
        var (key, versions) = resolution.OverrideVersion is { } o
            ? ($"{resolution.Version.Id}:{resolution.Version.Hash}+{o.Id}:{o.Hash}", new[] { resolution.Version.Id, o.Id })
            : ($"{resolution.Version.Id}:{resolution.Version.Hash}", new[] { resolution.Version.Id });
        return cache.GetOrCompile(key, versions, () =>
        {
            var definition = resolution.OverrideVersion is { } ov ? RuleSetDefinition.Merge(resolution.Version.Definition, ov.Definition) : resolution.Version.Definition;
            var guarded = !resolution.RuleSet.IsVerified || resolution.Override is not null || options.Value.GuardVerifiedPacks;
            var compiled = CompiledRuleSet.Compile(domain, definition, options.Value, guarded);
            if (resolution.OverrideVersion is { } x) compiled.OverrideRules = x.Definition.Rules.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            return compiled;
        });
    }

    /// <summary>The tenant's rule set first (merged over its base when it overrides one), then the verified pack; the most specific scope wins.</summary>
    private async Task<Resolution?> ResolveAsync(VerdictRequest request, CancellationToken cancellationToken)
    {
        var key = $"{request.Tenant}:{request.Domain}";
        if (!cache.TryGetResolution(key, out Candidates candidates))
        {
            var list = new List<(RuleSet, IReadOnlyList<RuleSetVersion>)>();
            foreach (var rs in await store.RuleSetsAsync(request.Tenant, request.Domain, cancellationToken))
                list.Add((rs, (await store.VersionsAsync(request.Tenant, rs.Id, cancellationToken)).Where(v => v.Status == VersionStatus.Active).ToList()));
            candidates = new Candidates(list);
            cache.SetResolution(key, candidates);
        }

        RuleSetVersion? On(RuleSet rs) => candidates.RuleSets.First(c => c.RuleSet.Id == rs.Id).Active.FirstOrDefault(v => v.Covers(request.Date));

        var matching = candidates.RuleSets.Select(c => c.RuleSet).Where(r => r.Matches(request.Scope)).OrderByDescending(r => r.Scope.Count).ToList();
        foreach (var own in matching.Where(r => r.Tenant is not null && r.Tenant == request.Tenant))
        {
            if (On(own) is not { } version) continue;
            if (own.BaseRuleSetId is { } baseId && candidates.RuleSets.FirstOrDefault(c => c.RuleSet.Id == baseId).RuleSet is { } @base && On(@base) is { } baseVersion)
                return new Resolution(@base, baseVersion, own, version);
            return new Resolution(own, version, null, null);
        }

        foreach (var pack in matching.Where(r => r.IsVerified))
            if (On(pack) is { } version) return new Resolution(pack, version, null, null);
        return null;
    }

}
