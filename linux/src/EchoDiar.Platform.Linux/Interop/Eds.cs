using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

// Evolution Data Server through P/Invoke (libecal-2.0, libedataserver-1.2, libical-glib), from the measured spike 1.8
// binding (spikes/8-calendar.md). The sonames differ per release (26.04: libecal-2.0.so.3, libedataserver-1.2.so.27;
// 22.04: .so.1, .so.26), so they are probed at run time and mapped to the logical names below; only functions present
// in EDS 3.44 and 3.56 are bound. Without them the calendar is unavailable, which is not an error.
namespace EchoDiar.Platform.Interop;

internal static unsafe class Eds
{
    private const string Ecal = "echodiar-libecal";
    private const string Server = "echodiar-libedataserver";
    private const string Ical = "echodiar-libical-glib";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";

    private static readonly string[] EcalNames = ["libecal-2.0.so.3", "libecal-2.0.so.2", "libecal-2.0.so.1"];
    private static readonly string[] ServerNames = ["libedataserver-1.2.so.27", "libedataserver-1.2.so.26"];
    private static readonly string[] IcalNames = ["libical-glib.so.3"];

    // ECalClientSourceType, ECalObjModType, ECalClientViewFlags
    public const int SourceTypeEvents = 0;
    public const int ModThis = 1 << 0;
    public const int ModThisAndFuture = 1 << 2;
    public const int ModAll = 0x07;
    public const int ViewFlagsNone = 0;

    // ECalClientError
    private const int ObjectNotFound = 1;

    public const string CalendarExtension = "Calendar";
    public const string MailIdentityExtension = "Mail Identity";
    public const string CollectionExtension = "Collection";

    private static readonly Lock LoadGate = new();
    private static bool? _loaded;
    private static nint _ecal, _server, _ical;

    /// <summary>One occurrence as <c>e_cal_client_generate_instances_sync</c> reported it, copied out in its callback.</summary>
    /// <param name="Text">The occurrence's VEVENT text (untrusted).</param>
    /// <param name="Rid">The rid EDS keys the occurrence by (its RECURRENCE-ID as text); null for a one-off.</param>
    /// <param name="RidFromStart">The component had no RECURRENCE-ID: the rid is the instance start as text.</param>
    /// <param name="StartText">The instance start as libical writes it, for logs.</param>
    /// <param name="StartTzid">The instance start's zone id, for logs; null for a floating time or a date.</param>
    /// <param name="Uid">The component's UID; null when it has none.</param>
    public sealed record Instance(
        string Text, DateTimeOffset? Start, DateTimeOffset? End, string? Rid, bool RidFromStart, string StartText,
        string? StartTzid, string? Uid);

    /// <summary>A failed EDS call: the GError's domain and code; in DEBUG builds also its text. The message goes to app.log,
    /// which users attach to public issues, and a backend's text can name a server or an account.</summary>
    public sealed class EdsException(string message, bool notFound) : Exception(message)
    {
        /// <summary>The object (or the occurrence) is not in the calendar.</summary>
        public bool NotFound { get; } = notFound;
    }

    /// <summary>
    /// Loads the three libraries once per process. False, with the reason in <paramref name="missing"/>, when one is not
    /// installed or lacks a function this binding calls. Never throws.
    /// </summary>
    public static bool TryLoad(out string missing)
    {
        lock (LoadGate)
        {
            missing = "";
            if (_loaded is { } done)
            {
                if (!done) missing = "Evolution Data Server libraries not available";
                return done;
            }
            _loaded = false;
            try
            {
                if (!Open(EcalNames, out _ecal) || !Open(ServerNames, out _server) || !Open(IcalNames, out _ical))
                {
                    missing = "Evolution Data Server libraries not found (libecal-2.0, libedataserver-1.2, libical-glib)";
                    return false;
                }
                if (MissingExport() is { } name)
                {
                    missing = $"Evolution Data Server library without {name}";
                    return false;
                }
                NativeLibrary.SetDllImportResolver(typeof(Eds).Assembly, Resolve);
                _loaded = true;
                return true;
            }
            catch (Exception e)
            {
                missing = $"Evolution Data Server libraries could not be loaded: {e.Message}";
                return false;
            }
        }
    }

    private static bool Open(string[] names, out nint handle)
    {
        foreach (var name in names)
        {
            if (NativeLibrary.TryLoad(name, out handle)) return true;
        }
        handle = 0;
        return false;
    }

    /// <summary>The first function of this file's DllImports that its library does not export; null when all are there.</summary>
    private static string? MissingExport()
    {
        foreach (var method in typeof(Eds).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var library = method.GetCustomAttribute<DllImportAttribute>()?.Value switch
            {
                Ecal => _ecal,
                Server => _server,
                Ical => _ical,
                _ => 0,
            };
            if (library != 0 && !NativeLibrary.TryGetExport(library, method.Name, out _)) return method.Name;
        }
        return null;
    }

    /// <summary>The probed handles for this file's logical names; every other library loads as before.</summary>
    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path) => name switch
    {
        Ecal => _ecal,
        Server => _server,
        Ical => _ical,
        _ => 0,
    };

    // Helpers

    /// <summary>A transfer-full string, freed; "" for null.</summary>
    public static string Own(nint text)
    {
        if (text == 0) return "";
        try
        {
            return Marshal.PtrToStringUTF8(text) ?? "";
        }
        finally
        {
            g_free(text);
        }
    }

    public static string? Borrowed(nint text) => text == 0 ? null : Marshal.PtrToStringUTF8(text);

    /// <summary>Throws the GError (freeing it) when the call failed or set one.</summary>
    public static void Check(bool ok, nint error, string what)
    {
        if (ok && error == 0) return;
        throw Take(error, what);
    }

    /// <summary>The GError as an <see cref="EdsException"/>, freeing it.</summary>
    public static EdsException Take(nint error, string what)
    {
        if (error == 0) return new EdsException($"{what} failed (no GError)", false);
        // GError { GQuark domain; gint code; gchar *message; }
        var domain = *(uint*)error;
        var code = *(int*)((byte*)error + 4);
#if DEBUG
        var message = Marshal.PtrToStringUTF8(*(nint*)((byte*)error + 8));
#endif
        var domainName = Borrowed(g_quark_to_string(domain));
        g_error_free(error);
        var notFound = domain == e_cal_client_error_quark() && code == ObjectNotFound;
#if DEBUG
        return new EdsException($"{what} failed: {domainName} {code}: {message}", notFound);
#else
        return new EdsException($"{what} failed: {domainName} {code}", notFound);
#endif
    }

    /// <summary>Calls <paramref name="each"/> with every enabled source that has <paramref name="extension"/>, then
    /// releases the list.</summary>
    public static void EnabledSources(nint registry, string extension, Action<nint> each)
    {
        var list = e_source_registry_list_enabled(registry, extension);
        try
        {
            // GList { gpointer data; GList *next; GList *prev; }
            for (var node = list; node != 0; node = *(nint*)((byte*)node + sizeof(nint))) each(*(nint*)node);
        }
        finally
        {
            for (var node = list; node != 0; node = *(nint*)((byte*)node + sizeof(nint))) g_object_unref(*(nint*)node);
            g_list_free(list);
        }
    }

    /// <summary>
    /// Copies one instance out of a <c>generate_instances</c> callback (its pointers die with it). The rid is the
    /// component's RECURRENCE-ID as EDS writes it (<c>e_cal_util_component_get_recurid_as_string</c>); a recurring
    /// component without one gets its instance start; a one-off has none.
    /// </summary>
    /// <summary>
    /// The UID of an instance's component (borrowed, copied), without serializing it. A UID longer than
    /// <see cref="MaxUidBytes"/> (untrusted text) is not decoded: they all read as one key, at a cost that does not
    /// grow with their length.
    /// </summary>
    public static unsafe string? UidOf(nint component)
    {
        var uid = (byte*)i_cal_component_get_uid(component);
        if (uid == null) return null;
        var length = 0;
        while (uid[length] != 0)
            if (++length > MaxUidBytes) return "\0oversized-uid";
        return Encoding.UTF8.GetString(uid, length);
    }

    private const int MaxUidBytes = 1024;

    public static Instance ReadInstance(nint component, nint start, nint end, TimeZoneInfo zone)
    {
        var text = Own(i_cal_component_as_ical_string(component));
        var rid = e_cal_util_component_get_recurid_as_string(component) is var recurId and not 0 ? Own(recurId) : null;
        var startText = Own(i_cal_time_as_ical_string(start));
        var fromStart = false;
        if (rid is null && e_cal_util_component_has_recurrences(component) != 0)
        {
            rid = startText;
            fromStart = true;
        }
        return new Instance(text, Instant(start, zone), Instant(end, zone), rid, fromStart, startText,
            Borrowed(i_cal_time_get_tzid(start)), Borrowed(i_cal_component_get_uid(component)));
    }

    /// <summary>
    /// The instant of an ICalTime: a time in a zone (or UTC) through libical's own conversion; a date or a floating
    /// time as wall time in <paramref name="zone"/>. Null when unreadable.
    /// </summary>
    public static DateTimeOffset? Instant(nint time, TimeZoneInfo zone)
    {
        if (time == 0) return null;
        if (i_cal_time_is_date(time) != 0 || (i_cal_time_is_utc(time) == 0 && i_cal_time_get_tzid(time) == 0))
        {
            var text = Own(i_cal_time_as_ical_string(time));
            string[] formats = ["yyyyMMdd", "yyyyMMdd'T'HHmmss"];
            if (!DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall))
                return null;
            return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
        }
        var utc = i_cal_time_convert_to_zone(time, i_cal_timezone_get_utc_timezone());
        if (utc == 0) return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(i_cal_time_as_timet(utc));
        }
        finally
        {
            g_object_unref(utc);
        }
    }

    // GLib / GObject

    [DllImport(GLib, ExactSpelling = true)]
    public static extern nint g_main_context_new();

    [DllImport(GLib, ExactSpelling = true)]
    public static extern void g_main_context_push_thread_default(nint context);

    [DllImport(GLib, ExactSpelling = true)]
    public static extern void g_main_context_invoke(nint context, delegate* unmanaged[Cdecl]<nint, int> function, nint data);

    [DllImport(GLib, ExactSpelling = true)]
    public static extern nint g_main_loop_new(nint context, int isRunning);

    [DllImport(GLib, ExactSpelling = true)]
    public static extern void g_main_loop_run(nint loop);

    [DllImport(GLib, ExactSpelling = true)]
    public static extern void g_free(nint memory);

    [DllImport(GLib, ExactSpelling = true)]
    private static extern void g_error_free(nint error);

    [DllImport(GLib, ExactSpelling = true)]
    private static extern nint g_quark_to_string(uint quark);

    [DllImport(GLib, ExactSpelling = true)]
    private static extern void g_list_free(nint list);

    [DllImport(GObject, ExactSpelling = true)]
    public static extern void g_object_unref(nint instance);

    [DllImport(GObject, ExactSpelling = true)]
    public static extern ulong g_signal_connect_data(
        nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, nint handler, nint data, nint destroy, int flags);

    // libedataserver

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_registry_new_sync(nint cancellable, out nint error);

    [DllImport(Server, ExactSpelling = true)]
    private static extern nint e_source_registry_list_enabled(nint registry, [MarshalAs(UnmanagedType.LPUTF8Str)] string extension);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_registry_ref_source(nint registry, [MarshalAs(UnmanagedType.LPUTF8Str)] string uid);

    [DllImport(Server, ExactSpelling = true)]
    public static extern int e_source_registry_commit_source_sync(nint registry, nint source, nint cancellable, out nint error);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_new_with_uid([MarshalAs(UnmanagedType.LPUTF8Str)] string uid, nint mainContext, out nint error);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_get_uid(nint source);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_dup_display_name(nint source);

    [DllImport(Server, ExactSpelling = true)]
    public static extern void e_source_set_display_name(nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_dup_parent(nint source);

    [DllImport(Server, ExactSpelling = true)]
    public static extern void e_source_set_parent(nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string parent);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_get_extension(nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string extension);

    [DllImport(Server, ExactSpelling = true)]
    public static extern void e_source_backend_set_backend_name(nint extension, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_mail_identity_dup_address(nint extension);

    [DllImport(Server, ExactSpelling = true)]
    public static extern nint e_source_collection_dup_identity(nint extension);

    // libecal

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern nint e_cal_client_connect_sync(nint source, int sourceType, uint waitForConnectedSeconds, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_create_object_sync(nint client, nint component, int opflags, out nint outUid, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_modify_object_sync(nint client, nint component, int mod, int opflags, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_remove_object_sync(
        nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string uid, [MarshalAs(UnmanagedType.LPUTF8Str)] string? rid, int mod,
        int opflags, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_get_object_sync(
        nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string uid, [MarshalAs(UnmanagedType.LPUTF8Str)] string? rid,
        out nint component, nint cancellable, out nint error);

    /// <summary>The callback is ECalRecurInstanceCb (ICalComponent*, ICalTime* start, ICalTime* end, user data,
    /// GCancellable*, GError**) returning gboolean (keep going).</summary>
    [DllImport(Ecal, ExactSpelling = true)]
    public static extern void e_cal_client_generate_instances_sync(
        nint client, long start, long end, nint cancellable, delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, int> callback,
        nint data);

    /// <summary>The occurrences of one series (<paramref name="component"/>, its master) in the range, with its changed
    /// occurrences read through <c>get_objects_for_uid</c>; same callback as <see cref="e_cal_client_generate_instances_sync"/>.</summary>
    [DllImport(Ecal, ExactSpelling = true)]
    public static extern void e_cal_client_generate_instances_for_object_sync(
        nint client, nint component, long start, long end, nint cancellable,
        delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, int> callback, nint data);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_get_view_sync(nint client, [MarshalAs(UnmanagedType.LPUTF8Str)] string sexp, out nint view, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern void e_cal_client_view_set_flags(nint view, int flags, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern void e_cal_client_view_start(nint view, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern void e_cal_client_view_stop(nint view, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_client_add_timezone_sync(nint client, nint zone, nint cancellable, out nint error);

    [DllImport(Ecal, ExactSpelling = true)]
    private static extern uint e_cal_client_error_quark();

    [DllImport(Ecal, ExactSpelling = true)]
    private static extern nint e_cal_util_component_get_recurid_as_string(nint component);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern int e_cal_util_component_has_recurrences(nint component);

    [DllImport(Ecal, ExactSpelling = true)]
    public static extern uint e_cal_util_component_remove_property_by_kind(nint component, int kind, int all);

    // libical-glib

    [DllImport(Ical, ExactSpelling = true)]
    public static extern nint i_cal_component_new_from_string([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Ical, ExactSpelling = true)]
    public static extern nint i_cal_component_as_ical_string(nint component);

    [DllImport(Ical, ExactSpelling = true)]
    public static extern int i_cal_property_kind_from_string([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern nint i_cal_component_get_uid(nint component);

    [DllImport(Ical, ExactSpelling = true)]
    public static extern void i_cal_component_set_uid(nint component, [MarshalAs(UnmanagedType.LPUTF8Str)] string uid);

    /// <summary>A builtin zone by location ("Europe/Paris"); owned by libical (never unref'd).</summary>
    [DllImport(Ical, ExactSpelling = true)]
    public static extern nint i_cal_timezone_get_builtin_timezone([MarshalAs(UnmanagedType.LPUTF8Str)] string location);

    [DllImport(Ical, ExactSpelling = true)]
    public static extern nint i_cal_timezone_get_tzid(nint zone);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern nint i_cal_timezone_get_utc_timezone();

    [DllImport(Ical, ExactSpelling = true)]
    private static extern nint i_cal_time_as_ical_string(nint time);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern int i_cal_time_is_date(nint time);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern int i_cal_time_is_utc(nint time);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern nint i_cal_time_get_tzid(nint time);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern nint i_cal_time_convert_to_zone(nint time, nint zone);

    [DllImport(Ical, ExactSpelling = true)]
    private static extern long i_cal_time_as_timet(nint time);
}
