using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Microsoft.Extensions.DependencyInjection;
using Verdict;

BenchmarkSwitcher.FromAssembly(typeof(WorstCaseTenantRules).Assembly).Run(args);

/// <summary>
/// The worst case the guards allow a tenant: the maximum number of rules, each near the operator limit, over a full lookup
/// table, where only the last rule matches. Evaluation of a warm (compiled, cached) rule set, and a cold compile.
/// </summary>
[MemoryDiagnoser]
public class WorstCaseTenantRules
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Dictionary<string, string> Scope = new() { ["jurisdiction"] = "EE" };
    private static readonly VerdictDomain Domain = new("bench.tax",
        [new FactDefinition("category", FactType.Text), new FactDefinition("country", FactType.Text), new FactDefinition("amount", FactType.Number)],
        [new OutputDefinition("rate", FactType.Number, Required: true)]) { MinimumTestCases = 0 };

    private IVerdict _verdict = null!;
    private VerdictRequest _request = null!;
    private RuleSetDefinition _definition = null!;
    private VerdictOptions _options = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _options = new VerdictOptions();
        var rows = Enumerable.Range(0, _options.MaxTableRows).ToDictionary(i => $"c{i}", i => (IReadOnlyList<string>)[(i % 30).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var rules = Enumerable.Range(0, _options.MaxRules).Select(i => new RuleDefinition($"r{i}", new Dictionary<string, string> { ["rate"] = "=tables.Number(\"rates\", category, \"rate\")" })
        {
            Expression = string.Join(" && ", Enumerable.Range(0, 10).Select(j => $"(amount > {i * 10 + j} || country == \"X{j}\")")) + (i == _options.MaxRules - 1 ? " || true" : " && category == \"none\""),
        }).ToList();
        _definition = new RuleSetDefinition(rules) { Tables = new Dictionary<string, LookupTable> { ["rates"] = new(["rate"], rows) } };

        var services = new ServiceCollection();
        services.AddVerdict(o => o.EvaluationTimeout = TimeSpan.FromSeconds(5));
        services.AddVerdictDomain(Domain);
        var provider = services.BuildServiceProvider();
        var authoring = provider.GetRequiredService<IVerdictAuthoring>();
        var rs = await authoring.CreateRuleSetAsync(Tenant, Domain.Id, Scope, "Worst case");
        var v = await authoring.SaveDraftAsync(Tenant, rs.Id, _definition, new DateOnly(2026, 1, 1), null, "a");
        await authoring.SubmitAsync(Tenant, v.Id);
        await authoring.ApproveAsync(Tenant, v.Id, "b");
        _verdict = provider.GetRequiredService<IVerdict>();
        _request = new VerdictRequest(Tenant, Domain.Id, Scope, new DateOnly(2026, 6, 1), new Dictionary<string, object?> { ["category"] = "c19999", ["country"] = "EE", ["amount"] = 1m });
        await _verdict.EvaluateAsync(_request);
    }

    [Benchmark]
    public Task<VerdictResult> Evaluate_warm() => _verdict.EvaluateAsync(_request);

    [Benchmark]
    public object Compile_cold() => CompiledRuleSet.Compile(Domain, _definition, _options, guarded: true);
}
