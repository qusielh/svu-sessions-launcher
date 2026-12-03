using System;
using System.Globalization;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// Normalizes the timestamp field of a session chat line.
/// </summary>
/// <remarks>
/// The vendor stamps a chat line with Java's <c>Date.toString()</c>, for example
/// <c>Thu Dec 3 12:25:16 EST 2026</c>. The wall-clock fields are the sender's recorded time.
/// The zone token is not a trustworthy UTC offset: on 2026-12-03 the archive loaded at
/// 12:35:58 local (UTC+3) contained <c>Thu Dec 3 12:30:40 EST 2026</c>. Treating EST as UTC-5
/// would place that line at 20:30 local, eight hours in the future. The vendor UI itself never
/// displays this field - <c>ChatApplet.addChatMessage</c> appends only the sender and the text -
/// so there is no display contract that requires the offset.
///
/// This normalizer therefore preserves the wall clock and emits a floating ISO-8601 value. The
/// web UI renders the same clock time and never hands a Java string to V8's Date parser. A zone
/// lookup must not be added without new evidence; a wrong lookup moves messages by hours, which
/// is the defect this type exists to prevent.
/// </remarks>
public static class ChatTimestamp
{
    private static readonly string[] MonthNames =
    {
        "Jan", "Feb", "Mar", "Apr", "May", "Jun",
        "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    };

    /// <summary>
    /// Returns an ISO-8601 timestamp for <paramref name="raw"/>, or an empty string when the
    /// value is missing or not a recognized format.
    /// </summary>
    public static string Normalize(string? raw)
    {
        return TryNormalize(raw, out string iso) ? iso : "";
    }

    /// <summary>
    /// Tries to normalize <paramref name="raw"/>. A Java <c>Date.toString()</c> value becomes a
    /// floating local date-time (<c>yyyy-MM-ddTHH:mm:ss</c>); an existing ISO-8601 value is
    /// returned unchanged. The zone token is deliberately ignored.
    /// </summary>
    public static bool TryNormalize(string? raw, out string iso)
    {
        iso = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string value = raw.Trim();

        // Our own live echo already uses round-trip ISO-8601. Leave it alone;
        // it carries an explicit offset, so V8 can convert it correctly.
        if (IsIsoLike(value))
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _)
                || DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _))
            {
                iso = value;
                return true;
            }

            return false;
        }

        string[] parts = value.Split(new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);

        // Java Date.toString(): EEE MMM d HH:mm:ss [zone] yyyy
        if (parts.Length < 5 || parts[0].Length != 3 || parts[1].Length != 3)
        {
            return false;
        }

        if (!TryMonth(parts[1], out int month)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int day)
            || !TryTime(parts[3], out int hour, out int minute, out int second))
        {
            return false;
        }

        // Date.toString() always writes a four-digit year. Requiring the
        // length avoids accepting a stray two-digit token as year 26.
        string yearToken = parts[^1];
        if (yearToken.Length != 4
            || !int.TryParse(yearToken, NumberStyles.None, CultureInfo.InvariantCulture, out int year)
            || year < 1
            || day < 1
            || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        var wall = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        iso = wall.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return true;
    }

    private static bool IsIsoLike(string value)
    {
        return value.Length >= 16
            && value[4] == '-'
            && value[7] == '-'
            && (value[10] == 'T' || value[10] == ' ');
    }

    private static bool TryMonth(string token, out int month)
    {
        for (int index = 0; index < MonthNames.Length; index++)
        {
            if (string.Equals(token, MonthNames[index], StringComparison.OrdinalIgnoreCase))
            {
                month = index + 1;
                return true;
            }
        }

        month = 0;
        return false;
    }

    private static bool TryTime(string token, out int hour, out int minute, out int second)
    {
        hour = 0;
        minute = 0;
        second = 0;
        string[] parts = token.Split(':');
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hour)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minute)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out second)
            && hour is >= 0 and <= 23
            && minute is >= 0 and <= 59
            && second is >= 0 and <= 59;
    }
}
