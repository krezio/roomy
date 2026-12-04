using System.Text.Json;

namespace Roomy.Core;

/// <summary>
/// The running total of space Roomy has freed on this PC, kept in its own small file so it never
/// races with settings.json. Bytes sent to the Recycle Bin aren't counted until the bin is emptied.
/// </summary>
public sealed class LifetimeStats(string path)
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roomy", "stats.json");

    sealed record Data(long Freed);

    public long Freed
    {
        get
        {
            try { return File.Exists(path) ? Math.Max(0, JsonSerializer.Deserialize<Data>(File.ReadAllText(path))?.Freed ?? 0) : 0; }
            catch { return 0; }
        }
    }

    /// <summary>Adds to the total and returns the new one. Never throws: a stat isn't worth breaking a cleanup over.</summary>
    public long Add(long bytes)
    {
        var total = Freed + Math.Max(0, bytes);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Data(total)));
            File.Move(temp, path, overwrite: true);
        }
        catch { }
        return total;
    }
}
