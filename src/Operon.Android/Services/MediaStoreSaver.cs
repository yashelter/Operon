using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using Operon.Core.Diagnostics;
using Operon.Core.Transfer;
using Environment = global::Android.OS.Environment;
using Uri = global::Android.Net.Uri;

namespace Operon.Android.Services;

/// <summary>
/// Writes incoming chunks directly into Android MediaStore.Downloads (Download/Operon/...)
/// via a detached ParcelFileDescriptor wrapped in SafeFileHandle.
/// Zero post-transfer copy and zero double disk space even for 40+ GB files.
/// </summary>
public sealed class MediaStoreFileStorage(Context context) : IReceivedFileStorage
{
    public IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return OpenMediaStoreDirect(sanitizedRelativePath, expectedSize);

        string downloads = Environment.GetExternalStoragePublicDirectory(Environment.DirectoryDownloads)?.AbsolutePath
                           ?? context.GetExternalFilesDir(Environment.DirectoryDownloads)?.AbsolutePath
                           ?? context.FilesDir!.AbsolutePath;
        var legacyStorage = new DirectoryFileStorage(System.IO.Path.Combine(downloads, "Operon"));
        var inner = legacyStorage.OpenForWrite(sanitizedRelativePath, expectedSize);
        return new LegacyScanningHandle(context, inner);
    }

    private IReceivedFileHandle OpenMediaStoreDirect(string sanitizedRelativePath, long expectedSize)
    {
        string relDir = System.IO.Path.GetDirectoryName(sanitizedRelativePath)?.Replace('\\', '/').Trim('/') ?? string.Empty;
        string fileName = System.IO.Path.GetFileName(sanitizedRelativePath);
        string relativePath = string.IsNullOrEmpty(relDir)
            ? $"{Environment.DirectoryDownloads}/Operon"
            : $"{Environment.DirectoryDownloads}/Operon/{relDir}";

        var resolver = context.ContentResolver
                       ?? throw new IOException("Android ContentResolver is unavailable.");

        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            values.Put(MediaStore.IMediaColumns.RelativePath, relativePath);
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
        }

        Uri contentUri = OperatingSystem.IsAndroidVersionAtLeast(29)
            ? MediaStore.Downloads.ExternalContentUri!
            : throw new PlatformNotSupportedException();

        Uri uri = resolver.Insert(contentUri, values)
                  ?? throw new IOException($"Failed to create MediaStore entry for {sanitizedRelativePath}.");

        try
        {
            using var pfd = resolver.OpenFileDescriptor(uri, "rw")
                            ?? throw new IOException($"Failed to open file descriptor for {uri}.");

            int nativeFd = pfd.DetachFd();
            var safeHandle = new SafeFileHandle((nint)nativeFd, ownsHandle: true);

            if (expectedSize > 0)
            {
                try { RandomAccess.SetLength(safeHandle, expectedSize); } catch { }
            }

            return new DirectMediaStoreHandle(resolver, uri, sanitizedRelativePath, $"{relativePath}/{fileName}", safeHandle);
        }
        catch
        {
            try { resolver.Delete(uri, null, null); } catch { }
            throw;
        }
    }

    private sealed class DirectMediaStoreHandle(
        ContentResolver resolver,
        Uri uri,
        string relativePath,
        string displayPath,
        SafeFileHandle handle) : IReceivedFileHandle
    {
        private bool _committed;
        private bool _disposed;

        public string RelativePath => relativePath;
        public string DisplayPath => displayPath;
        public SafeFileHandle Handle => handle;

        public void Commit()
        {
            if (_committed) return;
            _committed = true;
            handle.Dispose();

            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                var doneValues = new ContentValues();
                doneValues.Put(MediaStore.IMediaColumns.IsPending, 0);
                resolver.Update(uri, doneValues, null, null);
            }
            OperonLog.Info($"[android] committed directly to MediaStore: {displayPath}");
        }

        public void Abort()
        {
            if (_committed) return;
            handle.Dispose();
            try { resolver.Delete(uri, null, null); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_committed)
                Abort();
            else
                handle.Dispose();
        }
    }

    private sealed class LegacyScanningHandle(Context context, IReceivedFileHandle inner) : IReceivedFileHandle
    {
        public string RelativePath => inner.RelativePath;
        public string DisplayPath => inner.DisplayPath;
        public SafeFileHandle Handle => inner.Handle;

        public void Commit()
        {
            inner.Commit();
            MediaScannerConnection.ScanFile(context, [inner.DisplayPath], null, null);
        }

        public void Abort() => inner.Abort();
        public void Dispose() => inner.Dispose();
    }
}
