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

public static class SaveDirectorySettings
{
    private const string PrefsName = "operon_prefs";
    private const string KeySavePath = "save_relative_path";
    public const string DefaultPath = "Download/Operon";

    private static readonly string[] AllowedRoots =
    [
        "Download", "Documents", "Movies", "Pictures", "DCIM", "Music"
    ];

    public static string GetSaveRelativePath(Context context)
    {
        var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        string? raw = prefs?.GetString(KeySavePath, DefaultPath);
        return Normalize(raw);
    }

    public static string SetSaveRelativePath(Context context, string? rawPath)
    {
        string normalized = Normalize(rawPath);
        var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        prefs?.Edit()?.PutString(KeySavePath, normalized)?.Apply();
        return normalized;
    }

    public static string Normalize(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return DefaultPath;

        string cleaned = rawPath.Replace('\\', '/').Trim().Trim('/');
        if (string.IsNullOrEmpty(cleaned))
            return DefaultPath;

        var segments = cleaned
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not "." and not "..")
            .Select(PathSanitizer.SanitizeSegment)
            .ToArray();

        if (segments.Length == 0)
            return DefaultPath;

        string? matchedRoot = AllowedRoots.FirstOrDefault(r => string.Equals(r, segments[0], StringComparison.OrdinalIgnoreCase));
        if (matchedRoot is not null)
        {
            segments[0] = matchedRoot;
            return string.Join('/', segments);
        }

        // If the user typed just a folder name (e.g. "Series"), place it under Download/.
        return "Download/" + string.Join('/', segments);
    }
}

/// <summary>
/// Writes incoming chunks directly into Android MediaStore (user-configured folder, default Download/Operon)
/// via a detached ParcelFileDescriptor wrapped in SafeFileHandle.
/// Zero post-transfer copy and zero double disk space even for 40+ GB files.
/// </summary>
public sealed class MediaStoreFileStorage(Context context) : IReceivedFileStorage
{
    public long? GetAvailableFreeSpaceBytes()
    {
        try
        {
            string? path = Environment.ExternalStorageDirectory?.AbsolutePath
                           ?? context.GetExternalFilesDir(Environment.DirectoryDownloads)?.AbsolutePath
                           ?? context.FilesDir?.AbsolutePath;
            if (string.IsNullOrEmpty(path))
                return null;

            using var stat = new StatFs(path);
            return stat.AvailableBytes;
        }
        catch
        {
            return null;
        }
    }

    public IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize)
    {
        string baseRelativePath = SaveDirectorySettings.GetSaveRelativePath(context);

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return OpenMediaStoreDirect(baseRelativePath, sanitizedRelativePath, expectedSize);

        string publicRoot = Environment.ExternalStorageDirectory?.AbsolutePath
                            ?? context.GetExternalFilesDir(Environment.DirectoryDownloads)?.AbsolutePath
                            ?? context.FilesDir!.AbsolutePath;
        var legacyStorage = new DirectoryFileStorage(System.IO.Path.Combine([publicRoot, .. baseRelativePath.Split('/')]));
        var inner = legacyStorage.OpenForWrite(sanitizedRelativePath, expectedSize);
        return new LegacyScanningHandle(context, inner);
    }

    private IReceivedFileHandle OpenMediaStoreDirect(string baseRelativePath, string sanitizedRelativePath, long expectedSize)
    {
        string relDir = System.IO.Path.GetDirectoryName(sanitizedRelativePath)?.Replace('\\', '/').Trim('/') ?? string.Empty;
        string fileName = System.IO.Path.GetFileName(sanitizedRelativePath);
        string relativePath = string.IsNullOrEmpty(relDir)
            ? baseRelativePath
            : $"{baseRelativePath}/{relDir}";

        var resolver = context.ContentResolver
                       ?? throw new IOException("Android ContentResolver is unavailable.");

        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            values.Put(MediaStore.IMediaColumns.RelativePath, relativePath);
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
        }

        Uri contentUri = baseRelativePath.StartsWith("Download", StringComparison.OrdinalIgnoreCase) &&
                         OperatingSystem.IsAndroidVersionAtLeast(29)
            ? MediaStore.Downloads.ExternalContentUri!
            : MediaStore.Files.GetContentUri("external")!;

        Uri uri = resolver.Insert(contentUri, values)
                  ?? throw new IOException($"Failed to create MediaStore entry for {relativePath}/{fileName}.");

        try
        {
            using var pfd = resolver.OpenFileDescriptor(uri, "rw")
                            ?? throw new IOException($"Failed to open file descriptor for {uri}.");

            int nativeFd = pfd.DetachFd();
            var safeHandle = new SafeFileHandle((nint)nativeFd, ownsHandle: true);

            if (expectedSize > 0)
            {
                try
                {
                    RandomAccess.SetLength(safeHandle, expectedSize);
                }
                catch (Exception ex) when (InsufficientStorageException.IsOutOfSpace(ex))
                {
                    safeHandle.Dispose();
                    throw new InsufficientStorageException(
                        $"Недостаточно места для сохранения {fileName} ({InsufficientStorageException.FormatBytes(expectedSize)}).",
                        expectedSize,
                        GetAvailableFreeSpaceBytes() ?? 0);
                }
                catch
                {
                    // Non-fatal preallocation failure on filesystems that don't support ftruncate.
                }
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
