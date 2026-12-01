using Operon.Core.Updates;

namespace Operon.Core.Tests;

public sealed class UpdateCheckerTests
{
    [Theory]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("1.0.5", 1, 0, 5)]
    [InlineData("v2.4.0-rc1", 2, 4, 0)]
    [InlineData("V3.1", 3, 1, 0)]
    public void TryParseVersion_HandlesTagsAndSuffixes(string raw, int maj, int min, int patch)
    {
        Assert.True(GitHubReleaseUpdater.TryParseVersion(raw, out var ver));
        Assert.Equal(new Version(maj, min, patch), ver);
    }

    [Fact]
    public void AssetSelectors_PickPlatformSpecificAssets()
    {
        var assets = new[]
        {
            new ReleaseAssetInfo("OperonSetup-v1.2.0-win-x64.exe", "https://example.com/setup.exe", 1000),
            new ReleaseAssetInfo("Operon-v1.2.0-android.apk", "https://example.com/app.apk", 2000)
        };

        var win = GitHubReleaseUpdater.SelectWindowsInstallerAsset(assets);
        var droid = GitHubReleaseUpdater.SelectAndroidApkAsset(assets);

        Assert.NotNull(win);
        Assert.Equal("OperonSetup-v1.2.0-win-x64.exe", win.Name);
        Assert.NotNull(droid);
        Assert.Equal("Operon-v1.2.0-android.apk", droid.Name);
    }

    [Fact]
    public void PickBestUpdate_SkipsNewestReleaseWithoutAssets_ReturnsPreviousReadyRelease()
    {
        var releases = new[]
        {
            new GitHubReleaseUpdater.GitHubReleaseDto
            {
                TagName = "V1.1.3",
                Assets = [] // CI still building
            },
            new GitHubReleaseUpdater.GitHubReleaseDto
            {
                TagName = "V1.1.2",
                Assets =
                [
                    new GitHubReleaseUpdater.GitHubAssetDto
                    {
                        Name = "OperonSetup-V1.1.2-win-x64.exe",
                        BrowserDownloadUrl = "https://example.com/V1.1.2.exe",
                        Size = 50_000_000
                    }
                ]
            }
        };

        var picked = GitHubReleaseUpdater.PickBestUpdate(
            "yashelter/Operon",
            new Version(1, 1, 1),
            releases,
            GitHubReleaseUpdater.SelectWindowsInstallerAsset);

        Assert.NotNull(picked);
        Assert.Equal("V1.1.2", picked.TagName);
    }
}
