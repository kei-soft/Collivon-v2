using System.IO;

namespace Collivon;

internal static class Compatibility
{
    // Keep existing SQLite files and locks together. New installations use Collivon.
    public static string DataHome { get; } = ResolveHome(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string ResolveHome(string root)
    {
        var current = Path.Combine(root, "Collivon");
        var previous = Path.Combine(root, "AtriumWpf");
        return !Directory.Exists(current) && Directory.Exists(previous) ? previous : current;
    }

    public static void ImportSettings()
    {
        const string oldPrefix = "ATRIUM_";
        foreach (string name in Environment.GetEnvironmentVariables().Keys)
        {
            if (!name.StartsWith(oldPrefix, StringComparison.Ordinal)) continue;
            var suffix = name[oldPrefix.Length..];
            var current = "COLLIVON_" + suffix;
            if (suffix != "CENTAUR_WSL" && Environment.GetEnvironmentVariable(current) == null)
                Environment.SetEnvironmentVariable(current, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
