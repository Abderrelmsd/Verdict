namespace Verdict;

/// <summary>Limits on rule sets (guards apply to tenant rules; verified packs only when <see cref="GuardVerifiedPacks"/>) and the cache.</summary>
public sealed class VerdictOptions
{
    public int MaxRules { get; set; } = 500;
    public int MaxExpressionLength { get; set; } = 2_000;

    /// <summary>Deepest nesting of parentheses in an expression.</summary>
    public int MaxNesting { get; set; } = 12;

    /// <summary>Most operators (&&, ||, comparisons, arithmetic) in an expression.</summary>
    public int MaxOperators { get; set; } = 64;

    public int MaxTableRows { get; set; } = 20_000;
    public TimeSpan EvaluationTimeout { get; set; } = TimeSpan.FromMilliseconds(250);
    public bool GuardVerifiedPacks { get; set; }

    /// <summary>Compiled rule sets kept in memory per instance.</summary>
    public int CacheSize { get; set; } = 2_000;

    /// <summary>How long a resolution (which versions apply to a tenant and domain) is reused before it is read again.</summary>
    public TimeSpan ResolutionCacheDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Postgres: the schema and the setting carrying the tenant (as Bedrock sets it).</summary>
    public string Schema { get; set; } = "verdict";
    public string TenantSetting { get; set; } = "app.tenant_id";
}
