using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verdict;

/// <summary>
/// One rule. Its condition is either <see cref="When"/> (a decision-table row: each fact equals a value) or
/// <see cref="Expression"/> (a RulesEngine lambda over the facts, <c>date</c> and <c>tables</c>, e.g.
/// <c>amount &gt; tables.Number("limits", country, "threshold")</c>). Neither means always. Output values are text; a value
/// starting with <c>=</c> is an expression (<c>=amount * 0.22</c>).
/// </summary>
public sealed record RuleDefinition(string Name, IReadOnlyDictionary<string, string> Then)
{
    public IReadOnlyDictionary<string, string>? When { get; init; }
    public string? Expression { get; init; }
    public string? Description { get; init; }

    /// <summary>In a tenant override: drop the base rule of this name instead of replacing it.</summary>
    public bool Disabled { get; init; }
}

/// <summary>A table of rows by key (rates per category, thresholds per country), versioned with the rules.</summary>
public sealed record LookupTable(IReadOnlyList<string> Columns, IReadOnlyDictionary<string, IReadOnlyList<string>> Rows);

/// <summary>What a version holds: rules in order, the outputs when none matches, and its lookup tables.</summary>
public sealed record RuleSetDefinition(IReadOnlyList<RuleDefinition> Rules)
{
    public IReadOnlyDictionary<string, string>? Otherwise { get; init; }
    public IReadOnlyDictionary<string, LookupTable> Tables { get; init; } = new Dictionary<string, LookupTable>();

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static RuleSetDefinition FromJson(string json) => JsonSerializer.Deserialize<RuleSetDefinition>(json, Json) ?? throw new VerdictException("Empty rule set definition.");

    /// <summary>SHA-256 of the definition: what was compiled and evaluated, for snapshots and caches.</summary>
    public string Hash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ToJson())));

    /// <summary>
    /// Reads the interim decision-table format (<c>{ "rules": [{ "when": {...}, "then": {...} }], "otherwise": {...} }</c>) that
    /// country packs used before Verdict; rules are named <c>rule-1</c>, <c>rule-2</c>… unless they carry a name.
    /// </summary>
    public static RuleSetDefinition FromDecisionTable(JsonElement table)
    {
        static Dictionary<string, string> Strings(JsonElement e) =>
            e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText(), StringComparer.Ordinal);

        var rules = new List<RuleDefinition>();
        if (table.TryGetProperty("rules", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var r in list.EnumerateArray())
            {
                i++;
                var name = r.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : $"rule-{i}";
                rules.Add(new RuleDefinition(name, r.TryGetProperty("then", out var then) ? Strings(then) : [])
                {
                    When = r.TryGetProperty("when", out var when) && when.ValueKind == JsonValueKind.Object ? Strings(when) : null,
                });
            }
        }

        return new RuleSetDefinition(rules)
        {
            Otherwise = table.TryGetProperty("otherwise", out var o) && o.ValueKind == JsonValueKind.Object ? Strings(o) : null,
        };
    }

    /// <summary>The base's rules with the override's replacing them by name (or dropping them when disabled), new ones appended.</summary>
    internal static RuleSetDefinition Merge(RuleSetDefinition @base, RuleSetDefinition overrides)
    {
        var byName = overrides.Rules.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var rules = new List<RuleDefinition>();
        foreach (var r in @base.Rules)
        {
            if (!byName.Remove(r.Name, out var replacement)) rules.Add(r);
            else if (!replacement.Disabled) rules.Add(replacement);
        }

        rules.AddRange(overrides.Rules.Where(r => byName.ContainsKey(r.Name) && !r.Disabled));
        var tables = new Dictionary<string, LookupTable>(@base.Tables, StringComparer.Ordinal);
        foreach (var (k, v) in overrides.Tables) tables[k] = v;
        return new RuleSetDefinition(rules) { Otherwise = overrides.Otherwise ?? @base.Otherwise, Tables = tables };
    }
}
