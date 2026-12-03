using System;
using System.Globalization;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// Normalizes the timestamp field of a session chat line.
/// </summary>
/// <remarks>
/// The vendor stamps a chat line with Java's <c>Date.toString()</c>, for example
/// <c>Thu Dec 3 12:25:16 EST 2026</c>. The wall-clock fields are the sender's recorded time;
/// the zone token is only as trustworthy as the sender's device configuration.
///
/// Two observed cases on 2026-12-03 prove the token cannot be trusted blindly or ignored:
/// <list type="bullet">
/// <item>The 12:35:58 archive contained <c>Thu Dec 3 12:30:40 EST 2026</c>. Applying EST would
/// place it at 20:30 local, eight hours after receipt. The wall clock was local; the token was
/// wrong.</item>
/// <item>The 22:31:40 archive contained <c>Thu Dec 03 21:01:31 EET 2026</c>. The wall clock was
/// one hour behind local; the EET token was right, and applying it gives 22:01 local. Ignoring
/// it leaves the transcript one hour early, which is what the owner saw as 9:01 PM between 9:54
/// PM and 10:02 PM.</item>
/// </list>
///
/// The rule is therefore: parse a recognized fixed offset and apply it only when the converted
/// local time is not after the moment the message was received (live) or the archive was loaded
/// (history), plus a small allowance for clock skew. A message cannot have been sent after it
/// was received, so a conversion that lands in the future proves the token wrong for that sender;
/// the wall clock is then displayed unchanged. Unknown and ambiguous abbreviations (AST, IST,
/// CST) keep the wall clock because they name more than one zone.
/// </remarks>
public static class ChatTimestamp
{
    // A sender's clock can be a few minutes ahead of the viewer's, so a correct conversion may
    // land slightly after receipt. Five minutes covers clock skew without admitting the observed
    // one-hour and eight-hour label errors.
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    private static readonly string[] MonthNames =
    {
        "Jan", "Feb", "Mar", "Apr", "May", "Jun",
        "Jul", "Aug", "Sep", "Oct", "Nov", "Dec",
    };

    /// <summary>
    /// Returns an ISO-8601 timestamp for <paramref name="raw"/>, or an empty string when the
    /// value is missing or not a recognized format.
    /// </summary>
    /// <param name="raw">The vendor timestamp string.</param>
    /// <param name="now">The current wall-clock time in <paramref name="viewerZone"/>.</param>
    /// <param name="viewerZone">The timezone the app displays times in; normally
    /// <see cref="TimeZoneInfo.Local"/>.</param>
    public static string Normalize(string? raw, DateTime now, TimeZoneInfo viewerZone)
    {
        ArgumentNullException.ThrowIfNull(viewerZone);
        return TryNormalize(raw, now, viewerZone, out string iso) ? iso : "";
    }

    /// <summary>
    /// Tries to normalize <paramref name="raw"/>. A Java <c>Date.toString()</c> value becomes a
    /// floating date-time in <paramref name="viewerZone"/> (<c>yyyy-MM-ddTHH:mm:ss</c>); an
    /// existing ISO-8601 value is returned unchanged.
    /// </summary>
    /// <param name="raw">The vendor timestamp string.</param>
    /// <param name="now">The current wall-clock time in <paramref name="viewerZone"/>.</param>
    /// <param name="viewerZone">The timezone the app displays times in.</param>
    /// <param name="iso">The normalized value, or an empty string when the input is not valid.</param>
    public static bool TryNormalize(string? raw, DateTime now, TimeZoneInfo viewerZone, out string iso)
    {
        ArgumentNullException.ThrowIfNull(viewerZone);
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

        // Java Date.toString(): EEE MMM d HH:mm:ss [zone] yyyy. That is exactly five tokens
        // without a zone and six with one. A longer value is not that format; rejecting it
        // prevents a stray token from being mistaken for a year or a zone.
        if (parts.Length is not (5 or 6) || parts[0].Length != 3 || parts[1].Length != 3)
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

        if (parts.Length == 6 && TryGetOffset(parts[4], out TimeSpan offset))
        {
            DateTime utc = new DateTimeOffset(wall, offset).UtcDateTime;
            DateTime converted = TimeZoneInfo.ConvertTimeFromUtc(utc, viewerZone);
            if (converted <= now.Add(FutureTolerance))
            {
                iso = Format(converted);
                return true;
            }
        }

        // No zone token, an unknown/ambiguous token, or a conversion that would land in the
        // future: keep the sender's wall clock unchanged.
        iso = Format(wall);
        return true;
    }

    private static string Format(DateTime value)
    {
        return value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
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

    /// <summary>
    /// Maps a Java zone token to a fixed offset. Only unambiguous abbreviations and numeric
    /// GMT/UTC offsets are recognized; AST, IST, and CST are deliberately absent because each
    /// names more than one zone and a wrong guess moves the message by hours.
    /// </summary>
    private static bool TryGetOffset(string token, out TimeSpan offset)
    {
        offset = default;
        string upper = token.ToUpperInvariant();
        switch (upper)
        {
            case "Z":
            case "UTC":
            case "GMT":
                offset = TimeSpan.Zero;
                return true;
            case "EST":
                offset = TimeSpan.FromHours(-5);
                return true;
            case "EDT":
                offset = TimeSpan.FromHours(-4);
                return true;
            case "MST":
                offset = TimeSpan.FromHours(-7);
                return true;
            case "MDT":
                offset = TimeSpan.FromHours(-6);
                return true;
            case "PST":
                offset = TimeSpan.FromHours(-8);
                return true;
            case "PDT":
                offset = TimeSpan.FromHours(-7);
                return true;
            case "EET":
                offset = TimeSpan.FromHours(2);
                return true;
            case "EEST":
                offset = TimeSpan.FromHours(3);
                return true;
            case "CET":
                offset = TimeSpan.FromHours(1);
                return true;
            case "CEST":
                offset = TimeSpan.FromHours(2);
                return true;
        }

        if (!upper.StartsWith("GMT", StringComparison.Ordinal)
            && !upper.StartsWith("UTC", StringComparison.Ordinal))
        {
            return false;
        }

        string rest = token.Substring(3);
        if (rest.Length == 0)
        {
            offset = TimeSpan.Zero;
            return true;
        }

        if (rest[0] != '+' && rest[0] != '-')
        {
            return false;
        }

        char sign = rest[0];
        string[] hm = rest.Substring(1).Split(':');
        if (hm.Length is < 1 or > 2
            || !int.TryParse(hm[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours)
            || hours > 14)
        {
            return false;
        }

        int minutes = 0;
        if (hm.Length == 2
            && (!int.TryParse(hm[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
                || minutes > 59))
        {
            return false;
        }

        // The maximum real offset is UTC+14:00; +14:30 and beyond are not zones.
        if (hours == 14 && minutes != 0)
        {
            return false;
        }

        var candidate = new TimeSpan(hours, minutes, 0);
        offset = sign == '-' ? -candidate : candidate;
        return true;
    }
}
