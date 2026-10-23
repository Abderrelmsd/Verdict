using Cipher;
using Microsoft.Extensions.DependencyInjection;

namespace Verdict.Tests;

internal static class Fixture
{
    public static readonly Guid TenantA = Guid.Parse("01900000-0000-7000-8000-00000000000a");
    public static readonly Guid TenantB = Guid.Parse("01900000-0000-7000-8000-00000000000b");
    public static readonly DateOnly Jan2026 = new(2026, 1, 1);
    public static readonly Dictionary<string, string> EE = new() { ["jurisdiction"] = "EE" };

    public static readonly VerdictDomain Tax = new("sales.tax",
        [new FactDefinition("category", FactType.Text), new FactDefinition("customerCountry", FactType.Text), new FactDefinition("hasVatNumber", FactType.Boolean, Required: false), new FactDefinition("amount", FactType.Number, Required: false)],
        [new OutputDefinition("rate", FactType.Number, Required: true), new OutputDefinition("code", FactType.Text), new OutputDefinition("note", FactType.Text)])
    {
        LegallyRelevant = true,
    };

    public static readonly VerdictDomain Checks = new("purchases.checks",
        [new FactDefinition("amount", FactType.Number), new FactDefinition("supplierNew", FactType.Boolean)],
        [new OutputDefinition("check", FactType.Text)])
    {
        Mode = EvaluationMode.AllMatches, MinimumTestCases = 0,
    };

    public static RuleSetDefinition EstonianVat(string standard = "22") => new(
    [
        new RuleDefinition("reverse-charge", new Dictionary<string, string> { ["rate"] = "0", ["code"] = "AE", ["note"] = "Reverse charge" })
        {
            Expression = "customerCountry != \"EE\" && hasVatNumber == true",
        },
        new RuleDefinition("reduced", new Dictionary<string, string> { ["rate"] = "=tables.Number(\"rates\", category, \"rate\")", ["code"] = "S" })
        {
            Expression = "tables.Has(\"rates\", category)",
        },
        new RuleDefinition("zero", new Dictionary<string, string> { ["rate"] = "0", ["code"] = "Z" }) { When = new Dictionary<string, string> { ["category"] = "export" } },
    ])
    {
        Otherwise = new Dictionary<string, string> { ["rate"] = standard, ["code"] = "S" },
        Tables = new Dictionary<string, LookupTable>
        {
            ["rates"] = new(["rate"], new Dictionary<string, IReadOnlyList<string>> { ["books"] = ["9"], ["accommodation"] = ["13"] }),
        },
    };

    public static Dictionary<string, object?> Sale(string category = "goods", string country = "EE", bool? vat = null) =>
        new() { ["category"] = category, ["customerCountry"] = country, ["hasVatNumber"] = vat };

    public static ServiceProvider Build(Action<IServiceCollection>? extra = null, Action<VerdictOptions>? options = null)
    {
        var services = new ServiceCollection();
        services.AddCipher();
        services.AddVerdict(options);
        services.AddVerdictDomain(Tax);
        services.AddVerdictDomain(Checks);
        extra?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>A verified Estonian VAT rule set with one active version from 2026, tested.</summary>
    public static async Task<(RuleSet RuleSet, RuleSetVersion Version)> ActivePackAsync(IServiceProvider provider, RuleSetDefinition? definition = null, DateOnly? from = null)
    {
        var authoring = provider.GetRequiredService<IVerdictAuthoring>();
        var rs = await authoring.CreateRuleSetAsync(null, "sales.tax", EE, "Estonian VAT");
        await authoring.AddTestCaseAsync(null, rs.Id, "standard", Jan2026, Sale(), new Dictionary<string, string?> { ["rate"] = "22" });
        var v = await authoring.SaveDraftAsync(null, rs.Id, definition ?? EstonianVat(), from ?? Jan2026, null, "author@example.test");
        await authoring.SubmitAsync(null, v.Id);
        return (rs, await authoring.ApproveAsync(null, v.Id, "reviewer@example.test"));
    }
}
