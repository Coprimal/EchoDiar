using System.Diagnostics;
using System.Runtime.InteropServices;

// GStreamer 1.x through P/Invoke (libgstreamer, libgstapp, GLib) for the in-process ScreenCast capture of spike 1.5:
// `pipewiresrc ! … ! appsink`, read sample by sample. Only the calls the capture needs; the .deb depends on
// gstreamer1.0-pipewire and libgstreamer-plugins-base1.0-0 (spikes/decisions.md 1.5).
namespace EchoDiar.Platform.Interop;

internal static unsafe class GStreamer
{
    private const string Lib = "libgstreamer-1.0.so.0";
    private const string App = "libgstapp-1.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string Video = "libgstvideo-1.0.so.0";

    // GstState
    public const int StateNull = 1;
    public const int StatePlaying = 4;

    // GstStateChangeReturn
    public const int StateChangeFailure = 0;

    // GstMessageType
    private const int MessageEos = 1;
    private const int MessageError = 2;

    // GstMapFlags
    public const int MapRead = 1;

    private static readonly Lock InitGate = new();
    private static bool? _initialized;

    /// <summary>The GType of GstVideoCropMeta's API; 0 without libgstvideo. Set by the first <see cref="Crop"/>.</summary>
    private static nint? _cropApi;

    /// <summary>A mapped buffer (GstMapInfo; the padding covers its user_data and reserved pointers).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MapInfo
    {
        public nint Memory;
        public int Flags;
        public nint Data;
        public nuint Size;
        public nuint MaxSize;
        public fixed ulong Padding[8];
    }

    /// <summary>
    /// <c>gst_init</c> once per process. False when the GStreamer libraries can't be loaded (no GStreamer, or a build
    /// VM without it). Never throws.
    /// </summary>
    public static bool Initialize()
    {
        lock (InitGate)
        {
            if (_initialized is { } done) return done;
            try
            {
                gst_init(0, 0);
                _initialized = NativeLibrary.TryLoad(App, out _);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                _initialized = false;
            }
            return _initialized.Value;
        }
    }

    /// <summary>The element factory <paramref name="name"/> is installed (a plugin such as <c>pipewiresrc</c>).</summary>
    public static bool HasElement(string name)
    {
        var factory = gst_element_factory_find(name);
        if (factory == 0) return false;
        gst_object_unref(factory);
        return true;
    }

    /// <summary>The pipeline <paramref name="description"/> (<c>gst_parse_launch</c>); throws with GStreamer's message.</summary>
    public static nint ParseLaunch(string description)
    {
        var pipeline = gst_parse_launch(description, out var error);
        var message = TakeError(error);
        if (pipeline == 0) throw new InvalidOperationException($"GStreamer could not build the pipeline: {message}");
        return pipeline;
    }

    /// <summary>
    /// The first error message on <paramref name="bus"/> (taken off it), else "end of stream" when the stream ended
    /// (EOS), else null. Every other message is dropped, so nobody watching the bus never makes it grow.
    /// </summary>
    public static string? PopEnd(nint bus, out bool isError)
    {
        isError = false;
        nint message;
        while ((message = gst_bus_pop_filtered(bus, ~(MessageError | MessageEos))) != 0) gst_mini_object_unref(message);
        message = gst_bus_pop_filtered(bus, MessageError);
        if (message != 0)
        {
            isError = true;
            gst_message_parse_error(message, out var error, out var debug);
            var text = TakeError(error);
            if (debug != 0)
            {
                text += $" ({Marshal.PtrToStringUTF8(debug)})";
                g_free(debug);
            }
            gst_mini_object_unref(message);
            return text;
        }
        message = gst_bus_pop_filtered(bus, MessageEos);
        if (message == 0) return null;
        gst_mini_object_unref(message);
        return "end of stream";
    }

    /// <summary>Width and height of the first structure of <paramref name="caps"/>; null when missing.</summary>
    public static (int Width, int Height)? Size(nint caps)
    {
        if (caps == 0) return null;
        var structure = gst_caps_get_structure(caps, 0);
        if (structure == 0) return null;
        return gst_structure_get_int(structure, "width", out var width) != 0
            && gst_structure_get_int(structure, "height", out var height) != 0 && width > 0 && height > 0
            ? (width, height)
            : null;
    }

    /// <summary>The frame size negotiated on <paramref name="element"/>'s sink pad; null while nothing is negotiated.</summary>
    public static (int Width, int Height)? NegotiatedSize(nint element)
    {
        var pad = gst_element_get_static_pad(element, "sink");
        if (pad == 0) return null;
        try
        {
            var caps = gst_pad_get_current_caps(pad);
            if (caps == 0) return null;
            try
            {
                return Size(caps);
            }
            finally
            {
                gst_mini_object_unref(caps);
            }
        }
        finally
        {
            gst_object_unref(pad);
        }
    }

    /// <summary>
    /// The buffer's <c>GstVideoCropMeta</c> (pipewiresrc sets it from PipeWire's video crop: a window stream of Mutter is
    /// as large as the window's monitor, and the crop is the window), when it lies inside a <paramref name="width"/> x
    /// <paramref name="height"/> frame and is at least 2 x 2; null otherwise, or without libgstvideo.
    /// </summary>
    public static (int X, int Y, int Width, int Height)? Crop(nint buffer, int width, int height)
    {
        nint api;
        try
        {
            api = _cropApi ??= gst_video_crop_meta_api_get_type();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _cropApi = 0;
            return null;
        }
        if (api == 0) return null;
        var meta = gst_buffer_get_meta(buffer, api);
        if (meta == 0) return null;
        // GstVideoCropMeta { GstMeta meta (flags, info: 16 bytes on 64-bit); guint x, y, width, height; }
        Debug.Assert(nint.Size == 8, "The GstVideoCropMeta offsets are those of a 64-bit process.");
        var fields = (uint*)((byte*)meta + 16);
        var (x, y, w, h) = (fields[0], fields[1], fields[2], fields[3]);
        return w >= 2 && h >= 2 && x + (ulong)w <= (ulong)width && y + (ulong)h <= (ulong)height
            ? ((int)x, (int)y, (int)w, (int)h)
            : null;
    }

    /// <summary>The GError's message, freeing it; null for none.</summary>
    private static string? TakeError(nint error)
    {
        if (error == 0) return null;
        // GError { GQuark domain; gint code; gchar *message; }
        var text = Marshal.PtrToStringUTF8(*(nint*)((byte*)error + 8));
        g_error_free(error);
        return text;
    }

    [DllImport(Lib, ExactSpelling = true)]
    private static extern void gst_init(nint argc, nint argv);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_element_factory_find([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_parse_launch([MarshalAs(UnmanagedType.LPUTF8Str)] string description, out nint error);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern nint gst_bin_get_by_name(nint bin, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int gst_element_set_state(nint element, int state);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern nint gst_element_get_bus(nint element);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_element_get_static_pad(nint element, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_pad_get_current_caps(nint pad);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern void gst_object_unref(nint gstObject);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern void gst_mini_object_unref(nint miniObject);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_bus_pop_filtered(nint bus, int types);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern void gst_message_parse_error(nint message, out nint error, out nint debug);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern nint gst_sample_get_buffer(nint sample);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern nint gst_sample_get_caps(nint sample);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_caps_get_structure(nint caps, uint index);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern int gst_structure_get_int(nint structure, [MarshalAs(UnmanagedType.LPUTF8Str)] string field, out int value);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern int gst_buffer_map(nint buffer, out MapInfo info, int flags);

    [DllImport(Lib, ExactSpelling = true)]
    public static extern void gst_buffer_unmap(nint buffer, ref MapInfo info);

    [DllImport(Lib, ExactSpelling = true)]
    private static extern nint gst_buffer_get_meta(nint buffer, nint api);

    [DllImport(Video, ExactSpelling = true)]
    private static extern nint gst_video_crop_meta_api_get_type();

    [DllImport(App, ExactSpelling = true)]
    public static extern nint gst_app_sink_try_pull_sample(nint sink, ulong timeoutNs);

    [DllImport(App, ExactSpelling = true)]
    public static extern int gst_app_sink_is_eos(nint sink);

    [DllImport(GLib, ExactSpelling = true)]
    private static extern void g_error_free(nint error);

    [DllImport(GLib, ExactSpelling = true)]
    private static extern void g_free(nint memory);
}
