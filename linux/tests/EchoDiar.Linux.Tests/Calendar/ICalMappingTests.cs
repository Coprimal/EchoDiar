using System.Text;
using EchoDiar.Core.Calendar;
using EchoDiar.Linux.Core.Calendar;
using Repeat = EchoDiar.Core.Calendar.CalendarEventDraft.Repeat;

namespace EchoDiar.Linux.Tests.Calendar;

// Guards the iCalendar side of the EDS calendar store (11.2): the VEVENT text EDS hands out per occurrence becomes the
// Core CalendarEvent the scheduler and the calendar page read, and the event form's draft becomes the VEVENT text EDS
// saves, keeping what the form does not show. Event text comes from invites and from any process of the user (EDS is
// open to all of them): it is data, capped and stripped of control characters, and a title can't add a property.
public sealed class ICalMappingTests
{
    // UTC+2 without DST.
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02");

    private static readonly DateTimeOffset NineUtc = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A named zone from the system's tz database; skipped where there is none (a bare build image).</summary>
    private static TimeZoneInfo Named(string id)
    {
        Assert.SkipUnless(TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone), $"no tz database entry {id}");
        return zone!;
    }

    private static string Lines(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    [Fact]
    public void ARecurringInstanceTakesTheInstanceTimesAndTheInvitationsAnswer()
    {
        // The series as e_cal_client_generate_instances_sync reports one of its occurrences (the third Monday).
        var series = Lines(
            "BEGIN:VEVENT",
            "UID:sync-1@example.com",
            "DTSTAMP:20261201T080000Z",
            "DTSTART:20261207T090000Z",
            "DTEND:20261207T093000Z",
            "RRULE:FREQ=WEEKLY;COUNT=5",
            "SUMMARY:Weekly\\, sync",
            "ORGANIZER;CN=Boss:mailto:boss@example.com",
            "ATTENDEE;CN=\"Lee, Ann\";PARTSTAT=ACCEPTED:mailto:ann@example.com",
            "ATTENDEE;CN=Me;PARTSTAT=DECLINED:mailto:Me@Example.com",
            "BEGIN:VALARM",
            "ACTION:DISPLAY",
            "DESCRIPTION:https://meet.google.com/not-the-event",
            "TRIGGER:-PT15M",
            "END:VALARM",
            "DESCRIPTION:Join: https://zoom.us/j/123\\nThanks",
            "END:VEVENT");

        var @event = ICalMapping.Event(series, "personal", "echodiar", ["me@example.com"], Zone,
            (NineUtc, NineUtc.AddMinutes(30)));

        Assert.Equal(new CalendarEvent(
            Id: "sync-1@example.com|2026-12-21T09:00:00.0000000+00:00", Title: "Weekly, sync",
            Start: new DateTimeOffset(2026, 12, 21, 11, 0, 0, TimeSpan.FromHours(2)),
            End: new DateTimeOffset(2026, 12, 21, 11, 30, 0, TimeSpan.FromHours(2)), IsAllDay: false,
            CalendarID: "personal", Link: new MeetingLink("Zoom", new Uri("https://zoom.us/j/123")), Declined: true,
            Canceled: false, Confirmed: false) { Attendees = "Lee, Ann\nMe" }, @event);
        Assert.Equal(TimeSpan.FromHours(2), @event!.Start.Offset);

        Assert.True(ICalMapping.TryParseOccurrenceId(@event.Id, out var uid, out var slot));
        Assert.Equal(("sync-1@example.com", NineUtc), (uid, slot));
    }

    [Fact]
    public void AnAllDayEventRunsFromLocalMidnightToTheExclusiveEndDate()
    {
        var holiday = Lines(
            "BEGIN:VEVENT",
            "UID:holiday",
            "DTSTART;VALUE=DATE:20261224",
            "DTEND;VALUE=DATE:20261226",
            "SUMMARY:Holidays",
            "END:VEVENT");

        var @event = ICalMapping.Event(holiday, "personal", "echodiar", [], Zone);

        Assert.NotNull(@event);
        Assert.True(@event.IsAllDay);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.FromHours(2)), @event.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.FromHours(2)), @event.End);
        Assert.False(@event.Confirmed); // no invitees counts as the user's only in EchoDiar's own calendar
    }

    [Theory]
    [InlineData("DTSTART;VALUE=DATE:00010101")] // midnight in a zone east of UTC is before year 1 in UTC
    [InlineData("DTSTART:00010101T000000")]
    [InlineData("DTSTART;VALUE=DATE:99991231")] // its exclusive end is past year 9999
    public void ADateAtTheEdgeOfTheRangeIsReadAsMissingNotThrown(string start)
    {
        var hostile = Lines("BEGIN:VEVENT", "UID:edge", start, "SUMMARY:Edge", "END:VEVENT");

        var @event = ICalMapping.Event(hostile, "personal", null, [], Zone);
        var draft = ICalMapping.Draft(hostile, null, Zone);

        Assert.Null(@event);
        Assert.Null(draft);
    }

    [Theory]
    [InlineData("Europe/Paris", 19)]
    [InlineData("/freeassociation.sourceforge.net/Europe/Paris", 19)] // libical's builtin zone ids
    [InlineData("\"Europe/Paris\"", 19)]
    [InlineData("Mars/Olympus_Mons", 10)] // unknown: floating, read in the local zone
    [InlineData("../../../../etc/passwd", 10)]
    public void ATzidTimeBecomesTheSameInstantInTheLocalZone(string tzid, int localHour)
    {
        Named("Europe/Paris");
        var local = TimeZoneInfo.CreateCustomTimeZone("Test+10", TimeSpan.FromHours(10), "Test+10", "Test+10");
        var meeting = Lines(
            "BEGIN:VEVENT",
            "UID:paris",
            $"DTSTART;TZID={tzid}:20261214T100000",
            $"DTEND;TZID={tzid}:20261214T110000",
            "SUMMARY:Paris",
            "END:VEVENT");

        var @event = ICalMapping.Event(meeting, "personal", null, [], local);

        Assert.NotNull(@event);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, localHour, 0, 0, TimeSpan.FromHours(10)), @event.Start);
        Assert.Equal(TimeSpan.FromHours(10), @event.Start.Offset);
        Assert.Equal(TimeSpan.FromHours(1), @event.End - @event.Start);
    }

    [Fact]
    public void AnEditedEventRoundTripsAndKeepsWhatTheFormDoesNotShow()
    {
        var zone = Named("America/New_York");
        var longNote = "Agenda: " + string.Concat(Enumerable.Repeat("\u00E9t\u00E9 \U0001F600 ", 20));
        var original = Lines(
            "BEGIN:VEVENT",
            "UID:own-1",
            "DTSTAMP:20261001T080000Z",
            "DTSTART;TZID=/freeassociation.sourceforge.net/America/New_York:20261019T100000",
            "DTEND;TZID=/freeassociation.sourceforge.net/America/New_York:20261019T103000",
            "RRULE:FREQ=WEEKLY;BYDAY=MO;UNTIL=20261231T045959Z",
            "EXDATE;TZID=/freeassociation.sourceforge.net/America/New_York:20261026T100000",
            "SUMMARY:Standup",
            "URL:https://meet.google.com/abc-defg-hij",
            "LOCATION:Room 4",
            Fold("DESCRIPTION:" + longNote),
            "X-EVOLUTION-CALDAV-ETAG:\"42\"",
            "BEGIN:VALARM",
            "ACTION:DISPLAY",
            "DESCRIPTION:Standup soon",
            "TRIGGER:-PT10M",
            "END:VALARM",
            "END:VEVENT");

        var (draft, recurring) = ICalMapping.Draft(original, null, zone)!.Value;
        Assert.True(recurring);
        Assert.Equal(("Standup", "https://meet.google.com/abc-defg-hij", Repeat.Weekly),
            (draft.Title, draft.UrlText, draft.RepeatRule));
        Assert.Equal(new DateTimeOffset(2026, 10, 19, 10, 0, 0, TimeSpan.FromHours(-4)), draft.Start);
        Assert.Equal(new DateTime(2026, 12, 30), TimeZoneInfo.ConvertTime(draft.RepeatEnd!.Value, zone).Date);

        // Moved to Tuesdays 09:00, past the DST change on 1 November, with a title that tries to add an attendee.
        draft.Title = "Plan, review; ship\\n\r\nATTENDEE:mailto:evil@example.com";
        draft.Start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.FromHours(-4));
        draft.End = draft.Start.AddMinutes(45);
        draft.UrlText = "";
        draft.RepeatRule = Repeat.Weekdays;
        var saved = ICalMapping.Component(draft, original, zone);

        var lines = saved.Split("\r\n");
        Assert.Equal("", lines[^1]);
        Assert.All(lines, line => Assert.InRange(Encoding.UTF8.GetByteCount(line), 0, 75));
        var unfolded = saved.Replace("\r\n ", "");
        foreach (var kept in new[]
                 {
                     // The series is saved in the zone, not in UTC, so its wall time stays 09:00 after the DST change.
                     "DTSTART;TZID=America/New_York:20261020T090000",
                     "RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR;UNTIL=20261231T045959Z",
                     "UID:own-1", "LOCATION:Room 4", "DESCRIPTION:" + longNote, "X-EVOLUTION-CALDAV-ETAG:\"42\"",
                     "EXDATE;TZID=/freeassociation.sourceforge.net/America/New_York:20261026T100000",
                     "BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Standup soon\r\nTRIGGER:-PT10M\r\nEND:VALARM",
                 })
        {
            Assert.Contains(kept, unfolded);
        }
        Assert.DoesNotContain("URL:", unfolded);
        Assert.DoesNotContain(unfolded.Split("\r\n"),
            line => line.Contains("evil", StringComparison.Ordinal) && !line.StartsWith("SUMMARY:", StringComparison.Ordinal));

        var (reread, _) = ICalMapping.Draft(saved, null, zone)!.Value;
        Assert.Equal(("Plan, review; ship\\n ATTENDEE:mailto:evil@example.com", "", Repeat.Weekdays),
            (reread.Title, reread.UrlText, reread.RepeatRule));
        Assert.Equal((draft.Start, draft.End), (reread.Start, reread.End));
        Assert.Equal(new DateTime(2026, 12, 30), TimeZoneInfo.ConvertTime(reread.RepeatEnd!.Value, zone).Date);

        var @event = ICalMapping.Event(saved, "echodiar", "echodiar", [], zone);
        Assert.NotNull(@event);
        Assert.Equal(("", true), (@event.Attendees, @event.Confirmed));
    }

    [Fact]
    public void ANewEventGetsAUidAndOnlyTheFormsFields()
    {
        var draft = new CalendarEventDraft("Review", new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.FromHours(2)), "https://zoom.us/j/9", Repeat.Monthly);

        var text = ICalMapping.Component(draft, null, Zone);

        Assert.StartsWith("BEGIN:VEVENT\r\n", text);
        Assert.EndsWith("END:VEVENT\r\n", text);
        Assert.Contains("\r\nDTSTART:20261215T080000Z\r\n", text);
        Assert.Contains("\r\nRRULE:FREQ=MONTHLY;BYMONTHDAY=15\r\n", text);
        var @event = ICalMapping.Event(text, "echodiar", "echodiar", [], Zone);
        Assert.NotNull(@event);
        Assert.Equal(("Review", draft.Start, draft.End), (@event.Title, @event.Start, @event.End));
        Assert.Equal("Zoom", @event.Link?.ServiceName);
        Assert.True(ICalMapping.TryParseOccurrenceId(@event.Id, out var uid, out _));
        Assert.False(string.IsNullOrWhiteSpace(uid));
    }

    [Fact]
    public void InviteTextIsCappedAndStrippedOfControlCharacters()
    {
        var invite = Lines(
            "BEGIN:VEVENT",
            "UID:spoof",
            "DTSTART:20261214T090000Z",
            "SUMMARY:Pay\u202Egnp.exe\\nnow\u0007 " + new string('a', 500),
            "ATTENDEE;CN=\"Mallory\u0000\u2028Evil\";PARTSTAT=ACCEPTED:mailto:m@example.com",
            "END:VEVENT");

        var @event = ICalMapping.Event(invite, "work", null, [], Zone);

        Assert.NotNull(@event);
        Assert.Equal(ICalMapping.MaxTitleLength, @event.Title.Length);
        Assert.StartsWith("Paygnp.exe now " + "aaa", @event.Title);
        Assert.Equal("Mallory Evil", @event.Attendees);
        Assert.Equal(@event.Start, @event.End);
    }

    /// <summary>RFC 5545 folding at 75 octets, for the original text EDS would hand out.</summary>
    private static string Fold(string line)
    {
        var builder = new StringBuilder();
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > 75)
            {
                builder.Append("\r\n ");
                octets = 1;
            }
            builder.Append(rune.ToString());
            octets += rune.Utf8SequenceLength;
        }
        return builder.ToString();
    }

    [Fact]
    public void AThisAndFutureEndMovedPastTheSlotEndsOnTheDayBefore()
    {
        // As EDS 3.56 leaves a Chicago series cut at the Dec 18 19:00 occurrence (01:00Z): UNTIL 6 hours late. In the
        // test zone (UTC+2) that occurrence is on Dec 19, so the series ends at Dec 18 23:59:59 +02. A VALARM and a long
        // folded line are kept.
        var series = Lines(
            "BEGIN:VEVENT",
            "UID:daily-1",
            "DTSTART;TZID=America/Chicago:20261214T190000",
            "DTEND;TZID=America/Chicago:20261214T193000",
            "RRULE:FREQ=DAILY;UNTIL=20261219T065959Z",
            "DESCRIPTION:" + new string('x', 60) + "\r\n " + new string('y', 30),
            "BEGIN:VALARM",
            "ACTION:DISPLAY",
            "END:VALARM",
            "END:VEVENT");
        var slot = new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero);

        var ended = ICalMapping.EndBefore(series, slot, Zone);

        Assert.NotNull(ended);
        Assert.Contains("RRULE:FREQ=DAILY;UNTIL=20261218T215959Z\r\n", ended);
        Assert.Contains("BEGIN:VALARM\r\nACTION:DISPLAY\r\nEND:VALARM\r\n", ended);
        Assert.Contains("DTSTART;TZID=America/Chicago:20261214T190000\r\n", ended);
        Assert.EndsWith("END:VEVENT\r\n", ended);
        Assert.Contains("DESCRIPTION:" + new string('x', 60) + new string('y', 30), ended.Replace("\r\n ", ""));
        var mapped = ICalMapping.Event(ended, "cal", null, [], Zone);
        Assert.NotNull(mapped);
    }

    [Theory]
    [InlineData("FREQ=DAILY;UNTIL=20261218T205959Z")] // already before the slot's day
    [InlineData("FREQ=DAILY;COUNT=3")]
    [InlineData("FREQ=DAILY")]
    [InlineData("FREQ=DAILY;UNTIL=20261230")] // an all-day DATE: EDS ends it right
    public void AnEndAlreadyInTimeIsLeftAlone(string rule)
    {
        var series = Lines("BEGIN:VEVENT", "UID:daily-2", "DTSTART:20261214T190000Z", "RRULE:" + rule, "END:VEVENT");

        Assert.Null(ICalMapping.EndBefore(series, new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero), Zone));
    }
}
