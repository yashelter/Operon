using Android.Content;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using Operon.Core.Transfer;
using AndroidUri = global::Android.Net.Uri;

namespace Operon.Android.Services;

/// <summary>
/// Zero-copy outgoing file source backed by Android ContentResolver + ParcelFileDescriptor.
/// Supports streaming arbitrarily large files (40+ GB) without copying to app cache.
/// </summary>
public sealed class ContentUriFileSource(
    Context context,
    AndroidUri uri,
    string relativePath,
    long size) : IOutgoingFileSource
{
    public AndroidUri Uri { get; } = uri;
    public string RelativePath => relativePath;
    public long Size => size;

    public SafeFileHandle OpenReadHandle()
    {
        var pfd = context.ContentResolver?.OpenFileDescriptor(Uri, "r")
                  ?? throw new IOException($"Не удалось открыть файл: {relativePath}");

        int rawFd = pfd.DetachFd();
        pfd.Dispose();
        return new SafeFileHandle(new IntPtr(rawFd), ownsHandle: true);
    }

    public static ContentUriFileSource? TryFromUri(Context context, AndroidUri uri)
    {
        string displayName = "file.bin";
        long size = 0;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                uri,
                [IOpenableColumns.DisplayName, IOpenableColumns.Size],
                null,
                null,
                null);

            if (cursor is not null && cursor.MoveToFirst())
            {
                int nameIdx = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (nameIdx >= 0 && !cursor.IsNull(nameIdx))
                {
                    string? rawName = cursor.GetString(nameIdx);
                    if (!string.IsNullOrWhiteSpace(rawName))
                        displayName = rawName.Trim();
                }

                int sizeIdx = cursor.GetColumnIndex(IOpenableColumns.Size);
                if (sizeIdx >= 0 && !cursor.IsNull(sizeIdx))
                    size = cursor.GetLong(sizeIdx);
            }
        }
        catch
        {
            // Fallback to fd stat size below.
        }

        if (size <= 0)
        {
            try
            {
                using var pfd = context.ContentResolver?.OpenFileDescriptor(uri, "r");
                if (pfd is not null && pfd.StatSize >= 0)
                    size = pfd.StatSize;
            }
            catch
            {
                return null;
            }
        }

        if (displayName == "file.bin" && !string.IsNullOrEmpty(uri.LastPathSegment))
            displayName = System.IO.Path.GetFileName(uri.LastPathSegment);

        return new ContentUriFileSource(context.ApplicationContext ?? context, uri, displayName, size);
    }
}
