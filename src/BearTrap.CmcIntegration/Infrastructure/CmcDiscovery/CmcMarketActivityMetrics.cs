using System.Globalization;
using System.Text.Json;

namespace BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;

public static class CmcMarketActivityMetrics
{
    public static JsonElement? FindInterval(CmcDiscoveryToken? token, string interval)
    {
        if (token?.AdditionalFields is not { } fields ||
            !fields.TryGetValue("sts", out var stats) || stats.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement? match = null;
        foreach (var item in stats.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("tp", out var value) || value.ValueKind != JsonValueKind.String ||
                value.GetString() != interval)
                continue;
            if (match is not null) return null;
            match = item;
        }
        return match;
    }

    public static decimal? ReadValue(JsonElement? stats, string name, bool count = false, bool signed = false)
    {
        if (stats is not { } entry || !entry.TryGetProperty(name, out var value) ||
            value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return null;

        return Parse(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), count, signed);
    }

    public static decimal? ReadPriceChangePercent(JsonElement? stats)
    {
        // BSC 5m swap verification confirms fractional pc despite TokenStatsDTO's percent example.
        var value = ReadValue(stats, "pc", signed: true);
        if (value is not { } raw || raw > decimal.MaxValue / 100m || raw < decimal.MinValue / 100m)
            return null;
        return raw * 100m;
    }

    public static decimal? Parse(string? text, bool count = false, bool signed = false)
    {
        if (text is null || !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            (!signed && number < 0) || (count && decimal.Truncate(number) != number))
            return null;
        var exponent = text.IndexOfAny(['e', 'E']);
        if (number == 0 && text.AsSpan(0, exponent < 0 ? text.Length : exponent).ContainsAny("123456789"))
            return null;
        return number;
    }
}
