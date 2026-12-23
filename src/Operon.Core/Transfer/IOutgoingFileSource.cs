using Microsoft.Win32.SafeHandles;

namespace Operon.Core.Transfer;

/// <summary>
/// Abstraction for zero-copy random-access outgoing file reads so Android can stream
/// content:// URIs via ParcelFileDescriptor without copying to app cache first.
/// </summary>
public interface IOutgoingFileSource
{
    string RelativePath { get; }
    long Size { get; }
    SafeFileHandle OpenReadHandle();
}

public sealed class LocalPathFileSource(TransferInputFile file) : IOutgoingFileSource
{
    public string RelativePath => file.RelativePath;
    public long Size => file.Size;

    public SafeFileHandle OpenReadHandle() =>
        File.OpenHandle(
            file.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
}
