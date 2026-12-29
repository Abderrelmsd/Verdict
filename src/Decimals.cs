using System.Globalization;

namespace Verdict;

/// <summary>
/// Floating-point values as the decimal a person means: 19.99 stays 19.99. Since .NET 11 a cast or Convert.ToDecimal gives the
/// exact binary value (19.989999999999998…), so these go through the shortest text of 15 (float: 7) significant digits.
/// </summary>
internal static class Decimals
{
    public static decimal From(object value) => value switch
    {
        double d => Parse(d.ToString("G15", CultureInfo.InvariantCulture)),
        float f => Parse(f.ToString("G7", CultureInfo.InvariantCulture)),
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    };

    private static decimal Parse(string text) => decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
}
