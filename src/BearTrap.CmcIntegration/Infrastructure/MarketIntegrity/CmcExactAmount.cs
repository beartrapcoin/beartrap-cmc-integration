using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

internal readonly record struct CmcExactAmount(BigInteger Units, int Scale)
{
    private static readonly Regex NumberPattern = new(
        @"^(?<sign>[+-]?)(?<whole>\d+)(?:\.(?<fraction>\d+))?(?:[eE](?<exponent>[+-]?\d+))?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool TryParse(JsonElement? element, out CmcExactAmount result)
    {
        result = default;
        if (element is not { } value || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return false;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return TryParseText(text, false, out result);
    }

    public static bool TryParseNonNegative(string? text, out CmcExactAmount result) =>
        TryParseText(text, true, out result);

    private static bool TryParseText(string? text, bool allowZero, out CmcExactAmount result)
    {
        result = default;
        if (string.IsNullOrEmpty(text) || text.Length > 256)
            return false;
        var match = NumberPattern.Match(text);
        if (!match.Success || match.Groups["sign"].Value == "-")
            return false;
        var exponentText = match.Groups["exponent"].Value;
        var exponent = 0;
        if (exponentText.Length > 0 &&
            (!int.TryParse(exponentText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) ||
             exponent is < -128 or > 128))
            return false;
        var fraction = match.Groups["fraction"].Value;
        var digits = match.Groups["whole"].Value + fraction;
        if (!BigInteger.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var units) ||
            units < 0 || !allowZero && units.IsZero)
            return false;
        var scale = fraction.Length - exponent;
        if (scale < 0)
        {
            units *= BigInteger.Pow(10, -scale);
            scale = 0;
        }
        result = Canonical(units, scale);
        return true;
    }

    public CmcExactAmount Add(CmcExactAmount other)
    {
        var scale = Math.Max(Scale, other.Scale);
        return Canonical(Units * BigInteger.Pow(10, scale - Scale) +
            other.Units * BigInteger.Pow(10, scale - other.Scale), scale);
    }

    public bool AtLeast(decimal threshold)
    {
        if (!TryParseNonNegative(threshold.ToString(CultureInfo.InvariantCulture), out var value))
            throw new InvalidDataException("A validated amount threshold is invalid.");
        var scale = Math.Max(Scale, value.Scale);
        return Units * BigInteger.Pow(10, scale - Scale) >= value.Units * BigInteger.Pow(10, scale - value.Scale);
    }

    public override string ToString()
    {
        var digits = Units.ToString(CultureInfo.InvariantCulture);
        if (Scale == 0) return digits;
        if (digits.Length <= Scale) digits = digits.PadLeft(Scale + 1, '0');
        return digits.Insert(digits.Length - Scale, ".");
    }

    private static CmcExactAmount Canonical(BigInteger units, int scale)
    {
        while (scale > 0 && units % 10 == 0)
        {
            units /= 10;
            scale--;
        }
        return new(units, scale);
    }
}
