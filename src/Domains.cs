namespace Verdict;

public enum FactType { Text, Number, Date, Boolean }

/// <summary>A fact the caller supplies; rules read it by name. Optional facts may be missing (null).</summary>
public sealed record FactDefinition(string Name, FactType Type, bool Required = true);

/// <summary>An output a rule may set.</summary>
public sealed record OutputDefinition(string Name, FactType Type, bool Required = false);

public enum EvaluationMode
{
    /// <summary>Rules in order; the first that matches decides (else the rule set's <c>Otherwise</c>).</summary>
    FirstMatch,

    /// <summary>Every matching rule contributes (a list of checks, applicable surcharges).</summary>
    AllMatches,
}

/// <summary>
/// A kind of decision a module asks for (<c>sales.tax</c>), registered in code: the facts it gives, the outputs it reads, and
/// how rules combine. Legally relevant domains keep a full snapshot of every decision.
/// </summary>
public sealed record VerdictDomain(string Id, IReadOnlyList<FactDefinition> Facts, IReadOnlyList<OutputDefinition> Outputs)
{
    public EvaluationMode Mode { get; init; } = EvaluationMode.FirstMatch;

    /// <summary>Tax, numbering, VAT return mapping: the caller stores the facts, version, rules fired and outputs.</summary>
    public bool LegallyRelevant { get; init; }

    /// <summary>Scope keys a rule set of this domain is indexed by (jurisdiction, document type).</summary>
    public IReadOnlyList<string> ScopeKeys { get; init; } = ["jurisdiction"];

    /// <summary>Test cases a version needs before it may be submitted for review.</summary>
    public int MinimumTestCases { get; init; } = 1;
}

/// <summary>The domains registered by every module.</summary>
public sealed class DomainRegistry
{
    private readonly Dictionary<string, VerdictDomain> _domains = new(StringComparer.Ordinal);

    public DomainRegistry(IEnumerable<VerdictDomain> domains)
    {
        foreach (var d in domains)
        {
            if (!_domains.TryAdd(d.Id, d)) throw new InvalidOperationException($"Verdict domain '{d.Id}' is registered twice.");
            var names = d.Facts.Select(f => f.Name).Concat(["date", "tables"]).ToList();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Count) throw new InvalidOperationException($"Domain '{d.Id}' repeats a fact name or uses a reserved one (date, tables).");
        }
    }

    public IReadOnlyCollection<VerdictDomain> All => _domains.Values;

    public VerdictDomain Get(string id) => _domains.TryGetValue(id, out var d) ? d : throw new VerdictException($"Unknown Verdict domain '{id}'.");

    public bool TryGet(string id, out VerdictDomain domain) => _domains.TryGetValue(id, out domain!);
}

public class VerdictException(string message) : Exception(message);

/// <summary>A definition or a request is invalid; every problem is listed.</summary>
public sealed class VerdictValidationException(IReadOnlyList<string> errors) : VerdictException(string.Join("; ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
