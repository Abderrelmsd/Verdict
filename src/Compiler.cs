using System.Globalization;
using System.Text;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using RulesEngine.Models;
using RE = RulesEngine.RulesEngine;

namespace Verdict;

/// <summary>One rule's part in a decision: whether it matched, and why not when it failed.</summary>
public sealed record RuleTrace(string Rule, bool Matched, string? Error, bool FromOverride = false);

internal sealed record RuleMatch(string Rule, IReadOnlyDictionary<string, string?> Outputs);

/// <summary>A definition compiled for its domain: a RulesEngine workflow plus compiled output expressions. Thread-safe.</summary>
internal sealed class CompiledRuleSet
{
    private const string Workflow = "verdict";
    private static readonly ReSettings Settings = new()
    {
        CustomTypes = [typeof(Tables), typeof(Math), typeof(DateTime)],
        EnableExceptionAsErrorMessage = true,
        UseFastExpressionCompiler = false,   // FastExpressionCompiler mis-compiles calls on parameters (null closures) and recurses on long expressions
    };

    private readonly VerdictDomain _domain;
    private readonly RE? _engine;
    private readonly Tables _tables;
    private readonly IReadOnlyList<RuleDefinition> _rules;
    private readonly Dictionary<(string Rule, string Output), Func<object[], object>> _computed = [];
    private readonly IReadOnlyDictionary<string, string>? _otherwise;
    private readonly TimeSpan? _timeout;

    public IReadOnlySet<string> OverrideRules { get; set; } = new HashSet<string>();

    private CompiledRuleSet(VerdictDomain domain, RuleSetDefinition definition, TimeSpan? timeout)
    {
        _domain = domain;
        _rules = definition.Rules;
        _otherwise = definition.Otherwise;
        _tables = new Tables(definition.Tables);
        _timeout = timeout;
        var workflow = new Workflow
        {
            WorkflowName = Workflow,
            Rules = definition.Rules.Select(r => new Rule
            {
                RuleName = r.Name,
                Expression = Condition(domain, r),
                RuleExpressionType = RuleExpressionType.LambdaExpression,
            }).ToList(),
        };
        // RulesEngine refuses a workflow without rules; a rule set of only an otherwise needs no engine.
        _engine = workflow.Rules.Any() ? new RE([workflow], Settings) : null;
    }

    /// <summary>Compiles, or lists everything wrong: unknown facts and outputs, bad literals, expressions that do not parse, guards.</summary>
    public static CompiledRuleSet Compile(VerdictDomain domain, RuleSetDefinition definition, VerdictOptions options, bool guarded)
    {
        var errors = new List<string>();
        var facts = domain.Facts.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var outputs = domain.Outputs.ToDictionary(o => o.Name, StringComparer.Ordinal);

        if (guarded && definition.Rules.Count > options.MaxRules) errors.Add($"At most {options.MaxRules} rules.");
        if (guarded && definition.Tables.Values.Sum(t => t.Rows.Count) > options.MaxTableRows) errors.Add($"At most {options.MaxTableRows} lookup rows.");
        foreach (var dup in definition.Rules.GroupBy(r => r.Name).Where(g => g.Count() > 1)) errors.Add($"Rule '{dup.Key}' is defined twice.");
        foreach (var (name, table) in definition.Tables)
            foreach (var (key, row) in table.Rows)
                if (row.Count != table.Columns.Count) errors.Add($"Table '{name}', row '{key}': {row.Count} cells for {table.Columns.Count} columns.");

        void CheckOutputs(string where, IReadOnlyDictionary<string, string> then, bool all)
        {
            foreach (var (name, value) in then)
            {
                if (!outputs.TryGetValue(name, out var output)) { errors.Add($"{where}: unknown output '{name}'."); continue; }
                if (!value.StartsWith('=') && !Parses(output.Type, value)) errors.Add($"{where}: '{value}' is not a {output.Type.ToString().ToLowerInvariant()} for '{name}'.");
                if (value.StartsWith('=')) Guard(where, value[1..]);
            }

            if (all) foreach (var required in domain.Outputs.Where(o => o.Required && !then.ContainsKey(o.Name))) errors.Add($"{where}: the required output '{required.Name}' is missing.");
        }

        void Guard(string where, string expression)
        {
            if (!guarded) return;
            if (expression.Length > options.MaxExpressionLength) errors.Add($"{where}: the expression is longer than {options.MaxExpressionLength} characters.");
            int depth = 0, deepest = 0;
            foreach (var c in expression) { if (c == '(') deepest = Math.Max(deepest, ++depth); else if (c == ')') depth--; }
            if (deepest > options.MaxNesting) errors.Add($"{where}: nested deeper than {options.MaxNesting}.");
            var operators = CountOperators(expression);
            if (operators > options.MaxOperators) errors.Add($"{where}: more than {options.MaxOperators} operators.");
        }

        foreach (var r in definition.Rules)
        {
            var where = $"Rule '{r.Name}'";
            if (r.When is not null && r.Expression is not null) errors.Add($"{where}: either a table row (when) or an expression, not both.");
            foreach (var (fact, value) in r.When ?? new Dictionary<string, string>())
            {
                if (!facts.TryGetValue(fact, out var f)) errors.Add($"{where}: unknown fact '{fact}'.");
                else if (!Parses(f.Type, value)) errors.Add($"{where}: '{value}' is not a {f.Type.ToString().ToLowerInvariant()} for '{fact}'.");
            }

            if (r.Expression is not null) Guard(where, r.Expression);
            if (!r.Disabled) CheckOutputs(where, r.Then, domain.Mode == EvaluationMode.FirstMatch);
        }

        if (definition.Otherwise is not null) CheckOutputs("Otherwise", definition.Otherwise, true);
        if (errors.Count > 0) throw new VerdictValidationException(errors);

        var compiled = new CompiledRuleSet(domain, definition, guarded ? options.EvaluationTimeout : null);
        var parameters = compiled._domain.Facts.Select(f => Expression.Parameter(ClrType(f), f.Name))
            .Append(Expression.Parameter(typeof(DateTime), "date")).Append(Expression.Parameter(typeof(Tables), "tables")).ToArray();
        foreach (var r in definition.Rules)
        {
            try { Lambda(Condition(domain, r), parameters, typeof(bool)); }
            catch (Exception e) when (e is not VerdictException) { errors.Add($"Rule '{r.Name}': {e.Message}"); }

            foreach (var (output, value) in r.Then.Where(t => t.Value.StartsWith('=')))
            {
                try { compiled._computed[(r.Name, output)] = Lambda(value[1..], parameters, typeof(object)); }
                catch (Exception e) when (e is not VerdictException) { errors.Add($"Rule '{r.Name}', output '{output}': {e.Message}"); }
            }
        }

        foreach (var (output, value) in definition.Otherwise?.Where(t => t.Value.StartsWith('=')) ?? [])
        {
            try { compiled._computed[("", output)] = Lambda(value[1..], parameters, typeof(object)); }
            catch (Exception e) when (e is not VerdictException) { errors.Add($"Otherwise, output '{output}': {e.Message}"); }
        }

        if (errors.Count > 0) throw new VerdictValidationException(errors);
        return compiled;
    }

    public async Task<(IReadOnlyList<RuleMatch> Matches, IReadOnlyList<RuleTrace> Trace)> EvaluateAsync(IReadOnlyDictionary<string, object?> facts, DateOnly date, CancellationToken cancellationToken)
    {
        var parameters = Parameters(facts, date);
        if (_engine is null)
        {
            var nothing = new List<RuleMatch>();
            if (_otherwise is not null) nothing.Add(new RuleMatch("", Outputs("", _otherwise, parameters.Select(p => p.Value).ToArray())));
            return (nothing, []);
        }

        var engine = _engine;
        var run = Task.Run(async () => await engine.ExecuteAllRulesAsync(Workflow, parameters), cancellationToken);
        List<RuleResultTree> results;
        try { results = _timeout is { } t ? await run.WaitAsync(t, cancellationToken) : await run.WaitAsync(cancellationToken); }
        catch (TimeoutException) { throw new VerdictException($"The rules took longer than {_timeout!.Value.TotalMilliseconds} ms."); }

        var values = parameters.Select(p => p.Value).ToArray();
        var trace = results.Select(r => new RuleTrace(r.Rule.RuleName, r.IsSuccess, string.IsNullOrEmpty(r.ExceptionMessage) ? null : r.ExceptionMessage, OverrideRules.Contains(r.Rule.RuleName))).ToList();
        var matches = new List<RuleMatch>();
        foreach (var rule in _rules)
        {
            if (!results.Any(r => r.Rule.RuleName == rule.Name && r.IsSuccess)) continue;
            matches.Add(new RuleMatch(rule.Name, Outputs(rule.Name, rule.Then, values)));
            if (_domain.Mode == EvaluationMode.FirstMatch) break;
        }

        if (matches.Count == 0 && _otherwise is not null) matches.Add(new RuleMatch("", Outputs("", _otherwise, values)));
        return (matches, trace);
    }

    private Dictionary<string, string?> Outputs(string rule, IReadOnlyDictionary<string, string> then, object[] values)
    {
        var outputs = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in then) outputs[name] = value.StartsWith('=') ? Text(_computed[(rule, name)](values)) : value;
        return outputs;
    }

    private static Type ClrType(FactDefinition f) => (f.Type, f.Required) switch
    {
        (FactType.Text, _) => typeof(string),
        (FactType.Number, true) => typeof(decimal),
        (FactType.Number, false) => typeof(decimal?),
        (FactType.Date, true) => typeof(DateTime),
        (FactType.Date, false) => typeof(DateTime?),
        (FactType.Boolean, true) => typeof(bool),
        _ => typeof(bool?),
    };

    /// <summary>Parses an expression over the parameters (as RulesEngine does, with Dynamic LINQ) into a delegate taking their values in order.</summary>
    private static Func<object[], object> Lambda(string expression, ParameterExpression[] parameters, Type result)
    {
        var lambda = DynamicExpressionParser.ParseLambda(ParsingConfig.Default, false, parameters, result == typeof(object) ? null : result, expression);
        var values = Expression.Parameter(typeof(object[]), "values");
        var call = Expression.Invoke(lambda, parameters.Select((p, i) => Expression.Convert(Expression.ArrayIndex(values, Expression.Constant(i)), p.Type)));
        return Expression.Lambda<Func<object[], object>>(Expression.Convert(call, typeof(object)), values).Compile();
    }

    /// <summary>Facts typed by the domain, optional ones nullable, then <c>date</c> and <c>tables</c>.</summary>
    private RuleParameter[] Parameters(IReadOnlyDictionary<string, object?> facts, DateOnly date)
    {
        var list = new List<RuleParameter>();
        foreach (var f in _domain.Facts)
        {
            facts.TryGetValue(f.Name, out var v);
            list.Add((f.Type, f.Required) switch
            {
                (FactType.Text, _) => RuleParameter.Create(f.Name, (string?)v),
                (FactType.Number, true) => RuleParameter.Create(f.Name, (decimal)v!),
                (FactType.Number, false) => RuleParameter.Create(f.Name, (decimal?)v),
                (FactType.Date, true) => RuleParameter.Create(f.Name, (DateTime)v!),
                (FactType.Date, false) => RuleParameter.Create(f.Name, (DateTime?)v),
                (FactType.Boolean, true) => RuleParameter.Create(f.Name, (bool)v!),
                _ => RuleParameter.Create(f.Name, (bool?)v),
            });
        }

        list.Add(RuleParameter.Create("date", date.ToDateTime(TimeOnly.MinValue)));
        list.Add(RuleParameter.Create("tables", _tables));
        return [.. list];
    }

    /// <summary>Checks and types the caller's facts: unknown or missing ones are errors, text is parsed by the fact's type.</summary>
    public static IReadOnlyDictionary<string, object?> Facts(VerdictDomain domain, IReadOnlyDictionary<string, object?> given)
    {
        var errors = new List<string>();
        var typed = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var name in given.Keys.Where(k => domain.Facts.All(f => f.Name != k))) errors.Add($"Unknown fact '{name}'.");
        foreach (var f in domain.Facts)
        {
            given.TryGetValue(f.Name, out var value);
            if (value is null)
            {
                if (f.Required) errors.Add($"The fact '{f.Name}' is required.");
                typed[f.Name] = null;
                continue;
            }

            try
            {
                typed[f.Name] = f.Type switch
                {
                    FactType.Text => value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture),
                    FactType.Number => value is string s ? decimal.Parse(s, NumberStyles.Number, CultureInfo.InvariantCulture) : Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                    FactType.Date => value switch
                    {
                        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                        DateTime dt => dt.Date,
                        string s => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue),
                        _ => throw new FormatException(),
                    },
                    FactType.Boolean => value is string s ? bool.Parse(s) : (bool)value,
                    _ => throw new FormatException(),
                };
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
            {
                errors.Add($"'{value}' is not a {f.Type.ToString().ToLowerInvariant()} for '{f.Name}'.");
            }
        }

        if (errors.Count > 0) throw new VerdictValidationException(errors);
        return typed;
    }

    /// <summary>A table row becomes <c>country == "EE" &amp;&amp; amount == 100m</c>; no condition is always true.</summary>
    internal static string Condition(VerdictDomain domain, RuleDefinition rule)
    {
        if (rule.Expression is { } e) return e;
        if (rule.When is not { Count: > 0 } when) return "true";
        var parts = new List<string>();
        foreach (var (fact, value) in when)
        {
            var type = domain.Facts.FirstOrDefault(f => f.Name == fact)?.Type ?? FactType.Text;
            parts.Add(type switch
            {
                FactType.Number => $"{fact} == {decimal.Parse(value, NumberStyles.Number, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)}m",
                FactType.Boolean => $"{fact} == {bool.Parse(value).ToString().ToLowerInvariant()}",
                FactType.Date => $"{fact} == DateTime({DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture):yyyy, M, d})",
                _ => $"{fact} == \"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"",
            });
        }

        return string.Join(" && ", parts);
    }

    private static bool Parses(FactType type, string value) => type switch
    {
        FactType.Number => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
        FactType.Date => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        FactType.Boolean => bool.TryParse(value, out _),
        _ => true,
    };

    private static int CountOperators(string expression)
    {
        var count = 0;
        var inString = false;
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (c == '"' && (i == 0 || expression[i - 1] != '\\')) inString = !inString;
            if (inString) continue;
            if ("&|=!<>".Contains(c) && i + 1 < expression.Length && "&|=".Contains(expression[i + 1])) { count++; i++; }
            else if ("<>+-*/%".Contains(c)) count++;
        }

        return count;
    }

    internal static string? Text(object? value) => value switch
    {
        null => null,
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        double d => ((decimal)d).ToString(CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
