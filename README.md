# Verdict

Rules as data, on Microsoft RulesEngine.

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

Benchmarks: `dotnet run -c Release --project bench -- --filter '*'` (the worst-case tenant rule set the guards allow).

Worst case (500 rules of 20 conditions, 20,000 lookup rows, the last rule matching) on an M-series Mac: 0.9 ms per warm
evaluation, about 1 s for a cold compile (once per version and instance, then cached).
