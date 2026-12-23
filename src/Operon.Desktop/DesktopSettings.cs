using System.IO;
using System.Text.Json;

namespace Operon.Desktop;

public sealed class DesktopSettings
{
    public string SaveDirectory { get; set; } = GetDefaultSaveDirectory();
    public bool ReceiverEnabled { get; set; } = true;

    public static string GetDefaultSaveDirectory()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Downloads", "Operon");
    }

    public static DesktopSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<DesktopSettings>(json);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.SaveDirectory))
                        loaded.SaveDirectory = GetDefaultSaveDirectory();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file.
        }
        return new DesktopSettings();
    }

    public void Save(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Best-effort persistence.
        }
    }
}
