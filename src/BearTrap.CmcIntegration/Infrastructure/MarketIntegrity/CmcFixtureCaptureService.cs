using System.Text.Json;
using System.Security.Cryptography;
using BearTrap.CmcIntegration.Domain;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

internal enum CmcFixtureCaptureKind
{
    TransactionPage,
    Holders,
    TokenDetail
}

internal sealed record CmcFixtureCaptureRequest(
    CmcFixtureCaptureKind Kind, string TokenAddress, int? PageNumber = null, int? PageLimit = null,
    Guid? CaptureId = null, string? RequestCursor = null);

internal sealed record CmcTransactionFixtureProvenance(
    Guid CaptureId, int PageNumber, string? RequestCursor, string ResponseSha256);

public sealed class CmcFixtureCaptureService(
    IOptionsMonitor<MarketIntegrityOptions> options,
    IHostEnvironment environment,
    CmcOfflineMode? offlineMode = null)
{
    public bool IsEnabled => environment.IsDevelopment() &&
        options.CurrentValue.Enabled && options.CurrentValue.FixtureCapture?.Enabled == true &&
        (offlineMode is null || !offlineMode.IsOffline);

    internal async Task<string?> TryCaptureAsync<T>(
        CmcFixtureCaptureRequest request, CmcResponse<T> response, ReadOnlyMemory<byte> responseBody,
        JsonElement document, string apiKey)
    {
        if (!IsEnabled) return "fixture capture is disabled";
        var address = CmcEvidenceInput.Address("bsc", request.TokenAddress);
        var rejection = CmcFixtureResponseValidation.Validate(request.Kind, response.Data, address, out _);
        if (rejection is not null) return rejection;
        if (response.Data is CmcTransactionsData { Swaps: { } swaps } &&
            request.PageLimit is { } limit && swaps.Count > limit)
            return "transaction response exceeds the requested page size";
        if (ContainsCredential(document, apiKey))
            return "response contains credential material";
        if (request.Kind == CmcFixtureCaptureKind.TransactionPage &&
            (request.CaptureId is null || request.CaptureId == Guid.Empty ||
             request.PageNumber is not > 0 ||
             (request.PageNumber == 1 ? request.RequestCursor is not null :
                 string.IsNullOrWhiteSpace(request.RequestCursor) || request.RequestCursor.Length > 2048 ||
                 request.RequestCursor.Any(char.IsControl)) ||
             request.RequestCursor?.Contains(apiKey, StringComparison.Ordinal) == true))
            return "transaction capture provenance is invalid";

        var directory = CmcFixtureDirectory.Resolve(
            options.CurrentValue.OfflineFixtures?.FixtureDirectory, environment.ContentRootPath);
        Directory.CreateDirectory(directory);
        var fileName = request.Kind switch
        {
            CmcFixtureCaptureKind.TransactionPage when request.PageNumber is > 0 =>
                $"{address}-transactions-page-{request.PageNumber.Value:D3}.json",
            CmcFixtureCaptureKind.Holders => $"{address}-holders.json",
            CmcFixtureCaptureKind.TokenDetail => $"{address}-token-detail.json",
            _ => throw new ArgumentOutOfRangeException(nameof(request), "Invalid fixture capture kind or page number.")
        };
        var destination = Path.Combine(directory, fileName);
        var temporary = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        var metadataTemporary = temporary + ".capture";
        try
        {
            await File.WriteAllBytesAsync(temporary, responseBody.ToArray(), CancellationToken.None);
            if (request.Kind == CmcFixtureCaptureKind.TransactionPage)
            {
                var provenance = new CmcTransactionFixtureProvenance(request.CaptureId!.Value,
                    request.PageNumber!.Value, request.RequestCursor,
                    Convert.ToHexString(SHA256.HashData(responseBody.Span)));
                await File.WriteAllBytesAsync(metadataTemporary,
                    JsonSerializer.SerializeToUtf8Bytes(provenance, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    CancellationToken.None);
            }
            File.Move(temporary, destination, overwrite: true);
            if (request.Kind == CmcFixtureCaptureKind.TransactionPage)
                File.Move(metadataTemporary, destination + ".capture", overwrite: true);
            return null;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(metadataTemporary)) File.Delete(metadataTemporary);
        }
    }

    private static bool ContainsCredential(JsonElement element, string apiKey)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString()?.Contains(apiKey, StringComparison.Ordinal) == true;
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().Any(item => ContainsCredential(item, apiKey));
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("x-cmc_pro_api_key", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("x-cmc-pro-api-key", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Equals("apiKey", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Contains(apiKey, StringComparison.Ordinal) ||
                ContainsCredential(property.Value, apiKey))
                return true;
        }
        return false;
    }
}

internal static class CmcFixtureResponseValidation
{
    internal static string? Validate(CmcFixtureCaptureKind kind, object? data, string address, out bool matched)
    {
        matched = false;
        switch (kind)
        {
            case CmcFixtureCaptureKind.TransactionPage when data is CmcTransactionsData transactions:
                if (transactions.Swaps is null) return "transaction response has no swap list";
                for (var i = 0; i < transactions.Swaps.Count; i++)
                {
                    var swap = transactions.Swaps[i];
                    if (swap is null) continue;
                    if (MatchingAddress(swap.Token0Address, address) || MatchingAddress(swap.Token1Address, address))
                        matched = true;
                    else if (CmcEvidenceInput.IsAddress(swap.Token0Address) && CmcEvidenceInput.IsAddress(swap.Token1Address))
                        return $"swap {i} explicitly identifies other tokens";
                }
                return null;
            case CmcFixtureCaptureKind.Holders when data is CmcHoldersData holders:
                if (holders.Holders is null) return "holder response has no holder list";
                for (var i = 0; i < holders.Holders.Count; i++)
                {
                    var candidate = holders.Holders[i]?.TokenAddress;
                    if (MatchingAddress(candidate, address)) matched = true;
                    else if (CmcEvidenceInput.IsAddress(candidate))
                        return $"holder {i} explicitly identifies another token";
                }
                return null;
            case CmcFixtureCaptureKind.TokenDetail when data is CmcDiscoveryToken token:
                matched = MatchingAddress(token.Address, address);
                return matched ? null : "token detail address is missing, invalid, or mismatched";
            default:
                return "response data does not match the endpoint";
        }
    }

    internal static bool MatchingAddress(string? candidate, string requested)
    {
        var normalized = TokenAddressNormalizer.NormalizeAddress(candidate);
        return CmcEvidenceInput.IsAddress(normalized) &&
            string.Equals(normalized, requested, StringComparison.Ordinal);
    }
}

internal static class CmcFixtureDirectory
{
    public static string Resolve(string? configuredDirectory, string contentRootPath)
    {
        var expanded = string.IsNullOrWhiteSpace(configuredDirectory)
            ? string.Empty
            : Environment.ExpandEnvironmentVariables(configuredDirectory.Trim());
        if (!Path.IsPathFullyQualified(expanded))
            throw new CmcOfflineFixtureException("CMC fixtures require an absolute fixture directory.");

        string directory;
        try { directory = Path.GetFullPath(expanded); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            throw new CmcOfflineFixtureException("CMC fixture directory is invalid.", ex);
        }

        var repositoryRoot = FindRepositoryRoot(contentRootPath);
        if (repositoryRoot is not null && IsWithinDirectory(directory, repositoryRoot))
            throw new CmcOfflineFixtureException("CMC fixture directory must be outside the repository.");
        return directory;
    }

    private static string? FindRepositoryRoot(string contentRootPath)
    {
        var current = new DirectoryInfo(Path.GetFullPath(contentRootPath));
        while (current is not null)
        {
            var gitEntry = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitEntry) || File.Exists(gitEntry)) return current.FullName;
            current = current.Parent;
        }
        return null;
    }

    private static bool IsWithinDirectory(string candidate, string parent)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(candidate));
        return relative == "." || !Path.IsPathRooted(relative) &&
            relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
