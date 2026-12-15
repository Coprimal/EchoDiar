using System.Globalization;
using System.Text;
using EchoDiar.Core.Calendar;
using Repeat = EchoDiar.Core.Calendar.CalendarEventDraft.Repeat;

namespace EchoDiar.Linux.Core.Calendar;

/// <summary>
/// iCalendar (RFC 5545) VEVENT text, as Evolution Data Server hands it out (<c>e_cal_component_get_as_string</c>) and
/// takes it back (<c>create_object</c> / <c>modify_object</c>), to and from the Core calendar models: the Linux side of
/// what Windows <c>AppointmentMapping</c> does for the Appointments API. Only what the models need is read (SUMMARY,
/// LOCATION, DESCRIPTION, URL, DTSTART/DTEND, RRULE, RECURRENCE-ID, UID, STATUS, ORGANIZER, ATTENDEE); a rewrite keeps
/// every other line of the original, nested components (VALARM) included.
/// <para>
/// Event text comes from invites and from any process of the user (EDS is open to all of them): it is data. Titles and
/// invitee names are cleaned like Windows display titles (no control or format characters, capped), notes and locations
/// are only scanned for a meeting link, values are capped at <see cref="MaxValueLength"/>, a time zone id is only looked
/// up when it is a plain zone name, and text written back is escaped so it can't add a property.
/// </para>
/// </summary>
public static class ICalMapping
{
    public const int MaxTitleLength = 200;

    /// <summary>Longest property value read, in UTF-16 units; the rest is ignored (a rewrite keeps the line whole).</summary>
    public const int MaxValueLength = 64 * 1024;

    private const string DateFormat = "yyyyMMdd";
    private const string LocalFormat = "yyyyMMdd'T'HHmmss";
    private const string UtcFormat = "yyyyMMdd'T'HHmmss'Z'";
    private const int MaxLineOctets = 75;

    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
    private static readonly string[] WeekdayCodes = ["MO", "TU", "WE", "TH", "FR"];

    /// <summary>
    /// The occurrence in <paramref name="vevent"/>, or null without a UID or a readable start. <paramref name="instance"/>
    /// is the start and end <c>e_cal_client_generate_instances_sync</c> reports for it, which win over DTSTART/DTEND (a
    /// recurring event's text is its series'). Times are in <paramref name="zone"/>; a floating time or an unknown TZID
    /// is read as wall time there. The user's answer and whether they organize it come from ORGANIZER and ATTENDEE
    /// against <paramref name="userAddresses"/>.
    /// </summary>
    public static CalendarEvent? Event(
        string vevent, string calendarId, string? ownCalendarId, IReadOnlyCollection<string> userAddresses,
        TimeZoneInfo zone, (DateTimeOffset Start, DateTimeOffset End)? instance = null)
    {
        if (VEvent.Read(vevent) is not { } e || e.Value("UID") is not { Length: > 0 } uid) return null;
        var dtStart = ReadTime(e.Get("DTSTART"), zone);
        DateTimeOffset start, end;
        if (instance is { } times)
        {
            (start, end) = times;
        }
        else if (dtStart is { } first)
        {
            start = first.Instant;
            end = EndOf(e, first, zone);
        }
        else
        {
            return null;
        }
        if (end < start) end = start;

        var slot = ReadTime(e.Get("RECURRENCE-ID"), zone)?.Instant ?? start;
        var attendees = e.All("ATTENDEE").ToList();
        var response = Response(attendees.FirstOrDefault(a => IsUser(a.Value, userAddresses))?.Parameter("PARTSTAT"));
        // No ORGANIZER is not the user's: only EchoDiar's own calendar confirms an event without invitees.
        var organizedByUser = e.Get("ORGANIZER") is { } organizer && IsUser(organizer.Value, userAddresses);
        return new CalendarEvent(
            Id: OccurrenceId(uid, slot),
            Title: DisplayTitle(Unescape(e.Value("SUMMARY"))),
            Start: TimeZoneInfo.ConvertTime(start, zone),
            End: TimeZoneInfo.ConvertTime(end, zone),
            IsAllDay: dtStart is { IsDate: true },
            CalendarID: calendarId,
            // Location and notes are only scanned for a link, never kept.
            Link: MeetingLink.Find(UrlOf(e.Value("URL")), null, Unescape(e.Value("LOCATION")), Unescape(e.Value("DESCRIPTION"))),
            Declined: response == CalendarResponse.Declined,
            Canceled: string.Equals(e.Value("STATUS")?.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase),
            Confirmed: CalendarScheduler.IsConfirmed(organizedByUser, response, hasInvitees: attendees.Count > 0,
                isOwnCalendar: ownCalendarId is not null && calendarId == ownCalendarId))
        {
            // Invitees' display names only, never their address.
            Attendees = string.Join("\n", CalendarEvent.CleanAttendees(attendees.Select(a => DisplayTitle(a.Parameter("CN"))))),
        };
    }

    /// <summary>
    /// The form's values for <paramref name="occurrence"/> and whether its series repeats; null when either text has no
    /// readable start. The Repeat and End come from <paramref name="master"/>'s RRULE (null: the occurrence is the series
    /// or a one-off): Custom, with no End, for anything the form can't show.
    /// </summary>
    public static (CalendarEventDraft Draft, bool IsRecurring)? Draft(string occurrence, string? master, TimeZoneInfo zone)
    {
        if (VEvent.Read(occurrence) is not { } e || ReadTime(e.Get("DTSTART"), zone) is not { } start) return null;
        var series = master is null ? e : VEvent.Read(master);
        if (series is null || ReadTime(series.Get("DTSTART"), zone) is not { } seriesStart) return null;

        var rules = series.All("RRULE").ToList();
        var hasDates = series.Get("RDATE") is not null;
        var recurring = rules.Count > 0 || hasDates;
        var (repeat, repeatEnd) = rules.Count == 1 && !hasDates
            ? RepeatOf(rules[0].Value, seriesStart.Instant, zone)
            : (recurring ? Repeat.Custom : Repeat.None, (DateTimeOffset?)null);
        var draft = new CalendarEventDraft(
            DisplayTitle(Unescape(e.Value("SUMMARY"))), TimeZoneInfo.ConvertTime(start.Instant, zone),
            TimeZoneInfo.ConvertTime(EndOf(e, start, zone), zone), UrlOf(e.Value("URL"))?.AbsoluteUri ?? "", repeat,
            repeatEnd);
        return (draft, recurring);
    }

    /// <summary>
    /// The VEVENT text that saves <paramref name="draft"/>: a new event (a new UID) when <paramref name="original"/> is
    /// null, else <paramref name="original"/> with the form's fields replaced and every other line kept. The rule is
    /// kept as it is for Custom and for a single occurrence (RECURRENCE-ID); Repeat None also drops RDATE and EXDATE. An
    /// all-day original stays all-day. Times are written as wall time in <paramref name="zone"/> (UTC when it has no
    /// IANA id), so a series keeps its local hour across DST changes. Lines are folded at 75 octets and end in CRLF.
    /// </summary>
    /// <exception cref="FormatException"><paramref name="original"/> holds no VEVENT.</exception>
    public static string Component(CalendarEventDraft draft, string? original, TimeZoneInfo zone)
    {
        VEvent? e = null;
        if (original is not null && (e = VEvent.Read(original)) is null)
            throw new FormatException("The event to update is not a VEVENT.");
        var allDay = e is not null && ReadTime(e.Get("DTSTART"), zone) is { IsDate: true };
        var keepRule = draft.RepeatRule == Repeat.Custom || e?.Get("RECURRENCE-ID") is not null;
        var replaced = new HashSet<string>(StringComparer.Ordinal) { "SUMMARY", "DTSTART", "DTEND", "DURATION", "URL" };
        if (!keepRule) replaced.Add("RRULE");
        if (!keepRule && draft.RepeatRule == Repeat.None) replaced.UnionWith(["RDATE", "EXDATE"]);

        var lines = new List<string> { "BEGIN:VEVENT" };
        if (e is null)
        {
            lines.Add("UID:" + Guid.NewGuid().ToString("D"));
            lines.Add("DTSTAMP:" + DateTime.UtcNow.ToString(UtcFormat, CultureInfo.InvariantCulture));
        }
        lines.Add("SUMMARY:" + Escape(draft.Title.Trim()));
        var start = TimeZoneInfo.ConvertTime(draft.Start, zone);
        var end = TimeZoneInfo.ConvertTime(draft.End, zone);
        if (allDay)
        {
            var endDay = end.TimeOfDay == TimeSpan.Zero ? end.Date : end.Date.AddDays(1);
            lines.Add("DTSTART;VALUE=DATE:" + start.ToString(DateFormat, CultureInfo.InvariantCulture));
            lines.Add("DTEND;VALUE=DATE:" + (endDay > start.Date ? endDay : start.Date.AddDays(1))
                .ToString(DateFormat, CultureInfo.InvariantCulture));
        }
        else
        {
            lines.Add("DTSTART" + DateTimeText(start, zone));
            lines.Add("DTEND" + DateTimeText(end, zone));
        }
        if (draft.Url is { } url) lines.Add("URL:" + url.AbsoluteUri);
        if (!keepRule && RuleText(draft, zone, allDay) is { } rule) lines.Add("RRULE:" + rule);
        if (e is not null)
            lines.AddRange(e.Body.Where(line => line.Property is not { } p || !replaced.Contains(p.Name)).Select(line => line.Raw));
        lines.Add("END:VEVENT");

        var builder = new StringBuilder();
        foreach (var line in lines) AppendFolded(builder, line);
        return builder.ToString();
    }

    /// <summary>
    /// <paramref name="vevent"/> (a series) with each RRULE's UNTIL that is later than the last second of the day before
    /// <paramref name="slot"/> (in <paramref name="zone"/>, as Windows <c>EndOfDayBefore</c>) set to it, in UTC; null
    /// when no rule needs it (no UNTIL, a COUNT, an all-day DATE, or already in time). The day, not the second before
    /// the slot, is what the form's End Repeat reads back, so saving the series later keeps the cut. This also undoes an
    /// EDS slip in a this-and-future removal (<c>e_cal_util_normalize_rrule_until_value</c>, 3.44 and 3.56): for a series
    /// with a TZID it reads the UTC instant as wall time in that zone, so UNTIL moves by the zone's offset and, west of
    /// UTC, the removed occurrence stays.
    /// </summary>
    public static string? EndBefore(string vevent, DateTimeOffset slot, TimeZoneInfo zone)
    {
        if (VEvent.Read(vevent) is not { } e) return null;
        var day = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(slot, zone).Date, DateTimeKind.Unspecified);
        var last = new DateTimeOffset(day, zone.GetUtcOffset(day)).AddSeconds(-1);
        var lines = new List<string> { "BEGIN:VEVENT" };
        var changed = false;
        foreach (var (raw, property) in e.Body)
        {
            if (property is { Name: "RRULE" } && UntilAtMost(property.Value, last) is { } rule)
            {
                lines.Add("RRULE:" + rule);
                changed = true;
            }
            else
            {
                lines.Add(raw);
            }
        }
        if (!changed) return null;
        lines.Add("END:VEVENT");

        var builder = new StringBuilder();
        foreach (var line in lines) AppendFolded(builder, line);
        return builder.ToString();
    }

    /// <summary>The rule with its UTC date-time UNTIL lowered to <paramref name="last"/>; null when it has none or it is
    /// not later.</summary>
    private static string? UntilAtMost(string rule, DateTimeOffset last)
    {
        var parts = rule.Split(';');
        for (var i = 0; i < parts.Length; i++)
        {
            if (!parts[i].StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateTime.TryParseExact(parts[i][6..], UtcFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var until)
                || new DateTimeOffset(until, TimeSpan.Zero) <= last)
            {
                return null;
            }
            parts[i] = "UNTIL=" + last.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture);
            return string.Join(';', parts);
        }
        return null;
    }

    /// <summary>An occurrence's id: the event's UID and the occurrence's original start (its RECURRENCE-ID, else its
    /// start) in UTC round-trip form, as Windows <c>AppointmentMapping.OccurrenceId</c>.</summary>
    public static string OccurrenceId(string uid, DateTimeOffset originalStart) =>
        uid + "|" + originalStart.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The parts of an <see cref="OccurrenceId"/>; split at the last '|'.</summary>
    public static bool TryParseOccurrenceId(string id, out string uid, out DateTimeOffset originalStart)
    {
        uid = "";
        originalStart = default;
        var bar = id.LastIndexOf('|');
        if (bar <= 0) return false;
        if (!DateTimeOffset.TryParseExact(id[(bar + 1)..], "O", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out originalStart))
        {
            return false;
        }
        uid = id[..bar];
        return true;
    }

    /// <summary>
    /// An invite's text as safe display text (port of Windows <c>AppointmentMapping.DisplayTitle</c>): control and
    /// line/paragraph separators become spaces; format characters (bidi overrides and isolates, invisible marks) go,
    /// except the joiners U+200C/U+200D that emoji and some scripts need; whitespace runs become one space; trimmed; at
    /// most <see cref="MaxTitleLength"/> characters, never cutting a character in two. Empty when nothing is left.
    /// </summary>
    public static string DisplayTitle(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(Math.Min(text.Length, MaxTitleLength * 2));
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format && rune.Value is not (0x200C or 0x200D)) continue;
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                || Rune.IsWhiteSpace(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace) builder.Append(' ');
            pendingSpace = false;
            builder.Append(rune.ToString());
        }

        var clean = builder.ToString();
        if (clean.Length <= MaxTitleLength) return clean;
        var info = new StringInfo(clean);
        return info.LengthInTextElements <= MaxTitleLength
            ? clean
            : info.SubstringByTextElements(0, MaxTitleLength).TrimEnd();
    }

    // Reading

    /// <summary>A time read from a DTSTART-like property, and whether it was a date (an all-day value).</summary>
    private readonly record struct Time(DateTimeOffset Instant, bool IsDate);

    private static Time? ReadTime(Property? property, TimeZoneInfo zone) =>
        property is null ? null : ParseTime(property.Value.Trim(), property.Parameter("TZID"), zone);

    /// <summary>A DATE (midnight in <paramref name="zone"/>), a UTC DATE-TIME, or a wall time in its TZID (else in
    /// <paramref name="zone"/>); null for anything else.</summary>
    private static Time? ParseTime(string value, string? tzid, TimeZoneInfo zone)
    {
        if (value.Length == DateFormat.Length)
        {
            return DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && InRange(day)
                ? new Time(AtLocal(day, zone), true)
                : null;
        }
        if (value.EndsWith('Z'))
        {
            return DateTime.TryParseExact(value, UtcFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
                && InRange(utc)
                ? new Time(new DateTimeOffset(utc, TimeSpan.Zero), false)
                : null;
        }
        return DateTime.TryParseExact(value, LocalFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            && InRange(local)
            ? new Time(AtLocal(local, (tzid is null ? null : FindZone(tzid)) ?? zone), false)
            : null;
    }

    /// <summary>
    /// A year a day away from either end of <see cref="DateTimeOffset"/>'s range: the event text is untrusted, and a
    /// zone offset or the next day past those ends throws, which would fail the whole calendar read.
    /// </summary>
    private static bool InRange(DateTime time) => time.Year is > 1 and < 9999;

    /// <summary>DTEND, else the start (a date: the next day). DURATION is not read.</summary>
    private static DateTimeOffset EndOf(VEvent e, Time start, TimeZoneInfo zone) =>
        ReadTime(e.Get("DTEND"), zone)?.Instant
        ?? (start.IsDate ? AtLocal(TimeZoneInfo.ConvertTime(start.Instant, zone).Date.AddDays(1), zone) : start.Instant);

    /// <summary>
    /// The zone a TZID names: the id itself, else the part after each '/' in turn (libical's builtin ids carry a prefix,
    /// <c>/freeassociation.sourceforge.net/Europe/Paris</c>). Only plain zone names are looked up (the lookup reads the
    /// tz database's files): no leading '/', no "..", only letters, digits and <c>/_-+. </c>.
    /// </summary>
    private static TimeZoneInfo? FindZone(string tzid)
    {
        // A real id is short: a long one (untrusted text) is not worth a substring per '/'.
        if (tzid.Length > 256) return null;
        for (var id = tzid.Trim(); id.Length > 0;)
        {
            if (IsZoneName(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
            var slash = id.IndexOf('/');
            if (slash < 0) return null;
            id = id[(slash + 1)..];
        }
        return null;
    }

    private static bool IsZoneName(string id) =>
        id.Length <= 64 && id[0] != '/' && !id.Contains("..", StringComparison.Ordinal)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+' or '.' or ' ');

    /// <summary>The instant of wall-clock time <paramref name="local"/> in <paramref name="zone"/> (a time skipped by a
    /// DST gap gets the standard offset, as CalendarEventDraft does).</summary>
    private static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    /// <summary>The form's Repeat and End for an RRULE (port of Windows <c>AppointmentMapping.RepeatOf</c>): Custom, with
    /// no End, for an interval, a count, other days or any other part.</summary>
    private static (Repeat Repeat, DateTimeOffset? RepeatEnd) RepeatOf(string rule, DateTimeOffset seriesStart, TimeZoneInfo zone)
    {
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in rule.ToUpperInvariant().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0 || !parts.TryAdd(part[..equals], part[(equals + 1)..])) return (Repeat.Custom, null);
        }
        if (parts.Keys.Any(key => key is not ("FREQ" or "INTERVAL" or "UNTIL" or "BYDAY" or "BYMONTHDAY" or "WKST"))
            || parts.GetValueOrDefault("INTERVAL", "1") != "1")
        {
            return (Repeat.Custom, null);
        }
        DateTimeOffset? until = null;
        if (parts.TryGetValue("UNTIL", out var untilText))
        {
            if (ParseTime(untilText, null, zone) is not { } time) return (Repeat.Custom, null);
            until = time.Instant;
        }

        var start = TimeZoneInfo.ConvertTime(seriesStart, zone);
        var days = parts.TryGetValue("BYDAY", out var byDay) ? byDay.Split(',').ToHashSet(StringComparer.Ordinal) : null;
        var monthDay = parts.GetValueOrDefault("BYMONTHDAY");
        var repeat = parts.GetValueOrDefault("FREQ") switch
        {
            "DAILY" when days is null && monthDay is null => Repeat.Daily,
            "WEEKLY" when monthDay is null && days is not null && days.SetEquals(WeekdayCodes) => Repeat.Weekdays,
            "WEEKLY" when monthDay is null && (days is null || days.SetEquals([DayCodes[(int)start.DayOfWeek]])) => Repeat.Weekly,
            "MONTHLY" when days is null
                && (monthDay is null || monthDay == start.Day.ToString(CultureInfo.InvariantCulture)) => Repeat.Monthly,
            _ => Repeat.Custom,
        };
        return (repeat, repeat == Repeat.Custom ? null : until);
    }

    private static CalendarResponse Response(string? partStat) => partStat?.ToUpperInvariant() switch
    {
        "ACCEPTED" => CalendarResponse.Accepted,
        "TENTATIVE" => CalendarResponse.Tentative,
        "DECLINED" => CalendarResponse.Declined,
        _ => CalendarResponse.None,
    };

    /// <summary>Whether a CAL-ADDRESS (<c>mailto:a@b</c>) is one of the user's addresses, ignoring case.</summary>
    private static bool IsUser(string address, IReadOnlyCollection<string> userAddresses)
    {
        var plain = address.Trim();
        if (plain.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) plain = plain[7..];
        return plain.Length > 0 && userAddresses.Any(user => string.Equals(user.Trim(), plain, StringComparison.OrdinalIgnoreCase));
    }

    private static Uri? UrlOf(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url) ? url : null;

    /// <summary>A TEXT value with its escapes (<c>\\ \; \, \n \N</c>) undone.</summary>
    private static string? Unescape(string? value)
    {
        if (value is null || !value.Contains('\\')) return value;
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                c = value[++i];
                if (c is 'n' or 'N') c = '\n';
            }
            builder.Append(c);
        }
        return builder.ToString();
    }

    // Writing

    /// <summary>A TEXT value: backslash, ';' and ',' escaped, newlines as <c>\n</c>, other control characters dropped,
    /// so the text can't end the line and start a property.</summary>
    private static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\' or ';' or ',':
                    builder.Append('\\').Append(c);
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                default:
                    if (!char.IsControl(c)) builder.Append(c);
                    break;
            }
        }
        return builder.ToString();
    }

    /// <summary>";TZID=zone:wall time" in <paramref name="zone"/>, or ":UTC time" when the zone has no IANA id.</summary>
    private static string DateTimeText(DateTimeOffset local, TimeZoneInfo zone) =>
        zone.HasIanaId && IsZoneName(zone.Id)
            ? $";TZID={zone.Id}:{local.ToString(LocalFormat, CultureInfo.InvariantCulture)}"
            : ":" + local.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture);

    /// <summary>The RRULE for the form's Repeat and End (as Windows <c>AppointmentMapping.RuleFor</c>); null for None
    /// and Custom. UNTIL is the last second of the End day in UTC, or the End day itself for an all-day event.</summary>
    private static string? RuleText(CalendarEventDraft draft, TimeZoneInfo zone, bool allDay)
    {
        var start = TimeZoneInfo.ConvertTime(draft.Start, zone);
        var rule = draft.RepeatRule switch
        {
            Repeat.Daily => "FREQ=DAILY",
            Repeat.Weekdays => "FREQ=WEEKLY;BYDAY=" + string.Join(",", WeekdayCodes),
            Repeat.Weekly => "FREQ=WEEKLY;BYDAY=" + DayCodes[(int)start.DayOfWeek],
            Repeat.Monthly => "FREQ=MONTHLY;BYMONTHDAY=" + start.Day.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
        if (rule is null) return null;
        if (allDay && draft.RepeatEnd is { } day)
            return rule + ";UNTIL=" + TimeZoneInfo.ConvertTime(day, zone).ToString(DateFormat, CultureInfo.InvariantCulture);
        return draft.RepeatUntilIn(zone) is { } until
            ? rule + ";UNTIL=" + until.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture)
            : rule;
    }

    /// <summary><paramref name="line"/> folded at 75 octets (a continuation starts with a space), never inside a
    /// character, ending in CRLF.</summary>
    private static void AppendFolded(StringBuilder builder, string line)
    {
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > MaxLineOctets)
            {
                builder.Append("\r\n ");
                octets = 1;
            }
            builder.Append(rune.ToString());
            octets += rune.Utf8SequenceLength;
        }
        builder.Append("\r\n");
    }

    // Content lines

    /// <summary>One content line of the VEVENT itself (not of a nested component): name and parameter names in upper
    /// case, parameter values without their quotes, the value capped at <see cref="MaxValueLength"/>.</summary>
    private sealed record Property(string Name, IReadOnlyList<(string Name, string Value)> Parameters, string Value)
    {
        public string? Parameter(string name)
        {
            foreach (var (key, value) in Parameters)
                if (key == name) return value;
            return null;
        }

        /// <summary>The property of an unfolded line; null when it is malformed.</summary>
        public static Property? Parse(string line)
        {
            var i = 0;
            while (i < line.Length && line[i] is not (';' or ':')) i++;
            if (i == 0 || i == line.Length) return null;
            var name = line[..i].ToUpperInvariant();
            var parameters = new List<(string, string)>();
            while (line[i] == ';')
            {
                var nameStart = ++i;
                while (i < line.Length && line[i] is not ('=' or ';' or ':')) i++;
                if (i == line.Length) return null;
                var parameterName = line[nameStart..i].ToUpperInvariant();
                var value = new StringBuilder();
                if (line[i] == '=')
                {
                    var quoted = false;
                    for (i++; i < line.Length && (quoted || line[i] is not (';' or ':')); i++)
                    {
                        if (line[i] == '"') quoted = !quoted;
                        else value.Append(line[i]);
                    }
                    if (i == line.Length) return null;
                }
                parameters.Add((parameterName, Cap(value.ToString())));
            }
            return new Property(name, parameters, Cap(line[(i + 1)..]));
        }

        private static string Cap(string value)
        {
            if (value.Length <= MaxValueLength) return value;
            var end = char.IsHighSurrogate(value[MaxValueLength - 1]) ? MaxValueLength - 1 : MaxValueLength;
            return value[..end];
        }
    }

    /// <summary>The first VEVENT of a text: every unfolded line between its BEGIN and END in order (nested components
    /// included, for a rewrite), with the VEVENT's own properties parsed.</summary>
    private sealed class VEvent
    {
        public List<(string Raw, Property? Property)> Body { get; } = [];

        public Property? Get(string name) => All(name).FirstOrDefault();

        public IEnumerable<Property> All(string name) =>
            Body.Select(line => line.Property).OfType<Property>().Where(p => p.Name == name);

        public string? Value(string name) => Get(name)?.Value;

        /// <summary>The first VEVENT in <paramref name="text"/>; null when there is none or it has no END.</summary>
        public static VEvent? Read(string text)
        {
            VEvent? e = null;
            var depth = 0;
            foreach (var line in Unfold(text))
            {
                if (line.Length == 0) continue;
                if (e is null)
                {
                    if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
                    {
                        e = new VEvent();
                        depth = 1;
                    }
                    continue;
                }

                Property? property = null;
                if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
                {
                    depth++;
                }
                else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
                {
                    if (--depth == 0) return e;
                }
                else if (depth == 1)
                {
                    property = Property.Parse(line);
                }
                e.Body.Add((line, property));
            }
            return null;
        }

        /// <summary>RFC 5545 unfolding: a line starting with a space or tab continues the one before (CRLF or bare LF).</summary>
        private static IEnumerable<string> Unfold(string text)
        {
            StringBuilder? current = null;
            foreach (var piece in text.Split('\n'))
            {
                var line = piece.EndsWith('\r') ? piece[..^1] : piece;
                if (current is not null && line.Length > 0 && line[0] is ' ' or '\t')
                {
                    current.Append(line, 1, line.Length - 1);
                    continue;
                }
                if (current is not null) yield return current.ToString();
                current = new StringBuilder(line);
            }
            if (current is not null) yield return current.ToString();
        }
    }
}
