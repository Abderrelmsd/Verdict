using System.Globalization;
using System.Linq.Dynamic.Core.CustomTypeProviders;

namespace Verdict;

/// <summary>A version's lookup tables, as rule expressions see them: <c>tables.Number("rates", category, "rate")</c>.</summary>
[DynamicLinqType]
public sealed class Tables
{
    private readonly IReadOnlyDictionary<string, LookupTable> _tables;

    internal Tables(IReadOnlyDictionary<string, LookupTable> tables) => _tables = tables;

    public bool Has(string table, string? key) => _tables.TryGetValue(table, out var t) && t.Rows.ContainsKey(key ?? "");

    /// <summary>The cell's text, or null when the row is missing.</summary>
    public string? Get(string table, string? key, string column)
    {
        if (!_tables.TryGetValue(table, out var t)) throw new VerdictException($"Unknown lookup table '{table}'.");
        var index = IndexOf(t, table, column);
        return t.Rows.TryGetValue(key ?? "", out var row) && index < row.Count ? row[index] : null;
    }

    /// <summary>The cell as a number; a missing row is 0.</summary>
    public decimal Number(string table, string? key, string column) =>
        Get(table, key, column) is { } text ? decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture) : 0m;

    private static int IndexOf(LookupTable t, string table, string column)
    {
        for (var i = 0; i < t.Columns.Count; i++) if (string.Equals(t.Columns[i], column, StringComparison.Ordinal)) return i;
        throw new VerdictException($"Lookup table '{table}' has no column '{column}'.");
    }
}
