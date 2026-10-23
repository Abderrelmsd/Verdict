using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using static Verdict.Tests.Fixture;

namespace Verdict.Tests;

public sealed class PgFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _c;
    public bool Available { get; private set; }
    // xUnit rejects a null skip reason even when the test runs, so it is never null.
    public string Reason { get; private set; } = "Docker/Postgres unavailable";

    /// <summary>The application's role (row-level security applies) and the operator's (the superuser, which bypasses it).</summary>
    public NpgsqlDataSource? App { get; private set; }
    public NpgsqlDataSource? Operator { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _c = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await _c.StartAsync();
            Operator = NpgsqlDataSource.Create(_c.GetConnectionString());
            await new PostgresVerdictStore(Operator, new VerdictOptions(), Operator).EnsureSchemaAsync();
            await using (var cmd = Operator.CreateCommand("""
                CREATE ROLE verdict_app LOGIN PASSWORD 'app';
                GRANT USAGE ON SCHEMA verdict TO verdict_app;
                GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA verdict TO verdict_app;
                """)) await cmd.ExecuteNonQueryAsync();
            App = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_c.GetConnectionString()) { Username = "verdict_app", Password = "app" }.ConnectionString);
            Available = true;
        }
        catch (Exception ex) { Reason = "Docker/Postgres unavailable: " + ex.GetType().Name; }
    }

    public async ValueTask DisposeAsync()
    {
        if (App is not null) await App.DisposeAsync();
        if (Operator is not null) await Operator.DisposeAsync();
        if (_c is not null) await _c.DisposeAsync();
    }
}

public sealed class PostgresTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private ServiceProvider Build() => Fixture.Build(s => s.AddVerdictPostgresStore(pg.App!, pg.Operator!));

    [Fact]
    public async Task The_whole_lifecycle_runs_on_postgres()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var p = Build();
        var (rs, v1) = await ActivePackAsync(p);
        var verdict = p.GetRequiredService<IVerdict>();
        var books = await verdict.EvaluateAsync(new VerdictRequest(TenantA, "sales.tax", EE, new DateOnly(2026, 3, 1), Sale("books")));
        Assert.Equal("9", books.Output("rate"));

        var store = p.GetRequiredService<IVerdictStore>();
        var loaded = (await store.VersionAsync(TenantA, v1.Id))!;
        Assert.Equal(v1.Hash, loaded.Hash);
        Assert.Equal(v1.Definition.Hash(), loaded.Definition.Hash());
        Assert.True((await store.TestRunsAsync(null, v1.Id)).Single().Passed);
        await Assert.ThrowsAsync<VerdictException>(() => store.SaveVersionsAsync(null, [loaded with { Definition = EstonianVat("1"), Hash = EstonianVat("1").Hash() }]));
    }

    [Fact]
    public async Task Row_level_security_keeps_tenants_apart_and_verified_packs_read_only()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var p = Build();
        var (pack, _) = await ActivePackAsync(p);
        var authoring = p.GetRequiredService<IVerdictAuthoring>();
        var own = await authoring.CreateRuleSetAsync(TenantA, "sales.tax", EE, "A's rules", pack.Id);

        var store = new PostgresVerdictStore(pg.App!, new VerdictOptions());   // no operator path at all
        Assert.Contains(await store.RuleSetsAsync(TenantA, "sales.tax"), r => r.Id == own.Id);
        Assert.DoesNotContain(await store.RuleSetsAsync(TenantB, "sales.tax"), r => r.Id == own.Id);
        Assert.Contains(await store.RuleSetsAsync(TenantB, "sales.tax"), r => r.Id == pack.Id);

        // Even naming the row directly, the database refuses what the tenant may not write.
        await Assert.ThrowsAsync<VerdictException>(() => store.AddRuleSetAsync(null, new RuleSet(Guid.CreateVersion7(), null, "sales.tax", EE, "Fake pack")));
        await Assert.ThrowsAsync<VerdictException>(() => store.SaveVersionsAsync(TenantB,
            [new RuleSetVersion(Guid.CreateVersion7(), own.Id, 9, VersionStatus.Draft, Jan2026, null, EstonianVat()) { Author = "b" }]));
        await using var cmd = pg.App!.CreateCommand("SELECT count(*) FROM verdict.rule_sets WHERE tenant_id IS NOT NULL");
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());   // without a tenant set, no tenant's rows are visible
    }

    [Fact]
    public async Task The_exclusion_constraint_refuses_overlapping_active_ranges()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var p = Build();
        var (rs, v1) = await ActivePackAsync(p);
        var store = p.GetRequiredService<IVerdictStore>();
        var clash = new RuleSetVersion(Guid.CreateVersion7(), rs.Id, 99, VersionStatus.Active, new DateOnly(2026, 6, 1), null, EstonianVat()) { Author = "x" };
        var e = await Assert.ThrowsAsync<VerdictException>(() => store.SaveVersionsAsync(null, [clash]));
        Assert.Contains("overlap", e.Message);
    }
}
