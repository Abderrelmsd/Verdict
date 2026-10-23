using System.Text;
using System.Text.Json;
using Cipher.Signing;

namespace Verdict;

/// <summary>A verified rule set as a pack carries it: the active versions and the tests they passed.</summary>
public sealed record PackRuleSet(RuleSet RuleSet, IReadOnlyList<RuleSetVersion> Versions, IReadOnlyList<TestCase> Tests);

public sealed record VerdictPack(string Name, string Version, DateTimeOffset CreatedAt, IReadOnlyList<PackRuleSet> RuleSets)
{
    public string Format { get; init; } = "verdict-pack/1";
}

/// <summary>A pack's bytes and their ES256 signature, as files carry it.</summary>
public sealed record SignedPack(string Content, string Signature, string Algorithm = DigitalSignature.Es256)
{
    public string ToJson() => JsonSerializer.Serialize(this, RuleSetDefinition.Json);

    public static SignedPack FromJson(string json) => JsonSerializer.Deserialize<SignedPack>(json, RuleSetDefinition.Json) ?? throw new VerdictException("Empty pack.");
}

public sealed record PackImport(string Name, string Version, int RuleSets, int VersionsAdded, int VersionsUnchanged);

/// <summary>Exports verified rule sets signed with the publisher's key, and imports only packs whose signature verifies.</summary>
public interface IVerdictPacks
{
    Task<SignedPack> ExportAsync(IReadOnlyList<Guid> ruleSetIds, string name, string version, string privateKeyPem, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies the signature against the trusted key, re-runs every version's tests, and only then stores the rule sets as
    /// verified with their versions active (approved as <c>pack:name@version</c>). Nothing is stored when anything fails.
    /// </summary>
    Task<PackImport> ImportAsync(SignedPack pack, string trustedPublicKeyPem, CancellationToken cancellationToken = default);
}

internal sealed class VerdictPacks(DomainRegistry domains, IVerdictStore store, VerdictCache cache, IDigitalSignatureService signatures, Microsoft.Extensions.Options.IOptions<VerdictOptions> options, TimeProvider time) : IVerdictPacks
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<SignedPack> ExportAsync(IReadOnlyList<Guid> ruleSetIds, string name, string version, string privateKeyPem, CancellationToken cancellationToken = default)
    {
        var sets = new List<PackRuleSet>();
        foreach (var id in ruleSetIds)
        {
            var rs = await store.RuleSetAsync(null, id, cancellationToken) ?? throw new VerdictException($"Unknown rule set {id}.");
            if (!rs.IsVerified) throw new VerdictException("Only verified rule sets go into a pack.");
            var versions = (await store.VersionsAsync(null, id, cancellationToken)).Where(v => v.Status == VersionStatus.Active).ToList();
            sets.Add(new PackRuleSet(rs, versions, await store.TestCasesAsync(null, id, cancellationToken)));
        }

        var content = JsonSerializer.SerializeToUtf8Bytes(new VerdictPack(name, version, time.GetUtcNow(), sets), Json);
        return new SignedPack(Convert.ToBase64String(content), Convert.ToBase64String(signatures.Sign(privateKeyPem, content)));
    }

    public async Task<PackImport> ImportAsync(SignedPack pack, string trustedPublicKeyPem, CancellationToken cancellationToken = default)
    {
        byte[] content, signature;
        try { (content, signature) = (Convert.FromBase64String(pack.Content), Convert.FromBase64String(pack.Signature)); }
        catch (FormatException) { throw new VerdictException("The pack is not readable."); }
        if (pack.Algorithm != DigitalSignature.Es256 || !signatures.Verify(trustedPublicKeyPem, content, signature)) throw new VerdictException("The pack's signature does not verify; it was not imported.");

        var parsed = JsonSerializer.Deserialize<VerdictPack>(content, Json) ?? throw new VerdictException("Empty pack.");
        if (parsed.Format != "verdict-pack/1") throw new VerdictException($"Unknown pack format '{parsed.Format}'.");

        // Check everything first: domains known, definitions compile, tests pass.
        var errors = new List<string>();
        foreach (var set in parsed.RuleSets)
        {
            if (set.RuleSet.Tenant is not null) { errors.Add($"'{set.RuleSet.Name}' belongs to a tenant."); continue; }
            if (!domains.TryGet(set.RuleSet.Domain, out var domain)) { errors.Add($"'{set.RuleSet.Name}': unknown domain '{set.RuleSet.Domain}'."); continue; }
            foreach (var v in set.Versions)
            {
                if (v.RuleSetId != set.RuleSet.Id || v.Hash != v.Definition.Hash()) { errors.Add($"'{set.RuleSet.Name}' v{v.Number} is inconsistent."); continue; }
                try
                {
                    var compiled = CompiledRuleSet.Compile(domain, v.Definition, options.Value, options.Value.GuardVerifiedPacks);
                    foreach (var test in set.Tests.Where(t => v.Covers(t.Date)))
                    {
                        var (matches, _) = await compiled.EvaluateAsync(CompiledRuleSet.Facts(domain, Normalize(test.Facts)), test.Date, cancellationToken);
                        var actual = matches.Count > 0 ? matches[0].Outputs : new Dictionary<string, string?>();
                        if (!test.Expected.All(e => actual.TryGetValue(e.Key, out var a) ? a == e.Value : e.Value is null))
                            errors.Add($"'{set.RuleSet.Name}' v{v.Number}: test '{test.Name}' failed.");
                    }
                }
                catch (VerdictException e) { errors.Add($"'{set.RuleSet.Name}' v{v.Number}: {e.Message}"); }
            }
        }

        if (errors.Count > 0) throw new VerdictValidationException(errors);

        int added = 0, unchanged = 0;
        foreach (var set in parsed.RuleSets)
        {
            if (await store.RuleSetAsync(null, set.RuleSet.Id, cancellationToken) is null) await store.AddRuleSetAsync(null, set.RuleSet with { BaseRuleSetId = null }, cancellationToken);
            var existing = (await store.VersionsAsync(null, set.RuleSet.Id, cancellationToken)).ToDictionary(v => v.Id);
            var changes = new List<RuleSetVersion>();
            foreach (var v in set.Versions)
            {
                if (existing.TryGetValue(v.Id, out var known) && known.Hash == v.Hash && known.Status == VersionStatus.Active && known.EffectiveTo == v.EffectiveTo) { unchanged++; continue; }
                changes.Add(v with { Status = VersionStatus.Active, Approver = $"pack:{parsed.Name}@{parsed.Version}", ActivatedAt = time.GetUtcNow() });
                added++;
            }

            // Active versions the pack no longer carries are retired, so the pack's ranges win.
            changes.AddRange(existing.Values.Where(e => e.Status == VersionStatus.Active && set.Versions.All(v => v.Id != e.Id)).Select(e => e with { Status = VersionStatus.Retired }));
            if (changes.Count > 0) await store.SaveVersionsAsync(null, changes, cancellationToken);
            foreach (var t in set.Tests) await store.SaveTestCaseAsync(null, t, cancellationToken);
            foreach (var v in changes) cache.Invalidate(v.Id);
        }

        cache.Invalidate(Guid.Empty);
        return new PackImport(parsed.Name, parsed.Version, parsed.RuleSets.Count, added, unchanged);
    }

    /// <summary>Facts read back from JSON are elements; make them plain values.</summary>
    internal static IReadOnlyDictionary<string, object?> Normalize(IReadOnlyDictionary<string, object?> facts) =>
        facts.ToDictionary(f => f.Key, f => f.Value is JsonElement e ? e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Number => e.GetDecimal(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => (object?)e.GetRawText(),
        } : f.Value);
}
