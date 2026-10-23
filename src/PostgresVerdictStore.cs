using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Verdict;

/// <summary>
/// Rule sets in PostgreSQL, one schema (<see cref="VerdictOptions.Schema"/>). Row-level security lets a tenant read its rows and
/// the verified ones (no tenant) and write only its own; verified packs are written by the operator, through a data source whose
/// role bypasses RLS. An exclusion constraint keeps active ranges of a rule set from overlapping.
/// </summary>
public sealed class PostgresVerdictStore(NpgsqlDataSource dataSource, VerdictOptions options, NpgsqlDataSource? operatorDataSource = null) : IVerdictStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _s = "\"" + options.Schema.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>DDL for the schema, tables, constraints and policies (idempotent).</summary>
    public string SchemaSql()
    {
        var tenant = $"NULLIF(current_setting('{options.TenantSetting.Replace("'", "''", StringComparison.Ordinal)}', true), '')::uuid";
        var tables = new[] { "rule_sets", "rule_set_versions", "test_cases", "test_runs" };
        var policies = string.Join("\n", tables.Select(t => $"""
            ALTER TABLE {_s}.{t} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {_s}.{t} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS verdict_read ON {_s}.{t};
            CREATE POLICY verdict_read ON {_s}.{t} FOR SELECT USING (tenant_id IS NULL OR tenant_id = {tenant});
            DROP POLICY IF EXISTS verdict_write ON {_s}.{t};
            CREATE POLICY verdict_write ON {_s}.{t} FOR ALL USING (tenant_id = {tenant}) WITH CHECK (tenant_id = {tenant});
            """));
        return $"""
            CREATE EXTENSION IF NOT EXISTS btree_gist;
            CREATE SCHEMA IF NOT EXISTS {_s};
            CREATE TABLE IF NOT EXISTS {_s}.rule_sets (
                id uuid PRIMARY KEY, tenant_id uuid NULL, domain text NOT NULL, scope jsonb NOT NULL, name text NOT NULL,
                base_rule_set_id uuid NULL REFERENCES {_s}.rule_sets (id));
            CREATE INDEX IF NOT EXISTS rule_sets_domain ON {_s}.rule_sets (domain, tenant_id);
            CREATE TABLE IF NOT EXISTS {_s}.rule_set_versions (
                id uuid PRIMARY KEY, tenant_id uuid NULL, rule_set_id uuid NOT NULL REFERENCES {_s}.rule_sets (id), number int NOT NULL,
                status text NOT NULL, effective_from date NOT NULL, effective_to date NULL, definition jsonb NOT NULL, hash text NOT NULL,
                author text NOT NULL, approver text NULL, change_note text NULL, created_at timestamptz NOT NULL, activated_at timestamptz NULL,
                UNIQUE (rule_set_id, number),
                CONSTRAINT active_ranges_do_not_overlap EXCLUDE USING gist (rule_set_id WITH =, daterange(effective_from, effective_to, '[)') WITH &&)
                    WHERE (status = 'Active'));
            CREATE TABLE IF NOT EXISTS {_s}.test_cases (
                id uuid PRIMARY KEY, tenant_id uuid NULL, rule_set_id uuid NOT NULL REFERENCES {_s}.rule_sets (id), name text NOT NULL,
                date date NOT NULL, facts jsonb NOT NULL, expected jsonb NOT NULL);
            CREATE TABLE IF NOT EXISTS {_s}.test_runs (
                id uuid PRIMARY KEY, tenant_id uuid NULL, version_id uuid NOT NULL REFERENCES {_s}.rule_set_versions (id), at timestamptz NOT NULL,
                passed boolean NOT NULL, results jsonb NOT NULL);
            {policies}
            """;
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var cmd = (operatorDataSource ?? dataSource).CreateCommand(SchemaSql());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<T> RunAsync<T>(Guid? tenant, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var conn = await (tenant is null && operatorDataSource is not null ? operatorDataSource : dataSource).OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var set = new NpgsqlCommand("SELECT set_config(@name, @value, true)", conn, tx))
        {
            set.Parameters.AddWithValue("name", options.TenantSetting);
            set.Parameters.AddWithValue("value", tenant?.ToString() ?? "");
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        T result;
        try { result = await work(conn, tx); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ExclusionViolation) { throw new VerdictException("Two active versions of a rule set would overlap."); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege) { throw new VerdictException("The rule set does not exist or is not the caller's."); }

        await tx.CommitAsync(cancellationToken);
        return result;
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            if (value is string s && name.StartsWith("j_", StringComparison.Ordinal)) cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = s });
            else cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }

    private static async Task<List<T>> ReadAsync<T>(NpgsqlCommand cmd, Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using (cmd)
        {
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            var list = new List<T>();
            while (await reader.ReadAsync(cancellationToken)) list.Add(map(reader));
            return list;
        }
    }

    private const string RuleSetColumns = "id, tenant_id, domain, scope, name, base_rule_set_id";

    private static RuleSet MapRuleSet(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(3), Json)!, r.GetString(4))
        {
            BaseRuleSetId = r.IsDBNull(5) ? null : r.GetGuid(5),
        };

    private const string VersionColumns = "id, rule_set_id, number, status, effective_from, effective_to, definition, hash, author, approver, change_note, created_at, activated_at";

    private static RuleSetVersion MapVersion(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), Enum.Parse<VersionStatus>(r.GetString(3)), r.GetFieldValue<DateOnly>(4),
            r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5), RuleSetDefinition.FromJson(r.GetString(6)))
        {
            Hash = r.GetString(7), Author = r.GetString(8), Approver = r.IsDBNull(9) ? null : r.GetString(9), ChangeNote = r.IsDBNull(10) ? null : r.GetString(10),
            CreatedAt = r.GetFieldValue<DateTimeOffset>(11), ActivatedAt = r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12),
        };

    public Task<RuleSet?> RuleSetAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default) =>
        RunAsync(tenant, async (c, tx) => (await ReadAsync(Command(c, tx, $"SELECT {RuleSetColumns} FROM {_s}.rule_sets WHERE id = @id AND (tenant_id IS NULL OR tenant_id = @tenant)", ("id", id), ("tenant", tenant)), MapRuleSet, cancellationToken)).FirstOrDefault(), cancellationToken);

    public async Task<IReadOnlyList<RuleSet>> RuleSetsAsync(Guid? tenant, string domain, CancellationToken cancellationToken = default) =>
        await RunAsync(tenant, (c, tx) => ReadAsync(Command(c, tx, $"SELECT {RuleSetColumns} FROM {_s}.rule_sets WHERE domain = @domain AND (tenant_id IS NULL OR tenant_id = @tenant) ORDER BY id", ("domain", domain), ("tenant", tenant)), MapRuleSet, cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<RuleSet>> OverridesOfAsync(Guid baseRuleSetId, CancellationToken cancellationToken = default) =>
        await RunAsync(null, (c, tx) => ReadAsync(Command(c, tx, $"SELECT {RuleSetColumns} FROM {_s}.rule_sets WHERE base_rule_set_id = @id ORDER BY id", ("id", baseRuleSetId)), MapRuleSet, cancellationToken), cancellationToken);

    public Task AddRuleSetAsync(Guid? tenant, RuleSet ruleSet, CancellationToken cancellationToken = default)
    {
        if (ruleSet.Tenant != tenant) throw new VerdictException("A rule set belongs to the tenant that adds it.");
        return RunAsync(tenant, async (c, tx) =>
        {
            await using var cmd = Command(c, tx, $"INSERT INTO {_s}.rule_sets ({RuleSetColumns}) VALUES (@id, @tenant, @domain, @j_scope, @name, @base)",
                ("id", ruleSet.Id), ("tenant", ruleSet.Tenant), ("domain", ruleSet.Domain), ("j_scope", JsonSerializer.Serialize(ruleSet.Scope, Json)), ("name", ruleSet.Name), ("base", ruleSet.BaseRuleSetId));
            return await cmd.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public Task<RuleSetVersion?> VersionAsync(Guid? tenant, Guid id, CancellationToken cancellationToken = default) =>
        RunAsync(tenant, async (c, tx) => (await ReadAsync(Command(c, tx, $"SELECT {VersionColumns} FROM {_s}.rule_set_versions WHERE id = @id AND (tenant_id IS NULL OR tenant_id = @tenant)", ("id", id), ("tenant", tenant)), MapVersion, cancellationToken)).FirstOrDefault(), cancellationToken);

    public async Task<IReadOnlyList<RuleSetVersion>> VersionsAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default) =>
        await RunAsync(tenant, (c, tx) => ReadAsync(Command(c, tx, $"SELECT {VersionColumns} FROM {_s}.rule_set_versions WHERE rule_set_id = @id AND (tenant_id IS NULL OR tenant_id = @tenant) ORDER BY number", ("id", ruleSetId), ("tenant", tenant)), MapVersion, cancellationToken), cancellationToken);

    public Task SaveVersionsAsync(Guid? tenant, IReadOnlyList<RuleSetVersion> versions, CancellationToken cancellationToken = default) =>
        RunAsync(tenant, async (c, tx) =>
        {
            // Retiring and closing earlier versions first keeps the exclusion constraint satisfied at every statement.
            foreach (var v in versions.OrderBy(v => v.Status != VersionStatus.Active ? 0 : v.EffectiveTo is null ? 2 : 1))
            {
                await using var cmd = Command(c, tx, $"""
                    INSERT INTO {_s}.rule_set_versions (id, tenant_id, {VersionColumns[4..]})
                    SELECT @id, rs.tenant_id, @rs, @number, @status, @from, @to, @j_definition, @hash, @author, @approver, @note, @created, @activated
                    FROM {_s}.rule_sets rs WHERE rs.id = @rs AND rs.tenant_id IS NOT DISTINCT FROM @tenant
                    ON CONFLICT (id) DO UPDATE SET status = EXCLUDED.status, effective_from = EXCLUDED.effective_from, effective_to = EXCLUDED.effective_to,
                        definition = EXCLUDED.definition, hash = EXCLUDED.hash, approver = EXCLUDED.approver, change_note = EXCLUDED.change_note, activated_at = EXCLUDED.activated_at
                    WHERE {_s}.rule_set_versions.status IN ('Draft', 'InReview') OR {_s}.rule_set_versions.hash = EXCLUDED.hash
                    """,
                    ("id", v.Id), ("rs", v.RuleSetId), ("number", v.Number), ("status", v.Status.ToString()), ("from", v.EffectiveFrom), ("to", v.EffectiveTo),
                    ("j_definition", v.Definition.ToJson()), ("hash", v.Hash), ("author", v.Author), ("approver", v.Approver), ("note", v.ChangeNote),
                    ("created", v.CreatedAt), ("activated", v.ActivatedAt), ("tenant", tenant));
                if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
                    throw new VerdictException($"Version {v.Number} cannot be saved: the rule set is not the caller's, or the version is active and its rules cannot change.");
            }

            return 0;
        }, cancellationToken);

    public async Task<IReadOnlyList<TestCase>> TestCasesAsync(Guid? tenant, Guid ruleSetId, CancellationToken cancellationToken = default) =>
        await RunAsync(tenant, (c, tx) => ReadAsync(Command(c, tx, $"SELECT id, rule_set_id, name, date, facts, expected FROM {_s}.test_cases WHERE rule_set_id = @id AND (tenant_id IS NULL OR tenant_id = @tenant) ORDER BY name", ("id", ruleSetId), ("tenant", tenant)),
            r => new TestCase(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetFieldValue<DateOnly>(3),
                VerdictPacks.Normalize(JsonSerializer.Deserialize<Dictionary<string, object?>>(r.GetString(4), Json)!),
                JsonSerializer.Deserialize<Dictionary<string, string?>>(r.GetString(5), Json)!), cancellationToken), cancellationToken);

    public Task SaveTestCaseAsync(Guid? tenant, TestCase testCase, CancellationToken cancellationToken = default) =>
        RunAsync(tenant, async (c, tx) =>
        {
            await using var cmd = Command(c, tx, $"""
                INSERT INTO {_s}.test_cases (id, tenant_id, rule_set_id, name, date, facts, expected)
                SELECT @id, rs.tenant_id, @rs, @name, @date, @j_facts, @j_expected FROM {_s}.rule_sets rs WHERE rs.id = @rs AND rs.tenant_id IS NOT DISTINCT FROM @tenant
                ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, date = EXCLUDED.date, facts = EXCLUDED.facts, expected = EXCLUDED.expected
                """,
                ("id", testCase.Id), ("rs", testCase.RuleSetId), ("name", testCase.Name), ("date", testCase.Date),
                ("j_facts", JsonSerializer.Serialize(testCase.Facts, Json)), ("j_expected", JsonSerializer.Serialize(testCase.Expected, Json)), ("tenant", tenant));
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0) throw new VerdictException("The rule set does not exist or is not the caller's.");
            return 0;
        }, cancellationToken);

    public Task SaveTestRunAsync(Guid? tenant, TestRun run, CancellationToken cancellationToken = default) =>
        RunAsync(tenant, async (c, tx) =>
        {
            await using var cmd = Command(c, tx, $"""
                INSERT INTO {_s}.test_runs (id, tenant_id, version_id, at, passed, results)
                SELECT @id, v.tenant_id, @version, @at, @passed, @j_results FROM {_s}.rule_set_versions v WHERE v.id = @version
                """,
                ("id", run.Id), ("version", run.VersionId), ("at", run.At), ("passed", run.Passed), ("j_results", JsonSerializer.Serialize(run.Results, Json)));
            return await cmd.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);

    public async Task<IReadOnlyList<TestRun>> TestRunsAsync(Guid? tenant, Guid versionId, CancellationToken cancellationToken = default) =>
        await RunAsync(tenant, (c, tx) => ReadAsync(Command(c, tx, $"SELECT id, version_id, at, results FROM {_s}.test_runs WHERE version_id = @id ORDER BY at", ("id", versionId)),
            r => new TestRun(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2), JsonSerializer.Deserialize<List<TestResult>>(r.GetString(3), Json)!), cancellationToken), cancellationToken);
}
