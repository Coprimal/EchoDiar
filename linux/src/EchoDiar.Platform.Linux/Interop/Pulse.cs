using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using EchoDiar.Linux.Core.Audio;

// libpulse through pipewire-pulse (spikes/decisions.md 1.2), from the measured spike 2 binding: a threaded mainloop,
// every call under its lock. Callbacks run on the mainloop thread with the lock held: they never wait, and nothing
// escapes them (an exception out of an [UnmanagedCallersOnly] method ends the process).
namespace EchoDiar.Platform.Interop;

// The structs mirror libpulse's: the server fills their fields.
#pragma warning disable CS0649

[StructLayout(LayoutKind.Sequential)]
internal struct PaSampleSpec
{
    public int Format;
    public uint Rate;
    public byte Channels;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaChannelMap
{
    public byte Channels;
    public fixed int Map[32];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaCVolume
{
    public byte Channels;
    public fixed uint Values[32];
}

[StructLayout(LayoutKind.Sequential)]
internal struct PaBufferAttr
{
    public uint MaxLength, TLength, PreBuf, MinReq, FragSize;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaSinkInputInfo
{
    public uint Index;
    public byte* Name;
    public uint OwnerModule, Client, Sink;
    public PaSampleSpec Spec;
    public PaChannelMap Map;
    public PaCVolume Volume;
    public ulong BufferUsec, SinkUsec;
    public byte* ResampleMethod, Driver;
    public int Mute;
    public IntPtr Proplist;
    public int Corked;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaSourceOutputInfo
{
    public uint Index;
    public byte* Name;
    public uint OwnerModule, Client, Source;
    public PaSampleSpec Spec;
    public PaChannelMap Map;
    public ulong BufferUsec, SourceUsec;
    public byte* ResampleMethod, Driver;
    public IntPtr Proplist;
    public int Corked;
}

/// <summary>The first fields of <c>pa_source_info</c>, up to <c>monitor_of_sink</c>; only read through a pointer the server gives.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaSourceInfoHead
{
    public byte* Name;
    public uint Index;
    public byte* Description;
    public PaSampleSpec Spec;
    public PaChannelMap Map;
    public uint OwnerModule;
    public PaCVolume Volume;
    public int Mute;
    public uint MonitorOfSink;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaClientInfo
{
    public uint Index;
    public byte* Name;
    public uint OwnerModule;
    public byte* Driver;
    public IntPtr Proplist;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaServerInfo
{
    public byte* UserName, HostName, ServerVersion, ServerName;
    public PaSampleSpec Spec;
    public byte* DefaultSinkName, DefaultSourceName;
}

/// <summary>The first fields of <c>pa_sink_info</c> and <c>pa_source_info</c>, which both start this way; only read
/// through a pointer the server gives.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PaDeviceInfoHead
{
    public byte* Name;
    public uint Index;
    public byte* Description;
}

#pragma warning restore CS0649

internal static unsafe partial class Pa
{
    private const string L = "libpulse.so.0";

    public const int SampleFloat32Le = 5; // PA_SAMPLE_FLOAT32LE
    public const int ContextNoAutospawn = 1; // PA_CONTEXT_NOAUTOSPAWN
    public const int ContextReady = 4, ContextFailed = 5, ContextTerminated = 6;
    public const int StreamCreating = 1, StreamReady = 2, StreamFailed = 3, StreamTerminated = 4;
    public const int StreamDontMove = 0x0200, StreamAdjustLatency = 0x2000;
    public const int OperationRunning = 0;
    public const int SubscriptionMaskSink = 0x0001, SubscriptionMaskSource = 0x0002;
    public const int SubscriptionMaskSinkInput = 0x0004, SubscriptionMaskSourceOutput = 0x0008;
    public const int SubscriptionMaskServer = 0x0080;
    public const int EventFacilityMask = 0x000F;
    public const int FacilitySink = 0, FacilitySource = 1, FacilitySinkInput = 2, FacilitySourceOutput = 3, FacilityServer = 7;
    public const uint InvalidIndex = uint.MaxValue;

    [LibraryImport(L)] public static partial IntPtr pa_threaded_mainloop_new();
    [LibraryImport(L)] public static partial int pa_threaded_mainloop_start(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_stop(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_free(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_lock(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_unlock(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_wait(IntPtr m);
    [LibraryImport(L)] public static partial void pa_threaded_mainloop_signal(IntPtr m, int waitForAccept);
    [LibraryImport(L)] public static partial int pa_threaded_mainloop_in_thread(IntPtr m);
    [LibraryImport(L)] public static partial IntPtr pa_threaded_mainloop_get_api(IntPtr m);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr pa_context_new(IntPtr api, string name);
    [LibraryImport(L)] public static partial int pa_context_connect(IntPtr c, IntPtr server, int flags, IntPtr api);
    [LibraryImport(L)] public static partial void pa_context_disconnect(IntPtr c);
    [LibraryImport(L)] public static partial void pa_context_unref(IntPtr c);
    [LibraryImport(L)] public static partial int pa_context_get_state(IntPtr c);
    [LibraryImport(L)] public static partial int pa_context_errno(IntPtr c);
    [LibraryImport(L)] public static partial void pa_context_set_state_callback(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_server_info(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaServerInfo*, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_sink_input_info_list(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaSinkInputInfo*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_source_output_info_list(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaSourceOutputInfo*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_client_info_list(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaClientInfo*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_source_info_list(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaSourceInfoHead*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_get_sink_info_list(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, PaDeviceInfoHead*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr pa_context_get_sink_info_by_name(IntPtr c, string name, delegate* unmanaged[Cdecl]<IntPtr, PaDeviceInfoHead*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr pa_context_get_source_info_by_name(IntPtr c, string name, delegate* unmanaged[Cdecl]<IntPtr, PaDeviceInfoHead*, int, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial void pa_context_set_subscribe_callback(IntPtr c, delegate* unmanaged[Cdecl]<IntPtr, int, uint, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial IntPtr pa_context_subscribe(IntPtr c, int mask, IntPtr cb, IntPtr ud);

    [LibraryImport(L)] public static partial int pa_operation_get_state(IntPtr op);
    [LibraryImport(L)] public static partial void pa_operation_unref(IntPtr op);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial byte* pa_proplist_gets(IntPtr p, string key);
    [LibraryImport(L)] public static partial byte* pa_strerror(int error);

    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial IntPtr pa_stream_new(IntPtr c, string name, PaSampleSpec* ss, IntPtr map);
    [LibraryImport(L)] public static partial int pa_stream_set_monitor_stream(IntPtr s, uint sinkInputIdx);
    [LibraryImport(L, StringMarshalling = StringMarshalling.Utf8)] public static partial int pa_stream_connect_record(IntPtr s, string? dev, PaBufferAttr* attr, int flags);
    [LibraryImport(L)] public static partial int pa_stream_get_state(IntPtr s);
    [LibraryImport(L)] public static partial void pa_stream_set_state_callback(IntPtr s, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial void pa_stream_set_read_callback(IntPtr s, delegate* unmanaged[Cdecl]<IntPtr, nuint, IntPtr, void> cb, IntPtr ud);
    [LibraryImport(L)] public static partial int pa_stream_peek(IntPtr s, void** data, nuint* nbytes);
    [LibraryImport(L)] public static partial int pa_stream_drop(IntPtr s);
    [LibraryImport(L)] public static partial int pa_stream_disconnect(IntPtr s);
    [LibraryImport(L)] public static partial void pa_stream_unref(IntPtr s);

    public static string? Str(byte* p) => p == null ? null : Marshal.PtrToStringUTF8((IntPtr)p);

    /// <summary>The listed keys of a proplist that it holds.</summary>
    public static Dictionary<string, string> Props(IntPtr proplist, IReadOnlyList<string> keys)
    {
        var props = new Dictionary<string, string>();
        if (proplist == IntPtr.Zero) return props;
        foreach (var key in keys)
        {
            if (Str(pa_proplist_gets(proplist, key)) is { } value) props[key] = value;
        }
        return props;
    }

    /// <summary>
    /// Ends the process with <paramref name="error"/> on a thread-pool thread, as an unhandled error of the Windows capture
    /// thread does: for an error with nowhere else to go, which a callback must not throw.
    /// </summary>
    public static void Crash(Exception error) => ThreadPool.QueueUserWorkItem(_ => ExceptionDispatchInfo.Throw(error));
}

/// <summary>A sink input (a playing stream): its sink, its client, its own PID properties and whether it is paused.</summary>
internal sealed record PulseSinkInput(uint Index, uint Sink, uint Client, Dictionary<string, string> Props, bool Corked);

/// <summary>A source output (a recording stream): its source, its client, its own PID properties and whether it is paused.</summary>
internal sealed record PulseSourceOutput(uint Index, uint Source, uint Client, Dictionary<string, string> Props, bool Corked);

/// <summary>
/// One libpulse connection on its own threaded mainloop. The constructor connects or throws an <see cref="IOException"/>
/// (no libpulse, no server). Queries block the calling thread: never call them, or <see cref="Dispose"/>, on the mainloop
/// thread (from a callback).
/// </summary>
internal sealed unsafe class PulseContext : IDisposable
{
    public const string NoServer = "No audio server (PipeWire or PulseAudio) is available";

    /// <summary>The PID keys <see cref="AudioStreamSelection.ResolvePid"/> reads.</summary>
    private static readonly string[] PidKeys =
        ["application.process.id", "pipewire.sec.pid", "pipewire.access", "pipewire.access.portal.app_id"];

    private readonly GCHandle _self;
    private bool _ready;
    private bool _closing;
    private bool _started;
    private bool _disposed;
    private Action<int, uint>? _onEvent;

    public PulseContext()
    {
        _self = GCHandle.Alloc(this);
        try
        {
            Loop = Pa.pa_threaded_mainloop_new();
            if (Loop == IntPtr.Zero) throw new IOException($"{NoServer}: no mainloop.");
            Ctx = Pa.pa_context_new(Pa.pa_threaded_mainloop_get_api(Loop), "EchoDiar");
            if (Ctx == IntPtr.Zero) throw new IOException($"{NoServer}: no context.");
            Pa.pa_context_set_state_callback(Ctx, &OnState, GCHandle.ToIntPtr(_self));
            Pa.pa_threaded_mainloop_lock(Loop);
            try
            {
                if (Pa.pa_context_connect(Ctx, IntPtr.Zero, Pa.ContextNoAutospawn, IntPtr.Zero) < 0)
                    throw new IOException($"{NoServer}: {ErrorText()}.");
                if (Pa.pa_threaded_mainloop_start(Loop) < 0) throw new IOException($"{NoServer}: the mainloop did not start.");
                _started = true;
                int state;
                while ((state = Pa.pa_context_get_state(Ctx)) is not (Pa.ContextReady or Pa.ContextFailed or Pa.ContextTerminated))
                    Pa.pa_threaded_mainloop_wait(Loop);
                if (state != Pa.ContextReady) throw new IOException($"{NoServer}: {ErrorText()}.");
                _ready = true;
            }
            finally
            {
                Pa.pa_threaded_mainloop_unlock(Loop);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Dispose();
            throw new IOException($"{NoServer}: libpulse is not installed.", e);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IntPtr Loop { get; }

    public IntPtr Ctx { get; }

    /// <summary>The connection to the server was lost. Raised once, on the mainloop thread with its lock held.</summary>
    public event Action? Failed;

    /// <summary>The text of the context's last error.</summary>
    public string ErrorText() => Ctx == IntPtr.Zero ? "unknown error" : Pa.Str(Pa.pa_strerror(Pa.pa_context_errno(Ctx))) ?? "unknown error";

    public void Lock() => Pa.pa_threaded_mainloop_lock(Loop);

    public void Unlock() => Pa.pa_threaded_mainloop_unlock(Loop);

    public void Wait() => Pa.pa_threaded_mainloop_wait(Loop);

    public void Signal() => Pa.pa_threaded_mainloop_signal(Loop, 0);

    /// <summary>Locking or stopping the mainloop from its own thread aborts the process: a managed error instead.</summary>
    public void ThrowIfOnLoopThread()
    {
        if (_started && !_disposed && Pa.pa_threaded_mainloop_in_thread(Loop) != 0)
            throw new InvalidOperationException("An audio capture cannot be stopped from its own callback.");
    }

    /// <summary>The default sink and source names (null when none).</summary>
    public (string? Sink, string? Source) Defaults()
    {
        var query = new Query<(string?, string?)>(this);
        Run(query, ud => Pa.pa_context_get_server_info(Ctx, &OnServer, ud));
        return query.Result;
    }

    /// <summary>The sink inputs, with their own PID properties.</summary>
    public List<PulseSinkInput> SinkInputs()
    {
        var query = new Query<List<PulseSinkInput>>(this) { Result = new() };
        Run(query, ud => Pa.pa_context_get_sink_input_info_list(Ctx, &OnSinkInput, ud));
        return query.Result;
    }

    /// <summary>The source outputs, with their own PID properties.</summary>
    public List<PulseSourceOutput> SourceOutputs()
    {
        var query = new Query<List<PulseSourceOutput>>(this) { Result = new() };
        Run(query, ud => Pa.pa_context_get_source_output_info_list(Ctx, &OnSourceOutput, ud));
        return query.Result;
    }

    /// <summary>Every client's PID properties by client index.</summary>
    public Dictionary<uint, Dictionary<string, string>> Clients()
    {
        var query = new Query<Dictionary<uint, Dictionary<string, string>>>(this) { Result = new() };
        Run(query, ud => Pa.pa_context_get_client_info_list(Ctx, &OnClientList, ud));
        return query.Result;
    }

    /// <summary>The sources (microphones and sinks' monitors), with their mute state.</summary>
    public List<AudioSource> Sources()
    {
        var query = new Query<List<AudioSource>>(this) { Result = new() };
        Run(query, ud => Pa.pa_context_get_source_info_list(Ctx, &OnSource, ud));
        return query.Result;
    }

    /// <summary>The sinks' names by index.</summary>
    public Dictionary<uint, string> SinkNames()
    {
        var query = new Query<Dictionary<uint, string>>(this) { Result = new() };
        Run(query, ud => Pa.pa_context_get_sink_info_list(Ctx, &OnSink, ud));
        return query.Result;
    }

    /// <summary>The description (display name) of a sink, or null when there is no such sink.</summary>
    public string? SinkDescription(string name)
    {
        var query = new Query<string?>(this);
        Run(query, ud => Pa.pa_context_get_sink_info_by_name(Ctx, name, &OnDescription, ud));
        return query.Result;
    }

    /// <summary>The description (display name) of a source, or null when there is no such source.</summary>
    public string? SourceDescription(string name)
    {
        var query = new Query<string?>(this);
        Run(query, ud => Pa.pa_context_get_source_info_by_name(Ctx, name, &OnDescription, ud));
        return query.Result;
    }

    /// <summary>Subscribes to <paramref name="mask"/>; <paramref name="onEvent"/> (event type, index) runs on the
    /// mainloop thread with its lock held, so it must only take note and return.</summary>
    public void Subscribe(int mask, Action<int, uint> onEvent)
    {
        _onEvent = onEvent;
        Lock();
        try
        {
            Pa.pa_context_set_subscribe_callback(Ctx, &OnSubscribe, GCHandle.ToIntPtr(_self));
            var op = Pa.pa_context_subscribe(Ctx, mask, IntPtr.Zero, IntPtr.Zero);
            if (op == IntPtr.Zero) throw new IOException($"Could not follow the audio streams: {ErrorText()}.");
            Pa.pa_operation_unref(op);
        }
        finally
        {
            Unlock();
        }
    }

    /// <summary>Disconnects and stops the mainloop thread (joined). Close the streams first. Not on the mainloop thread.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        ThrowIfOnLoopThread();
        _disposed = true;
        if (Ctx != IntPtr.Zero)
        {
            if (_started) Lock();
            _closing = true;
            Pa.pa_context_set_state_callback(Ctx, null, IntPtr.Zero);
            Pa.pa_context_set_subscribe_callback(Ctx, null, IntPtr.Zero);
            Pa.pa_context_disconnect(Ctx);
            if (_started) Unlock();
        }
        if (_started) Pa.pa_threaded_mainloop_stop(Loop);
        if (Ctx != IntPtr.Zero) Pa.pa_context_unref(Ctx);
        if (Loop != IntPtr.Zero) Pa.pa_threaded_mainloop_free(Loop);
        _self.Free();
    }

    private static PulseContext Of(IntPtr ud) => (PulseContext)GCHandle.FromIntPtr(ud).Target!;

    /// <summary>Starts an operation and waits for it under the lock (the wait releases it while the mainloop works).</summary>
    private void Run(QueryBase query, Func<IntPtr, IntPtr> start)
    {
        var handle = GCHandle.Alloc(query);
        try
        {
            Lock();
            try
            {
                var op = start(GCHandle.ToIntPtr(handle));
                if (op == IntPtr.Zero) throw new IOException($"The audio server did not answer: {ErrorText()}.");
                try
                {
                    while (Pa.pa_operation_get_state(op) == Pa.OperationRunning) Wait();
                }
                finally
                {
                    Pa.pa_operation_unref(op);
                }
            }
            finally
            {
                Unlock();
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private abstract class QueryBase(PulseContext owner)
    {
        public PulseContext Owner { get; } = owner;
    }

    private sealed class Query<T>(PulseContext owner) : QueryBase(owner)
    {
        public T Result = default!;
    }

    private static Query<T> QueryOf<T>(IntPtr ud) => (Query<T>)GCHandle.FromIntPtr(ud).Target!;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnState(IntPtr c, IntPtr ud)
    {
        try
        {
            var me = Of(ud);
            var state = Pa.pa_context_get_state(c);
            if (me._ready && !me._closing && state is Pa.ContextFailed or Pa.ContextTerminated)
            {
                me._ready = false;
                me.Failed?.Invoke();
            }
            me.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnServer(IntPtr c, PaServerInfo* info, IntPtr ud)
    {
        try
        {
            var query = QueryOf<(string?, string?)>(ud);
            if (info != null) query.Result = (Pa.Str(info->DefaultSinkName), Pa.Str(info->DefaultSourceName));
            query.Owner.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSinkInput(IntPtr c, PaSinkInputInfo* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<List<PulseSinkInput>>(ud);
            if (eol == 0 && info != null)
                query.Result.Add(new(info->Index, info->Sink, info->Client, Pa.Props(info->Proplist, PidKeys), info->Corked != 0));
            else
                query.Owner.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSourceOutput(IntPtr c, PaSourceOutputInfo* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<List<PulseSourceOutput>>(ud);
            if (eol == 0 && info != null)
                query.Result.Add(new(info->Index, info->Source, info->Client, Pa.Props(info->Proplist, PidKeys), info->Corked != 0));
            else
                query.Owner.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnClientList(IntPtr c, PaClientInfo* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<Dictionary<uint, Dictionary<string, string>>>(ud);
            if (eol == 0 && info != null) query.Result[info->Index] = Pa.Props(info->Proplist, PidKeys);
            else query.Owner.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSource(IntPtr c, PaSourceInfoHead* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<List<AudioSource>>(ud);
            if (eol == 0 && info != null)
            {
                if (Pa.Str(info->Name) is not { } name) return;
                // No channel volume (unknown) is not silent.
                var loudest = info->Volume.Channels == 0 ? AudioRoutes.VolumeNorm : 0;
                for (var i = 0; i < Math.Min((int)info->Volume.Channels, 32); i++) loudest = Math.Max(loudest, info->Volume.Values[i]);
                query.Result.Add(new AudioSource(
                    name, info->Index, Pa.Str(info->Description) ?? name, AudioRoutes.IsSilent(info->Mute != 0, loudest),
                    IsMonitor: info->MonitorOfSink != Pa.InvalidIndex));
            }
            else
            {
                query.Owner.Signal();
            }
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSink(IntPtr c, PaDeviceInfoHead* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<Dictionary<uint, string>>(ud);
            if (eol == 0 && info != null)
            {
                if (Pa.Str(info->Name) is { } name) query.Result[info->Index] = name;
            }
            else
            {
                query.Owner.Signal();
            }
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDescription(IntPtr c, PaDeviceInfoHead* info, int eol, IntPtr ud)
    {
        try
        {
            var query = QueryOf<string?>(ud);
            if (eol == 0 && info != null) query.Result = Pa.Str(info->Description) ?? Pa.Str(info->Name);
            else query.Owner.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSubscribe(IntPtr c, int type, uint index, IntPtr ud)
    {
        try
        {
            Of(ud)._onEvent?.Invoke(type, index);
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }
}

/// <summary>
/// One record stream at 48 kHz Float32 stereo (as Windows asks process loopback for), downmixed to mono and placed on a
/// <see cref="CaptureClock"/>: a source (a mic), a sink's monitor, or one sink input of it. The constructor waits until
/// the stream is ready or throws an <see cref="IOException"/>, except for one sink input: that stream gets ready (or
/// fails, which runs <c>onEnded</c>) later. Blocks go to <c>onBlock</c> (mono samples, valid only during the call, and
/// their first timeline frame) on the mainloop thread; once the stream fails, or <c>onBlock</c> throws, <c>onEnded</c>
/// runs there once and no more blocks come.
/// </summary>
internal sealed unsafe class PulseRecordStream : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    private const int FrameBytes = Channels * sizeof(float);
    private const uint FragmentBytes = SampleRate / 50 * FrameBytes; // 20 ms

    private readonly PulseContext _context;
    private readonly CaptureClock _clock;
    private readonly Action<ReadOnlySpan<float>, long> _onBlock;
    private readonly Action<Exception> _onEnded;
    private readonly GCHandle _self;
    private IntPtr _stream;
    private float[] _mono = new float[SampleRate / 10];
    private bool _ready;
    /// <summary>The constructor waits until the stream is ready (all but the monitor of one sink input).</summary>
    private bool _waitsReady;
    private bool _ended;

    /// <param name="device">A source name, or a sink's monitor (<c>&lt;sink&gt;.monitor</c>).</param>
    /// <param name="monitorSinkInput">Records only this sink input of the monitored sink (<c>pa_stream_set_monitor_stream</c>).</param>
    public PulseRecordStream(
        PulseContext context, string name, string device, uint? monitorSinkInput, CaptureClock clock,
        Action<ReadOnlySpan<float>, long> onBlock, Action<Exception> onEnded)
    {
        _context = context;
        _clock = clock;
        _onBlock = onBlock;
        _onEnded = onEnded;
        _self = GCHandle.Alloc(this);
        var spec = new PaSampleSpec { Format = Pa.SampleFloat32Le, Rate = SampleRate, Channels = Channels };
        var attr = new PaBufferAttr
        {
            MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue,
            FragSize = FragmentBytes,
        };
        // The monitor of one sink input is not waited for: pipewire-pulse may keep it from getting ready while that stream
        // is corked (a paused speech-dispatcher stream held "All system audio" on "Starting..." for 20-60 s, QA 18.2). Its
        // readiness or failure comes later through OnState; it delivers once ready. Set before any callback can run.
        _waitsReady = monitorSinkInput is null;
        context.Lock();
        try
        {
            _stream = Pa.pa_stream_new(context.Ctx, name, &spec, IntPtr.Zero);
            if (_stream == IntPtr.Zero) throw new IOException($"Could not create the audio stream: {context.ErrorText()}.");
            if (monitorSinkInput is { } input && Pa.pa_stream_set_monitor_stream(_stream, input) < 0)
                throw new IOException($"Could not record the stream {input}: {context.ErrorText()}.");
            Pa.pa_stream_set_state_callback(_stream, &OnState, GCHandle.ToIntPtr(_self));
            Pa.pa_stream_set_read_callback(_stream, &OnRead, GCHandle.ToIntPtr(_self));
            if (Pa.pa_stream_connect_record(_stream, device, &attr, Pa.StreamAdjustLatency | Pa.StreamDontMove) < 0)
                throw new IOException($"Could not record \"{device}\": {context.ErrorText()}.");
            while (_waitsReady
                   && Pa.pa_stream_get_state(_stream) is not (Pa.StreamReady or Pa.StreamFailed or Pa.StreamTerminated))
                context.Wait();
            if (_waitsReady && Pa.pa_stream_get_state(_stream) != Pa.StreamReady)
                throw new IOException($"Could not record \"{device}\": {context.ErrorText()}.");
            _ready = _waitsReady;
        }
        catch
        {
            CloseLocked();
            context.Unlock();
            _self.Free();
            throw;
        }
        context.Unlock();
    }

    /// <summary>Disconnects the stream; no callback runs after it. Not on the mainloop thread.</summary>
    public void Dispose()
    {
        if (_stream == IntPtr.Zero) return;
        _context.ThrowIfOnLoopThread();
        _context.Lock();
        try
        {
            CloseLocked();
        }
        finally
        {
            _context.Unlock();
        }
        _self.Free();
    }

    private void CloseLocked()
    {
        if (_stream == IntPtr.Zero) return;
        Pa.pa_stream_set_read_callback(_stream, null, IntPtr.Zero);
        Pa.pa_stream_set_state_callback(_stream, null, IntPtr.Zero);
        if (Pa.pa_stream_get_state(_stream) is Pa.StreamCreating or Pa.StreamReady) Pa.pa_stream_disconnect(_stream);
        Pa.pa_stream_unref(_stream);
        _stream = IntPtr.Zero;
    }

    private static PulseRecordStream Of(IntPtr ud) => (PulseRecordStream)GCHandle.FromIntPtr(ud).Target!;

    private void End(Exception error)
    {
        if (_ended) return;
        _ended = true;
        _onEnded(error);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnState(IntPtr s, IntPtr ud)
    {
        try
        {
            var me = Of(ud);
            var state = Pa.pa_stream_get_state(s);
            if (state == Pa.StreamReady && !me._waitsReady) me._ready = true; // a waited stream: set by the constructor
            // A stream not waited for ends here also when it fails before it is ready.
            if ((me._ready || !me._waitsReady) && state is Pa.StreamFailed or Pa.StreamTerminated)
                me.End(new IOException($"The audio stream ended: {me._context.ErrorText()}."));
            me._context.Signal();
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnRead(IntPtr s, nuint length, IntPtr ud)
    {
        try
        {
            Of(ud).Read(s, length);
        }
        catch (Exception e)
        {
            Pa.Crash(e);
        }
    }

    private void Read(IntPtr s, nuint length)
    {
        // Placed once for everything readable: the last frame of it was captured no later than now. Its first frames
        // that repeat ones already delivered (the clock pulled back) are dropped.
        var frame = _clock.Place((int)(length / FrameBytes), Stopwatch.GetElapsedTime(0).Ticks);
        var skip = _clock.Overlap;
        void* data;
        nuint bytes;
        while (Pa.pa_stream_peek(s, &data, &bytes) == 0 && bytes > 0)
        {
            var frames = (int)(bytes / FrameBytes);
            if (_mono.Length < frames) _mono = new float[frames];
            var mono = _mono.AsSpan(0, frames);
            if (data == null) mono.Clear(); // a hole: silence keeps the blocks in place
            else Downmix((float*)data, mono);
            Pa.pa_stream_drop(s);
            var dropped = Math.Min(skip, frames);
            skip -= dropped;
            if (!_ended && dropped < frames)
            {
                try
                {
                    _onBlock(mono[dropped..], frame + dropped);
                }
                catch (Exception e)
                {
                    End(e);
                }
            }
            frame += frames;
        }
    }

    private static void Downmix(float* stereo, Span<float> mono)
    {
        for (var i = 0; i < mono.Length; i++) mono[i] = (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
    }
}
