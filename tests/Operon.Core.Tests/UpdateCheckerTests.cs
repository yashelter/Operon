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
}
