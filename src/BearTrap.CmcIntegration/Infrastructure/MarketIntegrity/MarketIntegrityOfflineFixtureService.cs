using System.Text.Json;
using System.Security.Cryptography;
using BearTrap.CmcIntegration.Infrastructure.Cmc;
using BearTrap.CmcIntegration.Infrastructure.CmcDiscovery;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BearTrap.CmcIntegration.Infrastructure.MarketIntegrity;

public sealed class CmcOfflineFixtureException(string message, Exception? innerException = null)
    : IOException(message, innerException);

public sealed class MarketIntegrityOfflineFixtureService(
    IOptionsMonitor<MarketIntegrityOptions> options,
    IHostEnvironment environment,
    ILogger<MarketIntegrityOfflineFixtureService> logger,
    TimeProvider? timeProvider = null,
    CmcOfflineMode? offlineMode = null)
{
    private const int MaxFixtureFileBytes = 20 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public bool IsRequested => environment.IsDevelopment() && (offlineMode is not null
        ? offlineMode.IsOffline
        : options.CurrentValue.OfflineFixtures?.Enabled == true);
    public bool IsEnabled =>
        environment.IsDevelopment() && options.CurrentValue.Enabled && IsRequested;

    internal string? GetFingerprint(string platform, string tokenAddress)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        try
        {
            var entries = new List<FixtureFingerprintEntry>();
            foreach (var file in ReadFiles(requireOffline: false))
            {
                var transactions = Deserialize<CmcResponse<CmcTransactionsData>>(file).Response;
                var holders = Deserialize<CmcResponse<CmcHoldersData>>(file).Response;
                var detail = Deserialize<CmcResponse<CmcDiscoveryToken>>(file).Response;
                var isTransaction = IsMatchingFixture(file, transactions?.Data, CmcFixtureCaptureKind.TransactionPage, address);
                if (!isTransaction &&
                    !IsMatchingFixture(file, holders?.Data, CmcFixtureCaptureKind.Holders, address) &&
                    !IsMatchingFixture(file, detail?.Data, CmcFixtureCaptureKind.TokenDetail, address))
                    continue;

                string? provenanceHash = null;
                if (isTransaction)
                {
                    try
                    {
                        provenanceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file.Path + ".capture")));
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
                entries.Add(new(file.Name, Convert.ToHexString(SHA256.HashData(file.OriginalContent)), provenanceHash));
            }

            var directory = CmcFixtureDirectory.Resolve(
                options.CurrentValue.OfflineFixtures.FixtureDirectory, environment.ContentRootPath);
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { directory, entries })));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning("Offline CMC fixture fingerprint is unavailable: {FailureType}.", ex.GetType().Name);
            return null;
        }
    }

    public CmcEvidence<CmcSwap> LoadTransactions(string platform, string tokenAddress, int requestedCount)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        if (requestedCount is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(requestedCount), "Offline fixture analysis is limited to 200 transaction events.");

        var candidates = ReadFiles().Select(file => Deserialize<CmcResponse<CmcTransactionsData>>(file))
            .Where(item => item.Response?.Status?.ErrorCode is null or 0 &&
                IsMatchingFixture(item.File, item.Response?.Data, CmcFixtureCaptureKind.TransactionPage, address))
            .Select(item => ReadTransactionPage(item.File, item.Response!))
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();

        var first = candidates.Where(IsFirstPage)
            .OrderByDescending(item => item.Response.Status?.Timestamp ?? DateTimeOffset.MinValue)
            .ThenBy(item => item.File.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (first is null)
            throw Missing("transaction");

        var rows = new List<CmcSwap>(requestedCount);
        var pages = new List<CmcEvidencePage>();
        var errors = new List<string>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var invalidPagination = false;
        var candidate = first;
        while (true)
        {
            var sourceRows = candidate.Response.Data!.Swaps!;
            var take = Math.Min(sourceRows.Count, requestedCount - rows.Count);
            rows.AddRange(sourceRows.Take(take));
            cursor = ValidCursor(candidate.Response.Data.LastId, errors);
            if (!string.IsNullOrWhiteSpace(candidate.Response.Data.LastId) && cursor is null)
                invalidPagination = true;
            var providerTime = candidate.Response.Status?.Timestamp?.ToUniversalTime();
            if (providerTime is null)
                errors.Add($"Transaction fixture {candidate.File.Name} has no response timestamp.");
            pages.Add(new(providerTime ?? DateTimeOffset.MinValue, providerTime,
                candidate.Response.Status?.CreditCount, take, cursor, candidate.Response.Status?.TotalCount));
            if (cursor is null || take < sourceRows.Count || rows.Count >= requestedCount) break;
            if (sourceRows.Count == 0 || !seenCursors.Add(cursor))
            {
                errors.Add("Transaction fixture has an empty page or repeated continuation cursor.");
                invalidPagination = true;
                break;
            }
            var capture = first.Provenance;
            if (capture is null)
            {
                errors.Add("Transaction fixture has no capture provenance; continuation pages cannot be verified.");
                break;
            }

            var matches = candidates.Where(item => item.Provenance is { } provenance &&
                provenance.CaptureId == capture.CaptureId &&
                provenance.PageNumber == pages.Count + 1 &&
                string.Equals(provenance.RequestCursor, cursor, StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1)
            {
                errors.Add(matches.Length == 0
                    ? "The matching transaction continuation fixture is unavailable."
                    : "Multiple transaction continuation fixtures match the same cursor.");
                break;
            }
            candidate = matches[0];
        }

        var reachedLimit = rows.Count == requestedCount && cursor is not null;
        var completeness = invalidPagination ? "InvalidPagination" : reachedLimit ? "RequestedLimitReached" :
            cursor is null ? "CursorExhausted" : "PageLimitReached";
        var acquiredAt = pages.Count == 0 ? DateTimeOffset.MinValue :
            pages.Select(page => page.ProviderTimestampUtc).Where(time => time is not null)
                .Select(time => time!.Value).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        return new(new CmcEvidenceMetadata(CmcEvidenceService.ParserVersion, "bsc", address, acquiredAt,
                requestedCount, rows.Count, completeness, cursor, pages, errors)
                { FixtureLoadedAtUtc = (timeProvider ?? TimeProvider.System).GetUtcNow() },
            rows);
    }

    public CmcEvidence<CmcHolder> LoadHolders(string platform, string tokenAddress)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        var candidates = ReadFiles().Select(file => Deserialize<CmcResponse<CmcHoldersData>>(file))
            .Where(item => item.Response?.Status?.ErrorCode is null or 0 &&
                IsMatchingFixture(item.File, item.Response?.Data, CmcFixtureCaptureKind.Holders, address))
            .Select(item => new HolderSnapshot(item.File, item.Response!))
            .OrderByDescending(item => item.Response.Status?.Timestamp ?? DateTimeOffset.MinValue)
            .ThenBy(item => item.File.Name, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
            throw Missing("holder");

        var selected = candidates[0].Response;
        var all = selected.Data!.Holders!;
        var rows = all.Take(100).ToArray();
        var providerTime = selected.Status?.Timestamp?.ToUniversalTime();
        var capturedAt = providerTime ?? DateTimeOffset.MinValue;
        var page = new CmcEvidencePage(capturedAt, providerTime, selected.Status?.CreditCount,
            all.Count, null, selected.Status?.TotalCount);
        var completeness = all.Count > rows.Length ? "LocallyTruncated" : "Unknown";
        var metadata = new CmcEvidenceMetadata(CmcEvidenceService.ParserVersion, "bsc", address, capturedAt,
            100, rows.Length, completeness, null, [page],
            providerTime is null ? ["Holder fixture has no response timestamp."] : [])
            { FixtureLoadedAtUtc = (timeProvider ?? TimeProvider.System).GetUtcNow() };
        return new(metadata, rows);
    }

    public CmcMarketActivityEvidence LoadTokenDetail(string platform, string tokenAddress)
    {
        var address = CmcEvidenceInput.Address(platform, tokenAddress);
        var candidates = ReadFiles().Select(file => Deserialize<CmcResponse<CmcDiscoveryToken>>(file))
            .Where(item => item.Response?.Status?.ErrorCode is null or 0 &&
                IsMatchingFixture(item.File, item.Response?.Data, CmcFixtureCaptureKind.TokenDetail, address))
            .OrderByDescending(item => item.Response?.Status?.Timestamp ?? DateTimeOffset.MinValue)
            .ThenBy(item => item.File.Name, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
            throw Missing("token-detail");

        var response = candidates[0].Response!;
        var token = response.Data!;
        var providerTime = response.Status?.Timestamp?.ToUniversalTime();
        return new CmcMarketActivityEvidence(token, CmcMarketActivityEvidenceService.ReadLastUpdateTime(token),
            providerTime?.ToString("O"), providerTime ?? DateTimeOffset.MinValue,
            CmcEvidenceSource.OfflineFixture)
            { FixtureLoadedAtUtc = (timeProvider ?? TimeProvider.System).GetUtcNow() };
    }

    private IReadOnlyList<FixtureFile> ReadFiles(bool requireOffline = true)
    {
        if (requireOffline && !IsRequested)
            throw new InvalidOperationException("Offline Fixture Mode is not enabled.");
        if (!environment.IsDevelopment())
            throw new CmcOfflineFixtureException("Offline Fixture Mode is development-only. Live acquisition is disabled.");
        if (!options.CurrentValue.Enabled)
            throw new CmcOfflineFixtureException("Market Integrity is disabled. Offline fixture acquisition is unavailable.");

        var directory = CmcFixtureDirectory.Resolve(
            options.CurrentValue.OfflineFixtures.FixtureDirectory, environment.ContentRootPath);

        string[] paths;
        try
        {
            paths = Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            logger.LogWarning("Offline CMC fixture directory is unavailable: {FailureType}.", ex.GetType().Name);
            throw new CmcOfflineFixtureException("Offline CMC fixture directory is unavailable or unreadable.", ex);
        }

        var files = new List<FixtureFile>(paths.Length);
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            try
            {
                var info = new FileInfo(path);
                if (info.Length > MaxFixtureFileBytes)
                {
                    logger.LogWarning("Skipped oversized offline CMC fixture {FixtureName}.", name);
                    continue;
                }
                var original = File.ReadAllBytes(path);
                var bytes = original;
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    bytes = bytes.AsSpan(3).ToArray();
                using var _ = JsonDocument.Parse(bytes);
                files.Add(new(name, path, bytes, original));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                logger.LogWarning("Skipped unreadable offline CMC fixture {FixtureName}: {FailureType}.",
                    name, ex.GetType().Name);
            }
        }
        return files;
    }

    private static (FixtureFile File, T? Response) Deserialize<T>(FixtureFile file) where T : class
    {
        try { return (file, JsonSerializer.Deserialize<T>(file.Content, JsonOptions)); }
        catch (JsonException) { return (file, null); }
    }

    private static string? ValidCursor(string? cursor, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(cursor)) return null;
        if (cursor.Length <= 2048 && !cursor.Any(char.IsControl)) return cursor;
        errors.Add("A transaction fixture contains an invalid pagination cursor.");
        return null;
    }

    private TransactionPage? ReadTransactionPage(FixtureFile file, CmcResponse<CmcTransactionsData> response)
    {
        var data = response.Data!;
        if (data.Swaps!.Count > 100 ||
            (!string.IsNullOrWhiteSpace(data.LastId) &&
             (data.Swaps.Count == 0 || data.LastId.Length > 2048 || data.LastId.Any(char.IsControl))))
        {
            logger.LogWarning("Transaction fixture {FixtureName} has invalid pagination data.", file.Name);
            return null;
        }

        byte[] bytes;
        try { bytes = File.ReadAllBytes(file.Path + ".capture"); }
        catch (FileNotFoundException) { return new(file, response, null); }
        catch (DirectoryNotFoundException) { return new(file, response, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Transaction fixture provenance is unreadable for {FixtureName}: {FailureType}.",
                file.Name, ex.GetType().Name);
            return null;
        }

        try
        {
            if (bytes.Length > 16384) throw new InvalidDataException("Transaction fixture provenance is oversized.");
            var provenance = JsonSerializer.Deserialize<CmcTransactionFixtureProvenance>(bytes, JsonOptions);
            var numberedPage = PageNumber(file.Name);
            if (provenance is null || provenance.CaptureId == Guid.Empty || provenance.PageNumber < 1 ||
                numberedPage is not null && numberedPage != provenance.PageNumber ||
                !string.Equals(provenance.ResponseSha256, Convert.ToHexString(SHA256.HashData(file.OriginalContent)),
                    StringComparison.OrdinalIgnoreCase) ||
                (provenance.PageNumber == 1 ? provenance.RequestCursor is not null :
                    string.IsNullOrWhiteSpace(provenance.RequestCursor) || provenance.RequestCursor.Length > 2048 ||
                    provenance.RequestCursor.Any(char.IsControl)))
                throw new InvalidDataException("Transaction fixture provenance is invalid or does not match the page.");
            return new(file, response, provenance);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            logger.LogWarning("Transaction fixture provenance is invalid for {FixtureName}: {FailureType}.",
                file.Name, ex.GetType().Name);
            return null;
        }
    }

    private static bool IsFirstPage(TransactionPage page) =>
        page.Provenance is { } provenance ? provenance.PageNumber == 1 :
        PageNumber(page.File.Name) is null or 1;

    private static int? PageNumber(string name)
    {
        var index = name.LastIndexOf("-page-", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        var number = name[(index + 6)..^5];
        return int.TryParse(number, out var value) && value > 0 ? value : -1;
    }

    private static bool IsMatchingFixture(FixtureFile file, object? data, CmcFixtureCaptureKind kind, string address)
    {
        if (file.Name.Length >= 42 && CmcEvidenceInput.IsAddress(file.Name[..42]))
        {
            var namedAddress = file.Name[..42];
            var captured = kind switch
            {
                CmcFixtureCaptureKind.TransactionPage => IsCapturedTransactions(file, namedAddress),
                CmcFixtureCaptureKind.Holders => IsCapturedHolders(file, namedAddress),
                CmcFixtureCaptureKind.TokenDetail => string.Equals(file.Name, $"{namedAddress}-token-detail.json",
                    StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (captured && !string.Equals(namedAddress, address, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (CmcFixtureResponseValidation.Validate(kind, data, address, out var matched) is not null)
            return false;
        return matched || kind switch
        {
            CmcFixtureCaptureKind.TransactionPage => IsCapturedTransactions(file, address),
            CmcFixtureCaptureKind.Holders => IsCapturedHolders(file, address),
            _ => false
        };
    }

    private static bool IsCapturedTransactions(FixtureFile file, string address) =>
        file.Name.StartsWith($"{address}-transactions-page-", StringComparison.OrdinalIgnoreCase) &&
        file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static bool IsCapturedHolders(FixtureFile file, string address) =>
        string.Equals(file.Name, $"{address}-holders.json", StringComparison.OrdinalIgnoreCase);

    private static CmcOfflineFixtureException Missing(string kind) =>
        new($"No valid CMC {kind} fixture matched the requested BNB token address. Live acquisition is disabled in Offline Fixture Mode.");

    private sealed record FixtureFile(string Name, string Path, byte[] Content, byte[] OriginalContent);
    private sealed record FixtureFingerprintEntry(string Name, string ContentHash, string? ProvenanceHash);
    private sealed record TransactionPage(FixtureFile File, CmcResponse<CmcTransactionsData> Response,
        CmcTransactionFixtureProvenance? Provenance);
    private sealed record HolderSnapshot(FixtureFile File, CmcResponse<CmcHoldersData> Response);
}
