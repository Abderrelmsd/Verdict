# Verdict

Rules as data, on Microsoft RulesEngine.

## Install

```bash
dotnet add package Verdict
```

Requires .NET 10. Packages are published to GitHub Packages, so the feed needs signing in: set `GITHUB_USER` and `GITHUB_TOKEN` (a personal access token with `read:packages`) and use the `nuget.config` in this repository as a template.

## Quick start

```csharp
services.AddCipher();      // signed packs use Cipher's digital-signature service
services.AddVerdict();     // in-memory store; add AddVerdictPostgresStore(...) for PostgreSQL
services.AddVerdictDomain(new VerdictDomain("sales.tax",
    [new FactDefinition("category", FactType.Text)],
    [new OutputDefinition("rate", FactType.Number, Required: true)]));

// Author a verified rule set: export is 0%, everything else 22%.
var estonia = new Dictionary<string, string> { ["jurisdiction"] = "EE" };
var ruleSet = await authoring.CreateRuleSetAsync(null, "sales.tax", estonia, "Estonian VAT");
await authoring.AddTestCaseAsync(null, ruleSet.Id, "standard", new DateOnly(2026, 1, 1),
    new Dictionary<string, object?> { ["category"] = "goods" }, new Dictionary<string, string?> { ["rate"] = "22" });

var draft = await authoring.SaveDraftAsync(null, ruleSet.Id, new RuleSetDefinition(
[
    new RuleDefinition("export", new Dictionary<string, string> { ["rate"] = "0" })
        { When = new Dictionary<string, string> { ["category"] = "export" } },
])
{
    Otherwise = new Dictionary<string, string> { ["rate"] = "22" },
}, new DateOnly(2026, 1, 1), null, "author@example.com");

await authoring.SubmitAsync(null, draft.Id);                          // the tests must pass
await authoring.ApproveAsync(null, draft.Id, "reviewer@example.com");  // approved by someone else

var result = await verdict.EvaluateAsync(new VerdictRequest(tenantId, "sales.tax", estonia,
    new DateOnly(2026, 6, 1), new Dictionary<string, object?> { ["category"] = "export" }));
Console.WriteLine(result.Output("rate"));   // 0
```

`authoring` is an `IVerdictAuthoring` and `verdict` an `IVerdict`, both resolved from the container. The first argument of the authoring calls is the tenant; `null` means a verified pack that every tenant inherits.

## What it does

- **Domains** are registered in code (`AddVerdictDomain`): the facts a module gives, the outputs it reads, first-match or
  all-matches, and whether decisions are legally relevant (then each result carries a snapshot: facts, version, hash, rules
  fired, outputs).
- **Rule sets** have a scope (jurisdiction, document type) and an owner: a verified pack (no tenant) or a tenant. A tenant's
  rule set may override a verified one rule by rule (replace or disable by name) and inherits the rest.
- **Versions** hold the rules (decision-table rows or RulesEngine expressions; outputs may be `=expressions`), the outputs when
  none matches and the lookup tables (`tables.Number("rates", category, "rate")`). Draft → In review (tests must pass) →
  Active (approved by someone else; never edited again) → Retired, with effective dates. Activating a successor closes an
  open-ended predecessor; any other overlap is refused (in Postgres by an exclusion constraint).
- **Resolution:** tenant first (merged over its base), then the verified pack, the most specific scope, the version covering the date.
- **Explain traces**, **diffs**, **signed packs** (ES256 with Cipher; imported only when the signature verifies and the tests pass),
  a **bounded compiled cache** with invalidation, and **guards** for tenant rules (rules, length, nesting, operators, table rows,
  evaluation time).
- **Stores:** in memory, or PostgreSQL with row-level security (`AddVerdictPostgresStore`, `SchemaSql()`).

## Benchmarks

Benchmarks: `dotnet run -c Release --project bench -- --filter '*'` (the worst-case tenant rule set the guards allow).

Worst case (500 rules of 20 conditions, 20,000 lookup rows, the last rule matching) on an M-series Mac: 0.9 ms per warm
evaluation, about 1 s for a cold compile (once per version and instance, then cached).

## License

MIT. See [LICENSE](LICENSE).
