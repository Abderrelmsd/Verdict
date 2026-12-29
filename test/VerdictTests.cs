using Cipher.Signing;
using Microsoft.Extensions.DependencyInjection;
using static Verdict.Tests.Fixture;

namespace Verdict.Tests;

public sealed class VerdictTests
{
    private static Task<VerdictResult> Ask(IServiceProvider p, Dictionary<string, object?> facts, Guid? tenant = null, DateOnly? date = null, bool explain = false) =>
        p.GetRequiredService<IVerdict>().EvaluateAsync(new VerdictRequest(tenant, "sales.tax", EE, date ?? new DateOnly(2026, 5, 1), facts) { Explain = explain });

    [Fact]
    public async Task Evaluates_expressions_table_rows_lookups_and_otherwise_in_order()
    {
        var p = Build();
        await ActivePackAsync(p);

        Assert.Equal("22", (await Ask(p, Sale())).Output("rate"));
        var books = await Ask(p, Sale("books"));
        Assert.Equal(("9", "reduced"), (books.Output("rate"), books.RulesFired.Single()));
        Assert.Equal("0", (await Ask(p, Sale("export"))).Output("rate"));
        var reverse = await Ask(p, Sale("books", "FI", vat: true));
        Assert.Equal(("AE", "reverse-charge"), (reverse.Output("code"), reverse.RulesFired.Single()));   // first match wins over the lookup
    }

    [Fact]
    public async Task Legally_relevant_decisions_keep_a_snapshot_and_explain_every_rule()
    {
        var p = Build();
        var (rs, v) = await ActivePackAsync(p);
        var result = await Ask(p, Sale("books"), explain: true);

        Assert.NotNull(result.Snapshot);
        Assert.Equal("books", result.Snapshot!.Facts["category"]);
        Assert.Equal(v.Hash, result.Snapshot.Source.Hash);
        Assert.Equal("pack:sales.tax/1", result.Source!.Describe("sales.tax"));
        Assert.Equal(["reverse-charge", "reduced", "zero"], result.Trace.Select(t => t.Rule));
        Assert.Equal([false, true, false], result.Trace.Select(t => t.Matched));
    }

    [Fact]
    public async Task Floating_point_facts_keep_the_number_a_person_means()
    {
        var p = Build();
        await ActivePackAsync(p, new RuleSetDefinition(
        [
            new RuleDefinition("exact", new Dictionary<string, string> { ["rate"] = "=amount * 0.1", ["code"] = "X" }) { When = new Dictionary<string, string> { ["amount"] = "19.99" } },
        ])
        {
            Otherwise = new Dictionary<string, string> { ["rate"] = "22" },
        });
        foreach (var amount in new object[] { 19.99, 19.99f, 19.99m, "19.99" })
        {
            var facts = Sale();
            facts["amount"] = amount;
            Assert.Equal(("X", "1.999"), ((await Ask(p, facts)).Output("code"), (await Ask(p, facts)).Output("rate")));
        }

        Assert.Equal(("0.1", "0.3", "0.1"), (CompiledRuleSet.Text(0.1), CompiledRuleSet.Text(0.1 + 0.2), CompiledRuleSet.Text(0.1f)));
    }

    [Fact]
    public async Task Facts_are_checked_against_the_domain()
    {
        var p = Build();
        await ActivePackAsync(p);
        var e = await Assert.ThrowsAsync<VerdictValidationException>(() => Ask(p, new Dictionary<string, object?> { ["category"] = "goods", ["colour"] = "red", ["amount"] = "lots" }));
        Assert.Equal(["Unknown fact 'colour'.", "The fact 'customerCountry' is required.", "'lots' is not a number for 'amount'."], e.Errors);
    }

    [Fact]
    public async Task Versions_resolve_by_date_and_a_law_change_closes_the_open_predecessor()
    {
        var p = Build();
        var (rs, v1) = await ActivePackAsync(p);
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        await authoring.AddTestCaseAsync(null, rs.Id, "standard 2027", new DateOnly(2027, 1, 1), Sale(), new Dictionary<string, string?> { ["rate"] = "24" });
        var v2 = await authoring.SaveDraftAsync(null, rs.Id, EstonianVat("24"), new DateOnly(2027, 1, 1), null, "author@example.test", "Standard rate 24% from 2027");

        // Only the 2027 test runs against v2; the 2026 one (22%) stays with v1.
        var store = p.GetRequiredService<IVerdictStore>();
        await authoring.SubmitAsync(null, v2.Id);
        await authoring.ApproveAsync(null, v2.Id, "reviewer@example.test");

        Assert.Equal("22", (await Ask(p, Sale(), date: new DateOnly(2026, 12, 31))).Output("rate"));
        Assert.Equal("24", (await Ask(p, Sale(), date: new DateOnly(2027, 1, 1))).Output("rate"));
        Assert.Equal(new DateOnly(2027, 1, 1), (await store.VersionAsync(null, v1.Id))!.EffectiveTo);
        Assert.False((await Ask(p, Sale(), date: new DateOnly(2025, 6, 1))).Found);
    }

    [Fact]
    public async Task The_lifecycle_needs_passing_tests_another_approver_and_keeps_active_versions_immutable()
    {
        var p = Build();
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        var rs = await authoring.CreateRuleSetAsync(null, "sales.tax", EE, "Estonian VAT");
        var v = await authoring.SaveDraftAsync(null, rs.Id, EstonianVat(), Jan2026, null, "author@example.test");

        Assert.Contains("At least 1 test case", (await Assert.ThrowsAsync<VerdictValidationException>(() => authoring.SubmitAsync(null, v.Id))).Message);
        await authoring.AddTestCaseAsync(null, rs.Id, "wrong", Jan2026, Sale(), new Dictionary<string, string?> { ["rate"] = "20" });
        Assert.Contains("Test 'wrong' failed", (await Assert.ThrowsAsync<VerdictValidationException>(() => authoring.SubmitAsync(null, v.Id))).Message);

        var store = p.GetRequiredService<IVerdictStore>();
        var wrong = (await store.TestCasesAsync(null, rs.Id)).Single();
        await store.SaveTestCaseAsync(null, wrong with { Expected = new Dictionary<string, string?> { ["rate"] = "22" } });
        await authoring.SubmitAsync(null, v.Id);
        await Assert.ThrowsAsync<VerdictException>(() => authoring.ApproveAsync(null, v.Id, "Author@Example.test"));
        var active = await authoring.ApproveAsync(null, v.Id, "reviewer@example.test");

        await Assert.ThrowsAsync<VerdictException>(() => authoring.UpdateDraftAsync(null, v.Id, EstonianVat("20"), Jan2026, null));
        await Assert.ThrowsAsync<VerdictException>(() => store.SaveVersionsAsync(null, [active with { Definition = EstonianVat("20"), Hash = EstonianVat("20").Hash() }]));
        Assert.Equal(VersionStatus.Retired, (await authoring.RetireAsync(null, v.Id)).Status);
        Assert.False((await Ask(p, Sale())).Found);
    }

    [Fact]
    public async Task Drafts_are_compiled_on_save_with_every_problem_listed()
    {
        var p = Build();
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        var rs = await authoring.CreateRuleSetAsync(null, "sales.tax", EE, "Estonian VAT");
        var bad = new RuleSetDefinition(
        [
            new RuleDefinition("a", new Dictionary<string, string> { ["rate"] = "x", ["colour"] = "red" }) { When = new Dictionary<string, string> { ["region"] = "north" } },
            new RuleDefinition("b", new Dictionary<string, string> { ["code"] = "S" }) { Expression = "nonsense +* (" },
        ]);

        var e = await Assert.ThrowsAsync<VerdictValidationException>(() => authoring.SaveDraftAsync(null, rs.Id, bad, Jan2026, null, "me"));
        Assert.Contains(e.Errors, x => x.Contains("unknown fact 'region'"));
        Assert.Contains(e.Errors, x => x.Contains("unknown output 'colour'"));
        Assert.Contains(e.Errors, x => x.Contains("'x' is not a number for 'rate'"));
        Assert.Contains(e.Errors, x => x.Contains("the required output 'rate' is missing"));

        var parse = await Assert.ThrowsAsync<VerdictValidationException>(() => authoring.SaveDraftAsync(null, rs.Id,
            new RuleSetDefinition([new RuleDefinition("b", new Dictionary<string, string> { ["rate"] = "1" }) { Expression = "nonsense > 3" }]), Jan2026, null, "me"));
        Assert.StartsWith("Rule 'b':", Assert.Single(parse.Errors));
    }

    [Fact]
    public async Task Tenant_overrides_replace_rules_by_name_inherit_the_rest_and_stay_with_their_tenant()
    {
        var notified = new List<(Guid RuleSet, IReadOnlyList<Guid> Tenants)>();
        var p = Build(s => s.AddSingleton<IVerdictObserver>(new Observer(notified)));
        var (pack, _) = await ActivePackAsync(p);
        var authoring = p.GetRequiredService<IVerdictAuthoring>();

        var own = await authoring.CreateRuleSetAsync(TenantA, "sales.tax", EE, "Our books rate", pack.Id);
        await authoring.AddTestCaseAsync(TenantA, own.Id, "books", Jan2026, Sale("books"), new Dictionary<string, string?> { ["rate"] = "5" });
        var draft = await authoring.SaveDraftAsync(TenantA, own.Id, new RuleSetDefinition(
        [
            new RuleDefinition("reduced", new Dictionary<string, string> { ["rate"] = "5", ["code"] = "S" }) { When = new Dictionary<string, string> { ["category"] = "books" } },
            new RuleDefinition("zero", new Dictionary<string, string>()) { Disabled = true },
        ]), Jan2026, null, "anna");
        await authoring.SubmitAsync(TenantA, draft.Id);
        await authoring.ApproveAsync(TenantA, draft.Id, "boss");

        var books = await Ask(p, Sale("books"), TenantA, explain: true);
        Assert.Equal("5", books.Output("rate"));
        Assert.Equal("tenant:sales.tax/1+pack:sales.tax/1", books.Source!.Describe("sales.tax"));
        Assert.True(books.Trace.Single(t => t.Rule == "reduced").FromOverride);
        Assert.Equal("22", (await Ask(p, Sale("export"), TenantA)).Output("rate"));        // "zero" is disabled for A
        Assert.Equal("22", (await Ask(p, Sale(), TenantA)).Output("rate"));               // inherited otherwise
        Assert.Equal("9", (await Ask(p, Sale("books"), TenantB)).Output("rate"));         // B still has the pack
        Assert.Equal("0", (await Ask(p, Sale("export"), TenantB)).Output("rate"));

        // B cannot touch A's rules; the operator is told which tenants override the pack when it changes.
        await Assert.ThrowsAsync<VerdictException>(() => authoring.SaveDraftAsync(TenantB, own.Id, EstonianVat(), Jan2026, null, "x"));
        await authoring.AddTestCaseAsync(null, pack.Id, "standard 2027", new DateOnly(2027, 1, 1), Sale(), new Dictionary<string, string?> { ["rate"] = "24" });
        var v2 = await authoring.SaveDraftAsync(null, pack.Id, EstonianVat("24"), new DateOnly(2027, 1, 1), null, "author@example.test");
        await authoring.SubmitAsync(null, v2.Id);
        await authoring.ApproveAsync(null, v2.Id, "reviewer@example.test");
        Assert.Equal([TenantA], notified.Last().Tenants);
    }

    private sealed class Observer(List<(Guid, IReadOnlyList<Guid>)> into) : IVerdictObserver
    {
        public Task ActivatedAsync(RuleSet ruleSet, RuleSetVersion version, IReadOnlyList<Guid> overridingTenants, CancellationToken cancellationToken)
        {
            into.Add((ruleSet.Id, overridingTenants));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task All_matches_mode_collects_every_matching_rule()
    {
        var p = Build();
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        var rs = await authoring.CreateRuleSetAsync(null, "purchases.checks", EE, "Invoice checks");
        var v = await authoring.SaveDraftAsync(null, rs.Id, new RuleSetDefinition(
        [
            new RuleDefinition("large", new Dictionary<string, string> { ["check"] = "second-approval" }) { Expression = "amount >= 10000" },
            new RuleDefinition("new-supplier", new Dictionary<string, string> { ["check"] = "verify-bank-account" }) { Expression = "supplierNew" },
            new RuleDefinition("tiny", new Dictionary<string, string> { ["check"] = "none" }) { Expression = "amount < 10" },
        ]), Jan2026, null, "a");
        await authoring.SubmitAsync(null, v.Id);
        await authoring.ApproveAsync(null, v.Id, "b");

        var result = await p.GetRequiredService<IVerdict>().EvaluateAsync(new VerdictRequest(null, "purchases.checks", EE, Jan2026, new Dictionary<string, object?> { ["amount"] = 25000m, ["supplierNew"] = true }));
        Assert.Equal(["second-approval", "verify-bank-account"], result.Matches.Select(m => m.Outputs["check"]));
        Assert.Null(result.Snapshot);
    }

    [Fact]
    public async Task Guards_limit_tenant_rules_and_evaluation_time()
    {
        var p = Build(options: o => { o.MaxRules = 2; o.MaxOperators = 3; });
        var (pack, _) = await ActivePackAsync(p);   // verified packs are not guarded by default
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        var own = await authoring.CreateRuleSetAsync(TenantA, "sales.tax", EE, "Ours");
        var e = await Assert.ThrowsAsync<VerdictValidationException>(() => authoring.SaveDraftAsync(TenantA, own.Id, new RuleSetDefinition(
        [
            new RuleDefinition("a", new Dictionary<string, string> { ["rate"] = "1" }) { Expression = "category == \"a\" || category == \"b\" || category == \"c\"" },
            new RuleDefinition("b", new Dictionary<string, string> { ["rate"] = "1" }),
            new RuleDefinition("c", new Dictionary<string, string> { ["rate"] = "1" }),
        ]), Jan2026, null, "x"));
        Assert.Contains("At most 2 rules.", e.Errors);
        Assert.Contains(e.Errors, x => x.Contains("more than 3 operators"));

        var slow = Build(options: o => { o.EvaluationTimeout = TimeSpan.FromTicks(1); o.GuardVerifiedPacks = true; o.MaxOperators = 10_000; o.MaxExpressionLength = 1_000_000; });
        var heavy = string.Join(" || ", Enumerable.Range(0, 400).Select(i => $"tables.Has(\"rates\", category + \"{i}\")"));
        // Planted straight in the store: its own tests could not pass in 100 ns.
        var store = slow.GetRequiredService<IVerdictStore>();
        var rs = new RuleSet(Guid.CreateVersion7(), null, "sales.tax", EE, "Heavy");
        await store.AddRuleSetAsync(null, rs);
        await store.SaveVersionsAsync(null, [new RuleSetVersion(Guid.CreateVersion7(), rs.Id, 1, VersionStatus.Active, Jan2026, null,
            EstonianVat() with { Rules = [new RuleDefinition("heavy", new Dictionary<string, string> { ["rate"] = "1" }) { Expression = heavy }] })]);
        var timeout = await Assert.ThrowsAnyAsync<Exception>(() => Ask(slow, Sale("nothing")));
        Assert.Contains("longer than", timeout.Message + (timeout.InnerException?.Message ?? ""));
    }

    [Fact]
    public async Task Compiled_rule_sets_are_cached_bounded_and_invalidated()
    {
        var p = Build(options: o => o.CacheSize = 50);
        var (_, v) = await ActivePackAsync(p);
        var cache = p.GetRequiredService<VerdictCache>();
        await Ask(p, Sale());
        var before = cache.Count;
        await Ask(p, Sale("books"));
        Assert.Equal(before, cache.Count);
        cache.Invalidate(v.Id);
        Assert.True(cache.Count < before);
        Assert.Equal("22", (await Ask(p, Sale())).Output("rate"));
    }

    [Fact]
    public async Task Signed_packs_import_only_with_a_trusted_signature_and_passing_tests()
    {
        var source = Build();
        var (rs, _) = await ActivePackAsync(source);
        var signatures = source.GetRequiredService<IDigitalSignatureService>();
        var (priv, pub) = signatures.CreateKeyPair();
        var pack = await source.GetRequiredService<IVerdictPacks>().ExportAsync([rs.Id], "ee", "1.0.0", priv);
        var file = SignedPack.FromJson(pack.ToJson());

        var target = Build();
        var packs = target.GetRequiredService<IVerdictPacks>();
        await Assert.ThrowsAsync<VerdictException>(() => packs.ImportAsync(file, signatures.CreateKeyPair().PublicKeyPem));
        var tampered = file with { Content = Convert.ToBase64String(Convert.FromBase64String(file.Content).Select((b, i) => i == 40 ? (byte)(b ^ 1) : b).ToArray()) };
        await Assert.ThrowsAsync<VerdictException>(() => packs.ImportAsync(tampered, pub));
        Assert.False((await Ask(target, Sale())).Found);

        var imported = await packs.ImportAsync(file, pub);
        Assert.Equal((1, 1, 0), (imported.RuleSets, imported.VersionsAdded, imported.VersionsUnchanged));
        Assert.Equal("9", (await Ask(target, Sale("books"))).Output("rate"));
        Assert.Equal(0, (await packs.ImportAsync(file, pub)).VersionsAdded);
        Assert.StartsWith("pack:ee@1.0.0", (await target.GetRequiredService<IVerdictStore>().VersionsAsync(null, rs.Id)).Single().Approver);
    }

    [Fact]
    public void Interim_decision_tables_read_as_rule_sets()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            { "domain": "core.numbering", "rules": [ { "when": { "documentType": "invoice" }, "then": { "gapless": "true" } } ], "otherwise": { "gapless": "false" } }
            """);
        var definition = RuleSetDefinition.FromDecisionTable(doc.RootElement);
        Assert.Equal("rule-1", definition.Rules.Single().Name);
        Assert.Equal("invoice", definition.Rules.Single().When!["documentType"]);
        Assert.Equal("false", definition.Otherwise!["gapless"]);
        Assert.Equal("documentType == \"invoice\"", CompiledRuleSet.Condition(new VerdictDomain("core.numbering", [new FactDefinition("documentType", FactType.Text)], []), definition.Rules[0]));
    }

    [Fact]
    public void Diff_names_added_removed_and_changed_rules()
    {
        var a = EstonianVat();
        var b = EstonianVat("24") with { Rules = [.. a.Rules.Skip(1), new RuleDefinition("new", new Dictionary<string, string> { ["rate"] = "1" })] };
        var diff = RuleSetDiff.Compare(a, b);
        Assert.Equal(["new"], diff.Added);
        Assert.Equal(["reverse-charge"], diff.Removed);
        Assert.Empty(diff.Changed);
        Assert.True(diff.OtherwiseChanged);
    }

    [Fact]
    public async Task A_rule_set_of_only_an_otherwise_gives_its_outputs()
    {
        var p = Build();
        await ActivePackAsync(p, new RuleSetDefinition([]) { Otherwise = new Dictionary<string, string> { ["rate"] = "22", ["code"] = "S" } });
        var result = await Ask(p, Sale("anything"));
        Assert.Equal(("22", ""), (result.Output("rate"), result.Matches.Single().Rule));
        Assert.Empty(result.RulesFired);
    }
}
