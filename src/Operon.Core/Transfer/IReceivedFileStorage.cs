using Microsoft.Win32.SafeHandles;

namespace Operon.Core.Transfer;

public interface IReceivedFileHandle : IDisposable
{
    string RelativePath { get; }
    string DisplayPath { get; }
    SafeFileHandle Handle { get; }
    void Commit();
    void Abort();
}

public sealed class InsufficientStorageException : IOException
{
    public long RequiredBytes { get; }
    public long AvailableBytes { get; }

    public InsufficientStorageException(string message, long requiredBytes = 0, long availableBytes = 0)
        : base(message)
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }

    public static bool IsOutOfSpace(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is InsufficientStorageException)
                return true;

            if (cur is IOException io)
            {
                int hr = io.HResult;
                // Windows ERROR_DISK_FULL (0x80070070), ERROR_HANDLE_DISK_FULL (0x80070027), Linux/Android ENOSPC (28)
                if (hr is unchecked((int)0x80070070) or unchecked((int)0x80070027) or 28)
                    return true;
            }

            string msg = cur.Message;
            if (!string.IsNullOrEmpty(msg) &&
                (msg.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("disk is full", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("Недостаточно места", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public static string FormatBytes(long bytes)
    {
        double mb = Math.Max(0, bytes) / (1024.0 * 1024.0);
        return mb >= 1024.0 ? $"{mb / 1024.0:F2} GB" : $"{mb:F1} MB";
    }
}

/// <summary>
/// Abstraction for direct-to-storage file creation so Android 10+ can write chunks
/// straight into MediaStore.Downloads via ParcelFileDescriptor with zero post-transfer copy.
/// </summary>
public interface IReceivedFileStorage
{
    IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize);

    /// <summary>
    /// Returns available free bytes on the destination volume, or null if unknown.
    /// </summary>
    long? GetAvailableFreeSpaceBytes() => null;
}

public sealed class DirectoryFileStorage(string destinationRoot) : IReceivedFileStorage
{
    public long? GetAvailableFreeSpaceBytes()
    {
        try
        {
            Directory.CreateDirectory(destinationRoot);
            string? root = Path.GetPathRoot(Path.GetFullPath(destinationRoot));
            if (string.IsNullOrEmpty(root))
                return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    public IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize)
    {
        Directory.CreateDirectory(destinationRoot);
        string finalPath = PathSanitizer.GetUniqueDestinationPath(destinationRoot, sanitizedRelativePath);
        string tempPath = finalPath + ".operon.part";

        var handle = File.OpenHandle(
            tempPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        if (expectedSize > 0)
        {
            try
            {
                RandomAccess.SetLength(handle, expectedSize);
            }
            catch (Exception ex) when (InsufficientStorageException.IsOutOfSpace(ex))
            {
                handle.Dispose();
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw new InsufficientStorageException(
                    $"Недостаточно места для сохранения {sanitizedRelativePath} ({InsufficientStorageException.FormatBytes(expectedSize)}).",
                    expectedSize,
                    GetAvailableFreeSpaceBytes() ?? 0);
            }
            catch
            {
                // Best-effort preallocation.
            }
        }

        return new LocalPartFileHandle(sanitizedRelativePath, tempPath, finalPath, handle);
    }

    private sealed class LocalPartFileHandle(
        string relativePath,
        string tempPath,
        string finalPath,
        SafeFileHandle handle) : IReceivedFileHandle
    {
        private bool _committed;
        private bool _disposed;

        public string RelativePath => relativePath;
        public string DisplayPath => finalPath;
        public SafeFileHandle Handle => handle;

        public void Commit()
        {
            if (_committed) return;
            _committed = true;
            handle.Dispose();
            File.Move(tempPath, finalPath, overwrite: true);
        }

        public void Abort()
        {
            if (_committed) return;
            handle.Dispose();
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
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
}
