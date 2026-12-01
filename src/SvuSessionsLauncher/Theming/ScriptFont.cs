using System;
using System.IO;
using System.Windows.Media;

namespace SvuSessionsLauncher.Theming;

/// <summary>
/// Loads the native chrome font from the bundled composite font.
/// <para>
/// WPF has no CSS <c>unicode-range</c>. A composite font is the equivalent:
/// each character is resolved by its Unicode range, so the face follows the
/// script of the text rather than the UI language. The composite maps the
/// Arabic ranges to Cairo and every other character to Rubik. Both faces stay
/// bundled; no font is installed on the machine.
/// </para>
/// </summary>
public static class ScriptFont
{
    /// <summary>The family name declared by the composite font file.</summary>
    public const string FamilyName = "SVU Script";

    /// <summary>The composite font file next to the bundled faces.</summary>
    public const string FileName = FamilyName + ".CompositeFont";

    /// <summary>
    /// Creates the composite family rooted at <paramref name="fontDirectory"/>.
    /// </summary>
    /// <param name="fontDirectory">
    /// The directory that contains <see cref="FileName"/> and the Cairo and
    /// Rubik <c>.ttf</c> files.
    /// </param>
    /// <returns>A composite family usable in both UI languages.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="fontDirectory"/> is empty or whitespace.
    /// </exception>
    /// <exception cref="FileNotFoundException">
    /// The composite font file is missing from <paramref name="fontDirectory"/>.
    /// </exception>
    public static FontFamily Create(string fontDirectory)
    {
        if (string.IsNullOrWhiteSpace(fontDirectory))
        {
            throw new ArgumentException("A font directory is required.", nameof(fontDirectory));
        }

        var directory = Path.TrimEndingDirectorySeparator(fontDirectory);
        var compositePath = Path.Combine(directory, FileName);
        if (!File.Exists(compositePath))
        {
            throw new FileNotFoundException("The composite font is missing.", compositePath);
        }

        // The file is resolved lazily from the directory; the family name is
        // the one declared inside SVU Script.CompositeFont.
        var baseUri = new Uri(directory + Path.DirectorySeparatorChar);
        return new FontFamily(baseUri, "./#" + FamilyName);
    }
}
