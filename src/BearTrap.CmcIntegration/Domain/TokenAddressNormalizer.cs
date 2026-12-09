namespace BearTrap.CmcIntegration.Domain;

public static class TokenAddressNormalizer
{
    public static string NormalizeAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return string.Empty;
        }

        var trimmed = address.Trim();
        if (!trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"0x{trimmed}";
        }

        return trimmed.ToLowerInvariant();
    }

    public static string Strip0xPrefix(string? address)
    {
        var normalized = NormalizeAddress(address);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        return normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? normalized[2..]
            : normalized;
    }
}