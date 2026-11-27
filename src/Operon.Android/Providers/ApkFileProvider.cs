using Android.Content;
using Android.Database;
using Android.OS;
using NetUri = global::Android.Net.Uri;

namespace Operon.Android.Providers;

[ContentProvider(["dev.operon.share.apkprovider"], Exported = false, GrantUriPermissions = true)]
public sealed class ApkFileProvider : ContentProvider
{
    public const string Authority = "dev.operon.share.apkprovider";

    public static NetUri GetApkUri(string fileName) =>
        NetUri.Parse($"content://{Authority}/{fileName}")!;

    public override bool OnCreate() => true;

    public override ParcelFileDescriptor? OpenFile(NetUri uri, string mode)
    {
        string? name = uri.LastPathSegment;
        if (string.IsNullOrWhiteSpace(name) || Context?.CacheDir is null)
            return null;

        string safeName = System.IO.Path.GetFileName(name);
        string fullPath = System.IO.Path.Combine(Context.CacheDir.AbsolutePath, "updates", safeName);
        if (!File.Exists(fullPath))
            return null;

        return ParcelFileDescriptor.Open(new Java.IO.File(fullPath), ParcelFileMode.ReadOnly);
    }

    public override string? GetType(NetUri uri) => "application/vnd.android.package-archive";
    public override int Delete(NetUri uri, string? selection, string[]? selectionArgs) => 0;
    public override NetUri? Insert(NetUri uri, ContentValues? values) => null;
    public override ICursor? Query(NetUri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder) => null;
    public override int Update(NetUri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;
}
