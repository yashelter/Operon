using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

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

        string url = $"https://api.github.com/repos/{repository.Trim('/')}/releases/latest";
        using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        apiCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.GetAsync(url, apiCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(apiCts.Token).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync<GitHubReleaseDto>(stream, cancellationToken: apiCts.Token).ConfigureAwait(false);
        if (dto is null || dto.Draft || dto.Prerelease)
            return null;

        if (!TryParseVersion(dto.TagName, out var latestVersion))
            return null;

        var normalizedCurrent = new Version(
            Math.Max(0, currentVersion.Major),
            Math.Max(0, currentVersion.Minor),
            Math.Max(0, currentVersion.Build));

        if (latestVersion <= normalizedCurrent)
            return null;

        var assets = (dto.Assets ?? [])
            .Where(a => !string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(a.BrowserDownloadUrl))
            .Select(a => new ReleaseAssetInfo(a.Name!, a.BrowserDownloadUrl!, a.Size))
            .ToList();

        var selected = assetSelector(assets);
        if (selected is null)
            return null;

        return new AvailableUpdate(
            dto.TagName ?? latestVersion.ToString(),
            latestVersion,
            dto.HtmlUrl ?? $"https://github.com/{repository}/releases/latest",
            dto.Body ?? string.Empty,
            selected);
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

    private sealed class GitHubReleaseDto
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

    private sealed class GitHubAssetDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }
}
