namespace Operon.Core.Transfer;

public static class PathSanitizer
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars()
        .Concat([':', '*', '?', '"', '<', '>', '|', '\\'])
        .Distinct()
        .ToArray();

    /// <summary>
    /// Validates and normalizes a manifest relative path, rejecting path traversal or rooted segments.
    /// </summary>
    public static string SanitizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new InvalidDataException("Relative path cannot be empty.");

        string normalized = relativePath.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
            throw new InvalidDataException($"Rooted path is not allowed: {relativePath}");

        string[] rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            throw new InvalidDataException($"Invalid relative path: {relativePath}");

        var cleanSegments = new string[rawSegments.Length];
        for (int i = 0; i < rawSegments.Length; i++)
        {
            string seg = rawSegments[i].Trim();
            if (seg is "." or "..")
                throw new InvalidDataException($"Path traversal segment '{seg}' is not allowed.");

            cleanSegments[i] = SanitizeSegment(seg);
        }

        return string.Join('/', cleanSegments);
    }

    public static string SanitizeSegment(string segment)
    {
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(InvalidFileNameChars, chars[i]) >= 0)
                chars[i] = '_';
        }
        string cleaned = new string(chars).Trim();
        return string.IsNullOrEmpty(cleaned) ? "file" : cleaned;
    }

    /// <summary>
    /// Resolves a destination path inside <paramref name="rootDirectory"/>, appending " (1)", " (2)", etc.
    /// when a file with the same name already exists.
    /// </summary>
    public static string GetUniqueDestinationPath(string rootDirectory, string sanitizedRelativePath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string[] segments = sanitizedRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string combined = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));

        if (!combined.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !combined.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Resolved path escapes root directory: {sanitizedRelativePath}");
        }

        string? dir = Path.GetDirectoryName(combined);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (!File.Exists(combined))
            return combined;

        string baseName = Path.GetFileNameWithoutExtension(combined);
        string ext = Path.GetExtension(combined);
        int counter = 1;
        while (true)
        {
            string candidate = Path.Combine(dir ?? fullRoot, $"{baseName} ({counter}){ext}");
            if (!File.Exists(candidate))
                return candidate;
            counter++;
        }
    }

    /// <summary>
    /// Expands a list of local file and/or directory paths into flat relative-path entries ready for transfer.
    /// </summary>
    public static IReadOnlyList<TransferInputFile> ExpandInputs(IEnumerable<string> inputPaths)
    {
        var items = new List<TransferInputFile>();
        foreach (string rawPath in inputPaths)
        {
            if (File.Exists(rawPath))
            {
                var info = new FileInfo(rawPath);
                items.Add(new TransferInputFile(info.FullName, info.Name, info.Length));
            }
            else if (Directory.Exists(rawPath))
            {
                var rootDir = new DirectoryInfo(rawPath);
                foreach (var file in rootDir.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(rootDir.Parent?.FullName ?? rootDir.FullName, file.FullName)
                        .Replace('\\', '/');
                    items.Add(new TransferInputFile(file.FullName, rel, file.Length));
                }
            }
        }
        return items;
    }
}
