using System.IO;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Replaces a small text file without ever truncating the current copy. The new
/// content is written beside the destination and then moved over it, so a crash
/// or a failed write leaves the previous file intact and at worst a stale
/// <c>.tmp</c> file, which the next write replaces.
/// </summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path has no directory.", nameof(path));

        Directory.CreateDirectory(directory);
        string temp = path + ".tmp";
        File.WriteAllText(temp, contents);
        File.Move(temp, path, overwrite: true);
    }
}
