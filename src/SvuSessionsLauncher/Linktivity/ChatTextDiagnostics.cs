using System.Globalization;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// Classifies one inbound chat line without keeping or logging its text. The
/// S-01 report showed Arabic as a run of question marks. Two different failures
/// look the same on screen: literal U+003F on the wire (a lossy encode at the
/// sender or relay) and U+FFFD inserted when our UTF-8 decoder meets malformed
/// bytes. These counts separate them and are safe for the support log because
/// they carry no message content, name, or stable content fingerprint.
/// </summary>
public static class ChatTextDiagnostics
{
    /// <summary>What the character counts say about one chat line.</summary>
    public enum ChatTextKind
    {
        /// <summary>No replacement characters and no question-mark run.</summary>
        Plain,

        /// <summary>At least half of the line is literal U+003F; the wire already lost the text.</summary>
        QuestionMarks,

        /// <summary>The UTF-8 decode inserted U+FFFD; the wire carried malformed bytes.</summary>
        ReplacementCharacters,

        /// <summary>Both signals are present.</summary>
        Mixed
    }

    /// <summary>
    /// A privacy-safe summary of one chat line: a classification and four
    /// counts. It deliberately contains no substring of the message.
    /// </summary>
    public readonly record struct ChatTextReport(
        ChatTextKind Kind,
        int Characters,
        int Questions,
        int Replacements,
        int Arabic);

    /// <summary>
    /// Counts question marks, Unicode replacement characters, and Arabic letters
    /// in <paramref name="text"/>. A line is classified as <see
    /// cref="ChatTextKind.QuestionMarks"/> only when it has at least three
    /// question marks and at least half of its characters are question marks, so
    /// an ordinary question such as "why?" is not flagged.
    /// </summary>
    /// <param name="text">The decoded chat text. May be null or empty.</param>
    /// <returns>Counts and a classification; never the text itself.</returns>
    public static ChatTextReport Inspect(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new ChatTextReport(ChatTextKind.Plain, 0, 0, 0, 0);
        }

        int questions = 0;
        int replacements = 0;
        int arabic = 0;
        foreach (char character in text)
        {
            if (character == '?')
            {
                questions++;
            }
            else if (character == '\uFFFD')
            {
                replacements++;
            }
            else if (IsArabic(character))
            {
                arabic++;
            }
        }

        // The density test keeps a normal "?" in a question from producing a
        // log line while still catching the replaced-words shape S-01 reported.
        bool questionRun = questions >= 3 && questions * 2 >= text.Length;
        ChatTextKind kind = questionRun && replacements > 0
            ? ChatTextKind.Mixed
            : questionRun
                ? ChatTextKind.QuestionMarks
                : replacements > 0
                    ? ChatTextKind.ReplacementCharacters
                    : ChatTextKind.Plain;

        return new ChatTextReport(kind, text.Length, questions, replacements, arabic);
    }

    /// <summary>
    /// Formats a report for the support log. The result is counts and a kind
    /// name only; it never contains any part of the message.
    /// </summary>
    /// <param name="report">The report to format.</param>
    /// <returns>A single-line, invariant-culture description.</returns>
    public static string Describe(ChatTextReport report) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "kind={0} chars={1} questions={2} replacements={3} arabic={4}",
            report.Kind.ToString().ToLowerInvariant(),
            report.Characters,
            report.Questions,
            report.Replacements,
            report.Arabic);

    // The same Arabic blocks the ship fonts claim. Supplementary Arabic
    // (U+1EE00-1EEFF) cannot appear in a UTF-16 char without a surrogate pair
    // and is not used by chat text, so the BMP scan is deliberate.
    private static bool IsArabic(char character) =>
        (character >= '\u0600' && character <= '\u06FF')
        || (character >= '\u0750' && character <= '\u077F')
        || (character >= '\u0870' && character <= '\u08FF')
        || (character >= '\uFB50' && character <= '\uFDFF')
        || (character >= '\uFE70' && character <= '\uFEFF');
}
