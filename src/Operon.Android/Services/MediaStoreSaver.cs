using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using Operon.Core.Transfer;
using Environment = global::Android.OS.Environment;
using Uri = global::Android.Net.Uri;

namespace Operon.Android.Services;

public static class MediaStoreSaver
{
    public static void PublishToDownloads(Context context, ReceivedFileInfo file)
    {
        try
        {
            string relDir = Path.GetDirectoryName(file.RelativePath)?.Replace('\\', '/').Trim('/') ?? string.Empty;
            string fileName = Path.GetFileName(file.SavedFullPath);

            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                string relativePath = string.IsNullOrEmpty(relDir)
                    ? $"{Environment.DirectoryDownloads}/Operon"
                    : $"{Environment.DirectoryDownloads}/Operon/{relDir}";

                var values = new ContentValues();
                values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
                values.Put(MediaStore.IMediaColumns.RelativePath, relativePath);
                values.Put(MediaStore.IMediaColumns.IsPending, 1);

                var resolver = context.ContentResolver;
                Uri? uri = resolver?.Insert(MediaStore.Downloads.ExternalContentUri!, values);
                if (uri is not null && resolver is not null)
                {
                    using (var outStream = resolver.OpenOutputStream(uri))
                    using (var inStream = File.OpenRead(file.SavedFullPath))
                    {
                        if (outStream is not null)
                            inStream.CopyTo(outStream, 2 * 1024 * 1024);
                    }

                    var doneValues = new ContentValues();
                    doneValues.Put(MediaStore.IMediaColumns.IsPending, 0);
                    resolver.Update(uri, doneValues, null, null);
                }

                // Remove staged copy in app cache after publishing into Downloads/Operon.
                if (File.Exists(file.SavedFullPath))
                    File.Delete(file.SavedFullPath);
            }
            else
            {
                var downloads = Environment.GetExternalStoragePublicDirectory(Environment.DirectoryDownloads)?.AbsolutePath
                                ?? context.GetExternalFilesDir(Environment.DirectoryDownloads)?.AbsolutePath
                                ?? context.FilesDir!.AbsolutePath;
                string targetRoot = Path.Combine(downloads, "Operon");
                string dest = PathSanitizer.GetUniqueDestinationPath(targetRoot, file.RelativePath);
                File.Move(file.SavedFullPath, dest, overwrite: true);
                MediaScannerConnection.ScanFile(context, [dest], null, null);
            }
        }
        catch
        {
            // Keep staged file if MediaStore insertion failed so no data is lost.
        }
    }
}
