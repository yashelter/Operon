using System.Text;

namespace Operon.Core.Diagnostics;

/// <summary>Tiny thread-safe file logger shared by Desktop and Android (path is configured by the host app).</summary>
public static class OperonLog
{
    private static readonly Lock Gate = new();
    private static string? _path;

    public static string? CurrentPath => _path;

    public static void Configure(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                File.Delete(path);

            _path = path;
            Info("---- log started ----");
        }
        catch
        {
            _path = null;
        }
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {Describe(ex)}");

    /// <summary>Flattens an exception chain into one readable line (outer -> inner).</summary>
    public static string Describe(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (sb.Length > 0)
                sb.Append(" -> ");
            sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
        }
        return sb.ToString();
    }

    private static void Write(string level, string message)
    {
        string? path = _path;
        if (path is null)
            return;

        try
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break the app.
        }
    }
}
