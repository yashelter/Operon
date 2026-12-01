using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Operon.Core.Diagnostics;

namespace Operon.Core.Updates;

public sealed record ReleaseAssetInfo(string Name, string DownloadUrl, long Size);

public sealed record AvailableUpdate(
    string TagName,
    Version ParsedVersion,
    string ReleaseUrl,
    string Notes,
    ReleaseAssetInfo Asset);

public static class GitHubReleaseUpdater
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            // Per-operation timeouts are enforced with CancellationTokenSource so large 50 MB installer downloads never abort at 15s.
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Operon", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        return client;
    }

    public static string GetConfiguredRepository(Assembly assembly)
    {
        var attr = assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "GitHubRepository", StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(attr?.Value) ? "yashelter/Operon" : attr.Value.Trim();
    }

    public static Version GetAssemblyVersion(Assembly assembly)
    {
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIdx = info.IndexOf('+');
            if (plusIdx >= 0)
                info = info[..plusIdx];
            if (TryParseVersion(info, out var parsed))
                return parsed;
        }

        return assembly.GetName().Version is { } v
            ? new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build))
            : new Version(1, 0, 0);
    }

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string clean = raw.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V'))
            clean = clean[1..];

        int dashIdx = clean.IndexOf('-');
        if (dashIdx >= 0)
            clean = clean[..dashIdx];

        int plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0)
            clean = clean[..plusIdx];

        if (!Version.TryParse(clean, out var parsed))
            return false;

        version = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build));
        return true;
    }

    public static ReleaseAssetInfo? SelectWindowsInstallerAsset(IEnumerable<ReleaseAssetInfo> assets) =>
        assets.FirstOrDefault(a =>
            a.Name.StartsWith("OperonSetup-", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    public static ReleaseAssetInfo? SelectAndroidApkAsset(IEnumerable<ReleaseAssetInfo> assets) =>
        assets.FirstOrDefault(a =>
            a.Name.StartsWith("Operon-", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith("-android.apk", StringComparison.OrdinalIgnoreCase))
        ?? assets.FirstOrDefault(a =>
            a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));

    public static async Task<AvailableUpdate?> CheckLatestAsync(
        string repository,
        string currentVersionString,
        Func<IEnumerable<ReleaseAssetInfo>, ReleaseAssetInfo?> assetSelector,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseVersion(currentVersionString, out var currentVersion))
            currentVersion = new Version(1, 0, 0);

        return await CheckLatestAsync(repository, currentVersion, assetSelector, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AvailableUpdate?> CheckLatestAsync(
        string repository,
        Version currentVersion,
        Func<IEnumerable<ReleaseAssetInfo>, ReleaseAssetInfo?> assetSelector,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repository))
            return null;

        string cleanRepo = repository.Trim('/');
        var normalizedCurrent = new Version(
            Math.Max(0, currentVersion.Major),
            Math.Max(0, currentVersion.Minor),
            Math.Max(0, currentVersion.Build));

        // 1. Query recent releases via GitHub REST API (scans up to 10 so an in-progress release without
        //    assets yet never hides an already-built newer release).
        string url = $"https://api.github.com/repos/{cleanRepo}/releases?per_page=10";
        using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        apiCts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            using var resp = await Http.GetAsync(url, apiCts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(apiCts.Token).ConfigureAwait(false);
                var releases = await JsonSerializer.DeserializeAsync<List<GitHubReleaseDto>>(stream, cancellationToken: apiCts.Token).ConfigureAwait(false);
                if (releases is not null)
                    return PickBestUpdate(cleanRepo, normalizedCurrent, releases, assetSelector);
            }
            else
            {
                OperonLog.Info($"[update] GitHub API returned {(int)resp.StatusCode} ({resp.ReasonPhrase}), trying web redirect fallback");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            OperonLog.Error("[update] GitHub API failed, trying web redirect fallback", ex);
        }

        // 2. Fallback: follow https://github.com/{repo}/releases/latest redirect (no 60 req/hr API rate limit!).
        return await CheckViaWebRedirectFallbackAsync(cleanRepo, normalizedCurrent, assetSelector, cancellationToken).ConfigureAwait(false);
    }

    internal static AvailableUpdate? PickBestUpdate(
        string repository,
        Version normalizedCurrent,
        IEnumerable<GitHubReleaseDto> releases,
        Func<IEnumerable<ReleaseAssetInfo>, ReleaseAssetInfo?> assetSelector)
    {
        AvailableUpdate? best = null;

        foreach (var dto in releases)
        {
            if (dto.Draft || dto.Prerelease)
                continue;

            if (!TryParseVersion(dto.TagName, out var candidateVer))
                continue;

            if (candidateVer <= normalizedCurrent)
                continue;

            var assets = (dto.Assets ?? [])
                .Where(a => !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.BrowserDownloadUrl))
                .Select(a => new ReleaseAssetInfo(a.Name!, a.BrowserDownloadUrl!, a.Size))
                .ToList();

            var selected = assetSelector(assets);
            if (selected is null)
            {
                OperonLog.Info($"[update] skipping {dto.TagName}: matching asset not uploaded yet (assets={assets.Count})");
                continue;
            }

            if (best is null || candidateVer > best.ParsedVersion)
            {
                best = new AvailableUpdate(
                    dto.TagName ?? candidateVer.ToString(),
                    candidateVer,
                    dto.HtmlUrl ?? $"https://github.com/{repository}/releases/tag/{dto.TagName}",
                    dto.Body ?? string.Empty,
                    selected);
            }
        }

        return best;
    }

    private static async Task<AvailableUpdate?> CheckViaWebRedirectFallbackAsync(
        string repository,
        Version normalizedCurrent,
        Func<IEnumerable<ReleaseAssetInfo>, ReleaseAssetInfo?> assetSelector,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://github.com/{repository}/releases/latest");
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        string? finalUri = resp.RequestMessage?.RequestUri?.AbsolutePath;
        if (string.IsNullOrEmpty(finalUri))
            return null;

        const string marker = "/releases/tag/";
        int idx = finalUri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        string tag = Uri.UnescapeDataString(finalUri[(idx + marker.Length)..].Trim('/'));
        if (!TryParseVersion(tag, out var latestVer) || latestVer <= normalizedCurrent)
            return null;

        var candidates = new[]
        {
            new ReleaseAssetInfo($"OperonSetup-{tag}-win-x64.exe", $"https://github.com/{repository}/releases/download/{tag}/OperonSetup-{tag}-win-x64.exe", 0),
            new ReleaseAssetInfo($"Operon-{tag}-android.apk", $"https://github.com/{repository}/releases/download/{tag}/Operon-{tag}-android.apk", 0)
        };

        var expected = assetSelector(candidates);
        if (expected is null)
            return null;

        using var headReq = new HttpRequestMessage(HttpMethod.Head, expected.DownloadUrl);
        using var headResp = await Http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!headResp.IsSuccessStatusCode)
        {
            OperonLog.Info($"[update] fallback HEAD {expected.Name} returned {(int)headResp.StatusCode} (CI may still be building)");
            return null;
        }

        long size = headResp.Content.Headers.ContentLength ?? 0;
        var verifiedAsset = expected with { Size = size };
        return new AvailableUpdate(tag, latestVer, $"https://github.com/{repository}/releases/tag/{tag}", string.Empty, verifiedAsset);
    }

    public static async Task DownloadAssetAsync(
        ReleaseAssetInfo asset,
        string destinationFilePath,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = destinationFilePath + ".download";
        using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        dlCts.CancelAfter(TimeSpan.FromMinutes(10));
        using var resp = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, dlCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;
        await using (var src = await resp.Content.ReadAsStreamAsync(dlCts.Token).ConfigureAwait(false))
        await using (var dst = File.Create(tempPath))
        {
            byte[] buffer = new byte[128 * 1024];
            long readTotal = 0;
            int lastPct = -1;
            int read;
            while ((read = await src.ReadAsync(buffer, dlCts.Token).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), dlCts.Token).ConfigureAwait(false);
                readTotal += read;
                if (totalBytes > 0 && progress is not null)
                {
                    int pct = (int)Math.Clamp(readTotal * 100.0 / totalBytes, 0, 100);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress.Report(pct);
                    }
                }
            }
        }

        File.Move(tempPath, destinationFilePath, overwrite: true);
    }

    internal sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; set; }

        [JsonPropertyName("body")]
        public string? Body { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAssetDto>? Assets { get; set; }
    }

    internal sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }
}
