namespace Operon.Core.Transfer;

public sealed record TransferInputFile(string FullPath, string RelativePath, long Size);

public sealed record LaneProgress(
    int LaneIndex,
    long CurrentChunkId,
    string CurrentFileName,
    int ChunkPercent,
    double BytesPerSecond,
    bool IsActive);

public sealed record TransferProgressSnapshot(
    long TotalBytes,
    long BytesTransferred,
    int Percent,
    double TotalBytesPerSecond,
    double EstimatedSecondsRemaining,
    string CurrentFileName,
    int CompletedFiles,
    int TotalFiles,
    IReadOnlyList<LaneProgress> Lanes);

public sealed record TransferResult(
    int FilesTransferred,
    long TotalBytes,
    TimeSpan Elapsed,
    double AverageBytesPerSecond);

public sealed record ReceivedFileInfo(
    string RelativePath,
    string SavedFullPath,
    long Size);
