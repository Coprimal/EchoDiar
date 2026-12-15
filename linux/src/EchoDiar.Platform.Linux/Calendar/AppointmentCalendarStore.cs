using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EchoDiar.Core.Calendar;
using EchoDiar.Linux.Core.Calendar;
using EchoDiar.Platform.Interop;

// Linux twin of windows/src/EchoDiar.Platform/Calendar/AppointmentCalendarStore.cs: same public API, on Evolution Data
// Server (spike 1.8, libecal through Interop/Eds.cs) instead of the Appointments API.
namespace EchoDiar.Platform.Calendar;

/// <summary>Why a calendar call failed (macOS <c>CalendarStoreError</c>), for the app's localized message.</summary>
public enum CalendarStoreError
{
    /// <summary>Calendar access is off (never asked, denied, or revoked in Windows Settings).</summary>
    NoAccess,
    /// <summary>The occurrence is no longer in EchoDiar's calendar.</summary>
    EventNotFound,
    /// <summary>Only events in EchoDiar's calendar can be changed.</summary>
    NotOwnEvent,
    /// <summary>The Appointments API failed or did not answer.</summary>
    Failed,
}

/// <summary>A failed calendar call. The message is short English for logs and never holds event content.</summary>
public sealed class CalendarStoreException(CalendarStoreError kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public CalendarStoreError Kind { get; } = kind;
}

/// <summary>
/// <see cref="ICalendarStore"/> on Evolution Data Server: every enabled calendar source of the user's ESource registry
/// is read (recurrences expanded by <c>e_cal_client_generate_instances_sync</c>), and EchoDiar writes only to its own
/// local calendar, the source <see cref="OwnUid"/> (created on the first save, as spike 1.8 did; its uid is the id the
/// app stores). EDS asks no consent: access is granted once the registry opens, and denied when the libraries or the
/// registry are missing (no calendar, not an error).
/// <para>
/// Every EDS call runs on one dedicated thread that runs a GLib main loop on its own thread-default context, where the
/// registry, the clients and their live views are made, so view and registry signals arrive there; they raise
/// <see cref="Changed"/> on the thread pool. Callers await the work with a timeout and are never blocked.
/// </para>
/// <para>
/// Event text comes from invites and from any process of the user: it is read through <see cref="ICalMapping"/>
/// (cleaned, capped) and never logged; only times, ids and EDS errors are.
/// </para>
/// </summary>
public sealed class AppointmentCalendarStore(Action<string>? log = null, Action<string>? info = null) : ICalendarStore
{
    /// <summary>EchoDiar's own calendar source: a fixed uid, so it is found again without matching a title (EDS's
    /// calendars are anyone's, unlike Windows' app-only store).</summary>
    private const string OwnUid = "echodiar-calendar";
    private const string OwnCalendarTitle = "EchoDiar";

    /// <summary>A call that has not answered by then fails.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>When the work item now running on the EDS thread began: every expansion it makes shares one
    /// <see cref="Expansion.MaxTime"/> from there.</summary>
    private long _workStarted;

    /// <summary>How long a connect waits for its backend (spike 1.8: 5 s for a new source, 3 ms after): a calendar not
    /// connected by then is skipped this time, as still loading.</summary>
    private const uint ConnectWaitSeconds = 1;

    /// <summary>An occurrence being changed is read again this far around its slot and its last known times.</summary>
    private static readonly TimeSpan OccurrenceLookaround = TimeSpan.FromDays(1);

#if DEBUG
    private const int LoggedInstances = 5;
#endif

    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _accessGate = new(1, 1);
    private readonly ConcurrentQueue<Action> _work = new();
    private CalendarAccess _access = CalendarAccess.NotDetermined;
    private nint _context;
    private GCHandle _self;
    private bool _unavailableLogged;
    private string? _registryError;

    // Only on the EDS thread.
    private nint _registry;
    private readonly Dictionary<string, (nint Client, nint View)> _calendars = new(StringComparer.Ordinal);
    private readonly HashSet<string> _zonesAdded = new(StringComparer.Ordinal);
#if DEBUG
    private int _instancesLogged;
#endif

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary><see cref="CalendarAccess.NotDetermined"/> until <see cref="RequestAccessAsync"/>, then granted or
    /// denied (no EDS libraries, or no registry).</summary>
    public CalendarAccess Access
    {
        get
        {
            lock (_sync) return _access;
        }
    }

    /// <summary>Loads EDS and opens the source registry (no consent prompt on Linux). An open registry is kept; a
    /// failure is retried on the next request, and logged once.</summary>
    public async Task<bool> RequestAccessAsync()
    {
        await _accessGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Access == CalendarAccess.Granted) return true;
            if (!Eds.TryLoad(out var missing))
            {
                if (!_unavailableLogged) Log(missing);
                _unavailableLogged = true;
                SetAccess(CalendarAccess.Denied);
                return false;
            }

            StartLoop();
            string? error;
            try
            {
                error = await Run(OpenRegistry).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                error = e is TimeoutException ? "no answer" : e.Message;
            }
            if (error is not null)
            {
                if (error != _registryError) Log($"no calendar registry: {error}");
                _registryError = error;
                SetAccess(CalendarAccess.Denied);
                return false;
            }
            SetAccess(CalendarAccess.Granted);
            return true;
        }
        finally
        {
            _accessGate.Release();
        }
    }

    public Task<IReadOnlyList<CalendarInfo>> CalendarsAsync()
    {
        if (Access != CalendarAccess.Granted) return Task.FromResult<IReadOnlyList<CalendarInfo>>([]);
        return Guard("calendars", () => Run(ListCalendars));
    }

    /// <summary>
    /// Instances overlapping [<paramref name="from"/>, <paramref name="to"/>] in every enabled calendar (each
    /// <see cref="CalendarEvent.CalendarID"/> is a source uid listed by <see cref="CalendarsAsync"/>). A calendar that
    /// does not connect in time is skipped this time and read on the next sync.
    /// </summary>
    public Task<IReadOnlyList<CalendarEvent>> EventsAsync(DateTimeOffset from, DateTimeOffset to, string? ownCalendarId)
    {
        if (to <= from || Access != CalendarAccess.Granted) return Task.FromResult<IReadOnlyList<CalendarEvent>>([]);
        return Guard("events", () => Run(() => ReadEvents(from, to, ownCalendarId)));
    }

    // EchoDiar's own calendar

    public Task<string> SaveEventAsync(
        CalendarEventDraft draft, CalendarEvent? editing, CalendarSpan span, string? storedCalendarId) =>
        Access != CalendarAccess.Granted ? Task.FromException<string>(NoAccess()) : Guard("save", () => Run(() =>
        {
            var client = OwnClient(create: editing is null) ?? throw NotOwn();
            var zone = TimeZoneInfo.Local;
            AddZone(client, zone);
            if (editing is null)
            {
                Create(client, ICalMapping.Component(draft, null, zone));
                return OwnUid;
            }

            var (uid, slot, master, seriesStart, recurring) = OwnMaster(client, editing);
            if (!recurring || (span == CalendarSpan.ThisAndFuture && slot <= seriesStart))
            {
                // A one-off, or the whole series from its first occurrence.
                Modify(client, ICalMapping.Component(draft, master, zone), Eds.ModAll);
            }
            else if (span == CalendarSpan.ThisEvent)
            {
                // One occurrence can't change the rule: a detached instance, from the occurrence's own text.
                var occurrence = Occurrence(client, editing, slot, uid);
                Modify(client, ICalMapping.Component(draft, WithoutRecurrence(occurrence.Text), zone), Eds.ModThis);
            }
            else
            {
                Split(client, uid, slot, Occurrence(client, editing, slot, uid).Rid, master, draft, zone);
            }
            return OwnUid;
        }));

    public Task DeleteEventAsync(CalendarEvent @event, CalendarSpan span, string? storedCalendarId) =>
        Access != CalendarAccess.Granted ? Task.FromException(NoAccess()) : Guard("delete", () => Run(() =>
        {
            var client = OwnClient(create: false) ?? throw NotOwn();
            var (uid, slot, _, seriesStart, recurring) = OwnMaster(client, @event);
            if (!recurring || (span == CalendarSpan.ThisAndFuture && slot <= seriesStart))
            {
                Remove(client, uid, null, Eds.ModAll);
            }
            else
            {
                Remove(client, uid, Occurrence(client, @event, slot, uid).Rid,
                    span == CalendarSpan.ThisEvent ? Eds.ModThis : Eds.ModThisAndFuture);
                if (span == CalendarSpan.ThisAndFuture) EndSeriesBefore(client, uid, slot);
            }
            return true;
        }));

    public async Task<(CalendarEventDraft Draft, bool IsRecurring)?> DraftAsync(CalendarEvent @event, string? storedCalendarId)
    {
        if (Access != CalendarAccess.Granted) return null;
        try
        {
            return await Guard("draft", () => Run(() =>
            {
                if (OwnClient(create: false) is not { } client) return null;
                var (uid, slot, master, _, recurring) = OwnMaster(client, @event);
                // ICalMapping.Draft reads the occurrence's own DTSTART/DTEND: a series' text would show its first one.
                var occurrence = recurring ? Occurrence(client, @event, slot, uid).Text : master;
                return ICalMapping.Draft(occurrence, recurring ? master : null, TimeZoneInfo.Local);
            })).ConfigureAwait(false);
        }
        catch (CalendarStoreException ex)
        {
            Log(ex.Message);
            return null;
        }
    }

    // On the EDS thread

    private unsafe string? OpenRegistry()
    {
        if (_registry != 0) return null;
        var registry = Eds.e_source_registry_new_sync(0, out var error);
        if (registry == 0) return Eds.Take(error, "e_source_registry_new_sync").Message;
        _registry = registry;
        foreach (var signal in (string[])["source-added", "source-removed", "source-enabled", "source-disabled"])
        {
            Eds.g_signal_connect_data(registry, signal, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnSignal,
                GCHandle.ToIntPtr(_self), 0, 0);
        }
        return null;
    }

    private IReadOnlyList<CalendarInfo> ListCalendars()
    {
        var list = new List<CalendarInfo>();
        Eds.EnabledSources(_registry, Eds.CalendarExtension, source =>
        {
            var uid = Eds.Borrowed(Eds.e_source_get_uid(source)) ?? "";
            if (uid.Length == 0) return;
            list.Add(new CalendarInfo(uid, ICalMapping.DisplayTitle(Eds.Own(Eds.e_source_dup_display_name(source))),
                ICalMapping.DisplayTitle(ParentName(source)), uid == OwnUid));
        });
        return list
            .OrderBy(c => c.SourceTitle, StringComparer.Ordinal)
            .ThenBy(c => c.Title, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The display name of the source's parent (its account, or "On This Computer"); "" without one.</summary>
    private string ParentName(nint source)
    {
        var parentUid = Eds.Own(Eds.e_source_dup_parent(source));
        if (parentUid.Length == 0) return "";
        var parent = Eds.e_source_registry_ref_source(_registry, parentUid);
        if (parent == 0) return "";
        try
        {
            return Eds.Own(Eds.e_source_dup_display_name(parent));
        }
        finally
        {
            Eds.g_object_unref(parent);
        }
    }

    private IReadOnlyList<CalendarEvent> ReadEvents(DateTimeOffset from, DateTimeOffset to, string? ownCalendarId)
    {
        var addresses = UserAddresses();
        var events = new List<CalendarEvent>();
        var enabled = new HashSet<string>(StringComparer.Ordinal) { OwnUid };
        Eds.EnabledSources(_registry, Eds.CalendarExtension, source =>
        {
            var uid = Eds.Borrowed(Eds.e_source_get_uid(source)) ?? "";
            if (uid.Length == 0) return;
            enabled.Add(uid);
            if (Client(source, uid) is not { } client) return;
            foreach (var (e, _) in Collect(client, uid, from, to, ownCalendarId, addresses)) events.Add(e);
        });

        // Calendars removed or disabled since: their client and view go.
        foreach (var uid in _calendars.Keys.Where(uid => !enabled.Contains(uid)).ToList()) Close(uid);
        return events;
    }

    /// <summary>The occurrences of one calendar in the range, each with the instance EDS generated for it.</summary>
    private List<(CalendarEvent Event, Eds.Instance Instance)> Collect(nint client, string calendarUid,
        DateTimeOffset from, DateTimeOffset to, string? ownCalendarId, IReadOnlyCollection<string> addresses)
    {
        var instances = Generate(client, from, to);
#if DEBUG
        var own = calendarUid == OwnUid;
#endif
        var read = new List<(CalendarEvent, Eds.Instance)>(instances.Count);
        foreach (var instance in instances)
        {
            if (instance.Start is not { } start || instance.End is not { } end)
            {
                Log("skipped an instance with an unreadable time");
                continue;
            }
            if (ICalMapping.Event(instance.Text, calendarUid, ownCalendarId, addresses, TimeZoneInfo.Local, (start, end))
                is not { } e)
            {
                continue;
            }
            read.Add((e, instance));
#if DEBUG
            // Not in Release: app.log, which users attach to public issues, would hold the events' times.
            if (own && _instancesLogged < LoggedInstances)
            {
                _instancesLogged++;
                Log($"own instance: start {instance.StartText} zone {instance.StartTzid ?? "none"} → {start:O}; "
                    + $"rid {instance.Rid ?? "none"}{(instance.RidFromStart ? " (from the start, no RECURRENCE-ID)" : "")}; "
                    + $"lines {TimeLines(instance.Text)}");
            }
#endif
        }
        return read;
    }

    /// <summary>
    /// The instances of one calendar in the range. The file backend (local calendars) leaves an occurrence changed with
    /// MOD_THIS out of the interval tree its time-range queries search (e-cal-backend-file.c modify_objects, EDS 3.44
    /// and 3.56): <c>generate_instances_sync</c> then shows the occurrence unchanged, or as it was before the last
    /// change, until the calendar is loaded again. Removing a changed occurrence leaves it in that tree too
    /// (remove_instance), so an event deleted outright can still come back from it. So each series found is expanded
    /// again from its master, whose changed occurrences <c>get_objects_for_uid</c> reads from the stored data, and the
    /// occurrences of an event no longer stored are dropped.
    /// </summary>
    private unsafe List<Eds.Instance> Generate(nint client, DateTimeOffset from, DateTimeOffset to)
    {
        long start = from.ToUnixTimeSeconds(), end = to.ToUnixTimeSeconds();
        var instances = Expand(data => Eds.e_cal_client_generate_instances_sync(client, start, end, 0, &OnInstance, data)).Instances;
        foreach (var uid in instances.Where(i => i.Rid is not null).Select(i => i.Uid).OfType<string>().Distinct().ToList())
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(_workStarted) > Expansion.MaxTime)
            {
                Log("series rereads stopped: out of time");
                break;
            }
            if (Eds.e_cal_client_get_object_sync(client, uid, null, out var master, 0, out var error) == 0 || master == 0)
            {
                var failure = Eds.Take(error, "e_cal_client_get_object_sync");
                if (failure.NotFound)
                {
                    instances.RemoveAll(i => i.Uid == uid);
                    Log("occurrences of an event dropped: no longer stored");
                }
                // Otherwise keep the first read: an answer a little stale beats no occurrence at all.
                else Log($"series reread skipped: {failure.Message}");
                continue;
            }
            try
            {
                if (Eds.e_cal_util_component_has_recurrences(master) == 0) continue;
                var series = Expand(data =>
                    Eds.e_cal_client_generate_instances_for_object_sync(client, master, start, end, 0, &OnInstance, data),
                    oneEvent: true);
                // Cut off by the time bound: keep the first read of this series (as when the reread fails) and stop.
                if (series.TimedOut) break;
                instances.RemoveAll(i => i.Uid == uid);
                instances.AddRange(series.Instances);
            }
            finally
            {
                Eds.g_object_unref(master);
            }
        }
        return instances;
    }

    /// <summary>The expansion of one generate call (its instances, reported through <see cref="OnInstance"/>), within its limits
    /// (<paramref name="oneEvent"/>: a single series, which stops once that event is over its limits); a truncation is
    /// logged.</summary>
    private Expansion Expand(Action<nint> generate, bool oneEvent = false)
    {
        var expansion = new Expansion(oneEvent, _workStarted);
        var handle = GCHandle.Alloc(expansion);
        try
        {
            generate(GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        if (expansion.Skipped > 0)
            Log($"skipped {expansion.Skipped} occurrences over the limits"
                + (expansion.Stopped ? "; the expansion was stopped" : ""));
        return expansion;
    }

    /// <summary>
    /// What one expansion has copied out. Calendar text is untrusted: a rule such as FREQ=SECONDLY gives hundreds of
    /// thousands of occurrences in the 7-day range, each with the event's text. So each event (uid) keeps at most
    /// <see cref="MaxPerEvent"/> occurrences and <see cref="MaxTextPerEvent"/> characters of text; its later ones are
    /// skipped by uid alone, before their text is made, and charged to nothing, so a flooding event never uses up the
    /// budget of the others (libical still generates its occurrences, within the 7-day range). Past
    /// <see cref="MaxInstances"/> kept or <see cref="MaxText"/> characters read in all, or <see cref="MaxTime"/> after
    /// the work item began (one bound for all its expansions, well inside the call timeout), the expansion stops.
    /// </summary>
    private sealed class Expansion(bool oneEvent, long workStarted)
    {
        public const int MaxPerEvent = 500, MaxInstances = 5000;
        public const long MaxTextPerEvent = 4L << 20, MaxText = 32L << 20;
        public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(10);

        public enum Verdict { Take, Skip, Stop }

        public readonly List<Eds.Instance> Instances = [];
        private readonly Dictionary<string, (int Count, long Text)> _perEvent = new(StringComparer.Ordinal);
        private readonly HashSet<string> _full = new(StringComparer.Ordinal);
        private long _text;

        public int Skipped { get; private set; }
        public bool Stopped { get; private set; }

        /// <summary>Stopped by <see cref="MaxTime"/>, so the expansion may miss occurrences of any event.</summary>
        public bool TimedOut { get; private set; }

        /// <summary>Whether an occurrence of event <paramref name="uid"/> is worth reading, from its uid alone.</summary>
        public Verdict Admit(string? uid)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(workStarted) > MaxTime)
            {
                Skipped++;
                TimedOut = true;
                return Stop();
            }
            if (_full.Contains(uid ?? ""))
            {
                Skipped++;
                return oneEvent ? Stop() : Verdict.Skip;
            }
            if (Instances.Count < MaxInstances && _text < MaxText) return Verdict.Take;
            Skipped++;
            return Stop();
        }

        /// <summary>Keeps <paramref name="instance"/> of event <paramref name="uid"/> (as <see cref="Admit"/> read it)
        /// when it fits; false when the expansion must stop.</summary>
        public bool Add(Eds.Instance instance, string? uid)
        {
            var key = uid ?? "";
            _perEvent.TryGetValue(key, out var used);
            if (used.Text + instance.Text.Length > MaxTextPerEvent)
            {
                _full.Add(key);
                Skipped++;
                if (!oneEvent) return true;
                Stop();
                return false;
            }
            if (_text + instance.Text.Length > MaxText)
            {
                Skipped++;
                Stop();
                return false;
            }
            used = (used.Count + 1, used.Text + instance.Text.Length);
            _perEvent[key] = used;
            if (used.Count >= MaxPerEvent) _full.Add(key);
            _text += instance.Text.Length;
            Instances.Add(instance);
            return true;
        }

        private Verdict Stop()
        {
            Stopped = true;
            return Verdict.Stop;
        }
    }

    /// <summary>The DTSTART, DTEND and RECURRENCE-ID lines of a VEVENT (times only, never content), for logs.</summary>
    private static string TimeLines(string vevent) => string.Join(" | ", vevent.Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(line => line.StartsWith("DTSTART", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("DTEND", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("RECURRENCE-ID", StringComparison.OrdinalIgnoreCase))
        .Select(line => line.Length > 120 ? line[..120] : line));

    /// <summary>The user's mail addresses (mail identities and account identities), for ORGANIZER and ATTENDEE.</summary>
    private HashSet<string> UserAddresses()
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Eds.EnabledSources(_registry, Eds.MailIdentityExtension, source =>
        {
            var address = Eds.Own(Eds.e_source_mail_identity_dup_address(Eds.e_source_get_extension(source, Eds.MailIdentityExtension)));
            if (address.Contains('@')) addresses.Add(address.Trim());
        });
        Eds.EnabledSources(_registry, Eds.CollectionExtension, source =>
        {
            var identity = Eds.Own(Eds.e_source_collection_dup_identity(Eds.e_source_get_extension(source, Eds.CollectionExtension)));
            if (identity.Contains('@')) addresses.Add(identity.Trim());
        });
        return addresses;
    }

    /// <summary>The connected client of a source, with its live view; null when it does not connect (yet).</summary>
    private nint? Client(nint source, string uid)
    {
        if (_calendars.TryGetValue(uid, out var open)) return open.Client;
        var client = Eds.e_cal_client_connect_sync(source, Eds.SourceTypeEvents, ConnectWaitSeconds, 0, out var error);
        if (client == 0)
        {
            Log($"a calendar is not connected yet: {Eds.Take(error, "e_cal_client_connect_sync").Message}");
            return null;
        }
        _calendars[uid] = (client, OpenView(client, uid));
        return client;
    }

    /// <summary>
    /// A live view of every object in the calendar ("#t"), without the initial objects (each later add, change or
    /// removal raises <see cref="Changed"/>); 0 when it can't be made, which only loses the notifications.
    /// </summary>
    private unsafe nint OpenView(nint client, string uid)
    {
        nint view = 0;
        try
        {
            Eds.Check(Eds.e_cal_client_get_view_sync(client, "#t", out view, 0, out var error) != 0, error,
                "e_cal_client_get_view_sync");
            Eds.e_cal_client_view_set_flags(view, Eds.ViewFlagsNone, out error);
            Eds.Check(true, error, "e_cal_client_view_set_flags");
            var handler = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnSignal;
            foreach (var signal in (string[])["objects-added", "objects-modified", "objects-removed"])
                Eds.g_signal_connect_data(view, signal, handler, GCHandle.ToIntPtr(_self), 0, 0);
            Eds.e_cal_client_view_start(view, out error);
            Eds.Check(true, error, "e_cal_client_view_start");
            return view;
        }
        catch (Eds.EdsException e)
        {
            Log($"no change notifications for a calendar: {e.Message}");
            if (view != 0) Eds.g_object_unref(view);
            return 0;
        }
    }

    private void Close(string uid)
    {
        if (!_calendars.Remove(uid, out var open)) return;
        if (open.View != 0)
        {
            Eds.e_cal_client_view_stop(open.View, out var error);
            if (error != 0) Log(Eds.Take(error, "e_cal_client_view_stop").Message);
            Eds.g_object_unref(open.View);
        }
        Eds.g_object_unref(open.Client);
    }

    /// <summary>
    /// The client of EchoDiar's calendar: the source <see cref="OwnUid"/>, made as a local calendar when missing and
    /// <paramref name="create"/> (spike 1.8); null when missing and not created.
    /// </summary>
    private nint? OwnClient(bool create)
    {
        if (Access != CalendarAccess.Granted) throw NoAccess();
        var source = Eds.e_source_registry_ref_source(_registry, OwnUid);
        if (source == 0)
        {
            // Removed by another app while open: its client is stale, and a re-created source needs a new one.
            Close(OwnUid);
            _zonesAdded.Clear(); // the zones were added to the removed calendar
            if (!create) return null;
            source = CreateOwnSource();
        }
        try
        {
            return Client(source, OwnUid)
                ?? throw new CalendarStoreException(CalendarStoreError.Failed, "EchoDiar's calendar is not connected yet.");
        }
        finally
        {
            Eds.g_object_unref(source);
        }
    }

    private nint CreateOwnSource()
    {
        var source = Eds.e_source_new_with_uid(OwnUid, 0, out var error);
        if (source == 0) throw Eds.Take(error, "e_source_new_with_uid");
        try
        {
            Eds.e_source_set_display_name(source, OwnCalendarTitle);
            Eds.e_source_set_parent(source, "local-stub");
            Eds.e_source_backend_set_backend_name(Eds.e_source_get_extension(source, Eds.CalendarExtension), "local");
            Eds.Check(Eds.e_source_registry_commit_source_sync(_registry, source, 0, out error) != 0, error,
                "e_source_registry_commit_source_sync");
        }
        finally
        {
            Eds.g_object_unref(source);
        }
        Log($"created EchoDiar's calendar {OwnUid}", info);

        // The registry lists a committed source a moment later (spike 1.8 polled for it).
        for (var i = 0; i < 50; i++)
        {
            var added = Eds.e_source_registry_ref_source(_registry, OwnUid);
            if (added != 0) return added;
            Thread.Sleep(100);
        }
        throw new CalendarStoreException(CalendarStoreError.Failed, "EchoDiar's calendar was created but is not listed yet.");
    }

    /// <summary>
    /// The series (or one-off) behind <paramref name="event"/> in the own calendar, refetched: its uid, the occurrence's
    /// slot, the series' text, its start and whether it repeats. Throws unless the event is in the own calendar.
    /// </summary>
    private (string Uid, DateTimeOffset Slot, string Master, DateTimeOffset SeriesStart, bool Recurring) OwnMaster(
        nint client, CalendarEvent @event)
    {
        if (@event.CalendarID != OwnUid || !ICalMapping.TryParseOccurrenceId(@event.Id, out var uid, out var slot))
            throw NotOwn();
        var master = Get(client, uid) ?? throw NotFound();
        if (ICalMapping.Draft(master, null, TimeZoneInfo.Local) is not { } series)
            throw new CalendarStoreException(CalendarStoreError.Failed, "The event has no readable start.");
        return (uid, slot, master, series.Draft.Start, series.IsRecurring);
    }

    /// <summary>
    /// The occurrence as EDS generates it now, read again around its slot and its last known times: the rid it is keyed
    /// by and its own text. For an occurrence never changed, that instance (DTSTART/DTEND of the occurrence, RECURRENCE-ID
    /// in UTC, the series' RRULE) is the only per-occurrence text: <c>get_object(uid, rid)</c> answers a copy of the
    /// series with only a RECURRENCE-ID added (<c>e_cal_util_construct_instance</c>). Throws EventNotFound when the
    /// occurrence is not there any more.
    /// </summary>
    private (string Rid, string Text) Occurrence(nint client, CalendarEvent @event, DateTimeOffset slot, string uid)
    {
        var from = (slot < @event.Start ? slot : @event.Start) - OccurrenceLookaround;
        var to = (slot > @event.End ? slot : @event.End) + OccurrenceLookaround;
        var found = Collect(client, OwnUid, from, to, OwnUid, []).FirstOrDefault(read => read.Event.Id == @event.Id);
        if (found.Instance is not { } instance) throw NotFound();
        if (instance.Rid is not { } rid)
        {
            Log("an occurrence has no rid");
            throw NotFound();
        }
        return (rid, instance.Text);
    }

    /// <summary>The series' text (or the one-off's); null when it is not in the calendar. With changed occurrences EDS
    /// answers a VCALENDAR with the series first, which <see cref="ICalMapping"/> reads.</summary>
    private static string? Get(nint client, string uid)
    {
        if (Eds.e_cal_client_get_object_sync(client, uid, null, out var component, 0, out var error) == 0 || component == 0)
        {
            var failure = Eds.Take(error, "e_cal_client_get_object_sync");
            if (failure.NotFound) return null;
            throw failure;
        }
        try
        {
            return Eds.Own(Eds.i_cal_component_as_ical_string(component));
        }
        finally
        {
            Eds.g_object_unref(component);
        }
    }

    /// <summary>
    /// An occurrence's text without RRULE, RDATE, EXDATE and EXRULE: the instance EDS generates keeps its series' rule,
    /// and the file backend stores a changed occurrence as sent.
    /// </summary>
    private static string WithoutRecurrence(string vevent)
    {
        var component = Parse(vevent);
        try
        {
            foreach (var name in (string[])["RRULE", "RDATE", "EXDATE", "EXRULE"])
                Eds.e_cal_util_component_remove_property_by_kind(component, Eds.i_cal_property_kind_from_string(name), 1);
            return Eds.Own(Eds.i_cal_component_as_ical_string(component));
        }
        finally
        {
            Eds.g_object_unref(component);
        }
    }

    private string Create(nint client, string vevent, string? newUid = null)
    {
        var component = Parse(vevent);
        try
        {
            if (newUid is not null) Eds.i_cal_component_set_uid(component, newUid);
            Eds.Check(Eds.e_cal_client_create_object_sync(client, component, 0, out var uid, 0, out var error) != 0, error,
                "e_cal_client_create_object_sync");
            return Eds.Own(uid);
        }
        finally
        {
            Eds.g_object_unref(component);
        }
    }

    private static void Modify(nint client, string vevent, int mod)
    {
        var component = Parse(vevent);
        try
        {
            Eds.Check(Eds.e_cal_client_modify_object_sync(client, component, mod, 0, 0, out var error) != 0, error,
                "e_cal_client_modify_object_sync");
        }
        finally
        {
            Eds.g_object_unref(component);
        }
    }

    private static void Remove(nint client, string uid, string? rid, int mod) =>
        Eds.Check(Eds.e_cal_client_remove_object_sync(client, uid, rid, mod, 0, 0, out var error) != 0, error,
            "e_cal_client_remove_object_sync");

    private static nint Parse(string vevent)
    {
        var component = Eds.i_cal_component_new_from_string(vevent);
        return component != 0
            ? component
            : throw new CalendarStoreException(CalendarStoreError.Failed, "The event text could not be parsed.");
    }

    /// <summary>
    /// "This and Future Events" from an occurrence after the first (as on Windows, no direct edit): a new series (a new
    /// uid) from the series' text with the draft applied, then the old series ended before the occurrence
    /// (<c>E_CAL_OBJ_MOD_THIS_AND_FUTURE</c> removal, which keeps its earlier changed occurrences). The new series is
    /// removed again when the old one can't be ended, so a failure duplicates or loses nothing.
    /// </summary>
    private void Split(
        nint client, string uid, DateTimeOffset slot, string rid, string master, CalendarEventDraft draft, TimeZoneInfo zone)
    {
        var next = Create(client, ICalMapping.Component(draft, master, zone), Guid.NewGuid().ToString("D"));
        try
        {
            Remove(client, uid, rid, Eds.ModThisAndFuture);
        }
        catch (Exception)
        {
            try
            {
                Remove(client, next, null, Eds.ModAll);
            }
            catch (Eds.EdsException e)
            {
                Log(e.Message);
            }
            throw;
        }
        EndSeriesBefore(client, uid, slot);
    }

    /// <summary>
    /// After a this-and-future removal, ends the series on the day before <paramref name="slot"/>, as Windows does: EDS
    /// sets its UNTIL off by the series' UTC offset (<see cref="ICalMapping.EndBefore"/>). Nothing to do when the series
    /// is gone or already ends in time. A failure is only logged: the removal itself is done.
    /// </summary>
    private void EndSeriesBefore(nint client, string uid, DateTimeOffset slot)
    {
        try
        {
            if (Get(client, uid) is not { } master || ICalMapping.EndBefore(master, slot, TimeZoneInfo.Local) is not { } ended) return;
            Modify(client, ended, Eds.ModAll);
            Log("a series now ends before its removed occurrences");
        }
        catch (Exception e) when (e is Eds.EdsException or CalendarStoreException)
        {
            Log($"series end not corrected: {e.Message}");
        }
    }

    /// <summary>
    /// Adds the builtin definition of <paramref name="zone"/> to the calendar once, before a write whose times carry
    /// <c>TZID=&lt;IANA id&gt;</c> (ICalMapping writes no VTIMEZONE). A failure is logged; EDS also resolves builtin
    /// zone ids itself.
    /// </summary>
    private void AddZone(nint client, TimeZoneInfo zone)
    {
        if (!zone.HasIanaId || !_zonesAdded.Add(zone.Id)) return;
        var builtin = Eds.i_cal_timezone_get_builtin_timezone(zone.Id);
        if (builtin == 0)
        {
            Log($"no builtin zone {zone.Id}");
            return;
        }
        if (Eds.e_cal_client_add_timezone_sync(client, builtin, 0, out var error) == 0 || error != 0)
        {
            _zonesAdded.Remove(zone.Id);
            Log(Eds.Take(error, "e_cal_client_add_timezone_sync").Message);
            return;
        }
        Log($"added zone {zone.Id} as {Eds.Borrowed(Eds.i_cal_timezone_get_tzid(builtin))}", info);
    }

    // The EDS thread

    private void StartLoop()
    {
        if (_context != 0) return;
        _self = GCHandle.Alloc(this);
        var context = Eds.g_main_context_new();
        var thread = new Thread(() =>
        {
            Eds.g_main_context_push_thread_default(context);
            Eds.g_main_loop_run(Eds.g_main_loop_new(context, 0));
        })
        {
            IsBackground = true,
            Name = "EchoDiar calendar (EDS)",
        };
        thread.Start();
        _context = context;
    }

    /// <summary>Runs <paramref name="work"/> on the EDS thread; fails with a <see cref="TimeoutException"/> after
    /// <see cref="CallTimeout"/>.</summary>
    private unsafe Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try
            {
                _workStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                done.TrySetResult(work());
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        });
        Eds.g_main_context_invoke(_context, &OnWork, GCHandle.ToIntPtr(_self));
        return done.Task.WaitAsync(CallTimeout);
    }

    private static AppointmentCalendarStore Of(nint data) => (AppointmentCalendarStore)GCHandle.FromIntPtr(data).Target!;

    /// <summary>GSourceFunc: runs the queued work; G_SOURCE_REMOVE.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnWork(nint data)
    {
        try
        {
            var store = Of(data);
            while (store._work.TryDequeue(out var work)) work();
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: calendar: work failed: {e}");
        }
        return 0;
    }

    /// <summary>Registry source-added/removed/enabled/disabled and view objects-added/modified/removed: all take
    /// (instance, pointer, user data).</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSignal(nint instance, nint argument, nint data)
    {
        try
        {
            Of(data).RaiseChanged();
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: calendar: change signal failed: {e}");
        }
    }

    /// <summary>ECalRecurInstanceCb: copies the instance out when <see cref="Expansion.Admit"/> takes it; TRUE to go
    /// on, FALSE once the expansion's limits are reached.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnInstance(nint component, nint start, nint end, nint data, nint cancellable, nint error)
    {
        try
        {
            var expansion = (Expansion)GCHandle.FromIntPtr(data).Target!;
            var uid = Eds.UidOf(component);
            switch (expansion.Admit(uid))
            {
                case Expansion.Verdict.Stop:
                    return 0;
                case Expansion.Verdict.Take when !expansion.Add(Eds.ReadInstance(component, start, end, TimeZoneInfo.Local), uid):
                    return 0;
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"EchoDiar: calendar: skipped an instance: {e.Message}");
        }
        return 1;
    }

    /// <summary>Raises <see cref="Changed"/> on the thread pool, so a handler never runs on (or waits for) the EDS
    /// thread.</summary>
    private void RaiseChanged() => ThreadPool.QueueUserWorkItem(static store =>
    {
        try
        {
            store.Changed?.Invoke();
        }
        catch (Exception ex)
        {
            store.Log($"Changed handler failed: {ex.GetType().Name}");
        }
    }, this, preferLocal: false);

    // Calls

    private void SetAccess(CalendarAccess access)
    {
        lock (_sync) _access = access;
    }

    /// <summary>Awaits <paramref name="body"/>; any failure other than a <see cref="CalendarStoreException"/> becomes one.</summary>
    private static async Task<T> Guard<T>(string name, Func<Task<T>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not CalendarStoreException)
        {
            throw ex switch
            {
                Eds.EdsException { NotFound: true } => new CalendarStoreException(CalendarStoreError.EventNotFound,
                    $"{name}: {ex.Message}", ex),
                TimeoutException => new CalendarStoreException(CalendarStoreError.Failed, $"{name}: no answer.", ex),
                _ => new CalendarStoreException(CalendarStoreError.Failed, $"{name} failed: {ex.Message}", ex),
            };
        }
    }

    private static Task Guard(string name, Func<Task<bool>> body) => Guard<bool>(name, body);

    private static CalendarStoreException NoAccess() =>
        new(CalendarStoreError.NoAccess, "No calendar access.");

    private static CalendarStoreException NotFound() =>
        new(CalendarStoreError.EventNotFound, "The event no longer exists.");

    private static CalendarStoreException NotOwn() =>
        new(CalendarStoreError.NotOwnEvent, "Only events in EchoDiar's calendar can be changed.");

    /// <summary>To <paramref name="to"/>, else the log of failures.</summary>
    private void Log(string message, Action<string>? to = null)
    {
        try
        {
            (to ?? log)?.Invoke($"EchoDiar calendar: {message}");
        }
        catch (Exception)
        {
            // A logger failure must not break a calendar call.
        }
    }
}
