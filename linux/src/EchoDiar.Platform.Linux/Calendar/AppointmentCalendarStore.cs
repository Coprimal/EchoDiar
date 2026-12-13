using EchoDiar.Core.Calendar;

// Linux twin of windows/src/EchoDiar.Platform/Calendar/AppointmentCalendarStore.cs. Same public API; until 11.2 there
// is no calendar: access is denied, every list is empty, and changes fail with NoAccess, as without access on Windows.
namespace EchoDiar.Platform.Calendar;

public enum CalendarStoreError
{
    NoAccess,
    EventNotFound,
    NotOwnEvent,
    Failed,
}

public sealed class CalendarStoreException(CalendarStoreError kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public CalendarStoreError Kind { get; } = kind;
}

// LINUX-STUB: 11.2
public sealed class AppointmentCalendarStore : ICalendarStore
{
    private const string Unavailable = "Calendars are not available on Linux yet.";

    public AppointmentCalendarStore(Action<string>? log = null)
    {
    }

    public event Action? Changed { add { } remove { } }

    public CalendarAccess Access => CalendarAccess.Denied;

    public Task<bool> RequestAccessAsync() => Task.FromResult(false);

    public Task<IReadOnlyList<CalendarInfo>> CalendarsAsync() => Task.FromResult<IReadOnlyList<CalendarInfo>>([]);

    public Task<IReadOnlyList<CalendarEvent>> EventsAsync(DateTimeOffset from, DateTimeOffset to, string? ownCalendarId) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>>([]);

    public Task<string> SaveEventAsync(CalendarEventDraft draft, CalendarEvent? editing, CalendarSpan span, string? storedCalendarId) =>
        Task.FromException<string>(new CalendarStoreException(CalendarStoreError.NoAccess, Unavailable));

    public Task DeleteEventAsync(CalendarEvent @event, CalendarSpan span, string? storedCalendarId) =>
        Task.FromException(new CalendarStoreException(CalendarStoreError.NoAccess, Unavailable));

    public Task<(CalendarEventDraft Draft, bool IsRecurring)?> DraftAsync(CalendarEvent @event, string? storedCalendarId) =>
        Task.FromResult<(CalendarEventDraft Draft, bool IsRecurring)?>(null);
}
