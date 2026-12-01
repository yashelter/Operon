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

/// <summary>
/// Abstraction for direct-to-storage file creation so Android 10+ can write chunks
/// straight into MediaStore.Downloads via ParcelFileDescriptor with zero post-transfer copy.
/// </summary>
public interface IReceivedFileStorage
{
    IReceivedFileHandle OpenForWrite(string sanitizedRelativePath, long expectedSize);
}

public sealed class DirectoryFileStorage(string destinationRoot) : IReceivedFileStorage
{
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
            try { RandomAccess.SetLength(handle, expectedSize); } catch { }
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
