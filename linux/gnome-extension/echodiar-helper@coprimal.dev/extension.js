// EchoDiar helper: gives the EchoDiar app what a Wayland client can't read by itself: the titles and geometry of
// open windows, the window under the pointer, and mouse clicks anywhere on the desktop.
//
// Transport: a unix socket, never the session bus. A same-user BecomeMonitor listener (dbus-monitor) sees unicast
// signals and method replies on the session bus, and gets a copy of every fd passed in a message (spike 1.7).
// The socket is $XDG_RUNTIME_DIR/echodiar/shell-helper.sock (directory 0700); one JSON object per line.
//
// Peer check on every connection: the peer's pid (SO_PEERCRED) is the pid of the unique name that owns
// dinh.thi.EchoDiar on the session bus (GetConnectionUnixProcessID), and the basename of /proc/<pid>/exe is EchoDiar,
// both before and after the bus calls (a peer that execs another program while the check runs is refused).
// Anything else gets {"error":"AccessDenied"} and is closed. At most 8 connections wait for this check; more are
// closed at once, and one still unchecked after 3 s is closed. One client at a time: a newly verified connection
// replaces the current one. The client is dropped when dinh.thi.EchoDiar vanishes or changes owner.
//
// What the check is worth: it keeps out other users (the socket directory is 0700) and programs that do not try to
// pose as EchoDiar. It is NOT a boundary against same-user code that deliberately poses as EchoDiar (a binary named
// EchoDiar that claims dinh.thi.EchoDiar while the app is not running): such code runs as this user and could also
// rewrite this extension, which lives in the user's own extensions folder.
// Clicks are polled and window signals (geometry, minimize, close) are hooked only while a client is connected.
//
// Lines from the client:
//   {"id":<number|string>,"method":"ListWindows"|"GetPointer"}
// Lines to the client:
//   {"hello":"EchoDiar helper","version":1,"t":<t>}           first line once the peer check passed
//   {"error":"AccessDenied"}                                   then the connection is closed
//   {"id":<id>,"result":<result>,"t":<t>}                      ListWindows: [<window>...]
//                                                              GetPointer: {"x","y","monitor","window":<window>|null}
//   {"id":<id>,"error":"UnknownMethod"|"Failed"}  {"id":null,"error":"BadRequest"}
//   {"signal":"ButtonPressed","button":"left"|"right"|"middle","x":<x>,"y":<y>,"window":<window id>|null,"t":<t>}
//   {"signal":"WindowGeometryChanged","window":<window>,"t":<t>}   also when a window is minimized or restored
//   {"signal":"WindowClosed","window":<window id>,"t":<t>}           a tracked window was unmanaged (closed)
// A client ignores signals it does not know (WindowClosed was added within version 1).
// <window> = {"id","title","wmClass","pid","rect":[x,y,width,height],"monitor","client":"wayland"|"x11",
//             "minimized","focused"}. Positions are in logical pixels.
// <t> = GLib.get_monotonic_time(): CLOCK_MONOTONIC in microseconds, for latency checks in the app.
//
// The shell disables extensions on the lock screen: the socket goes away and the app reconnects after unlock.
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import Meta from 'gi://Meta';
import Clutter from 'gi://Clutter';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const APP_NAME = 'dinh.thi.EchoDiar';
const EXE_NAME = 'EchoDiar';
const PROTOCOL_VERSION = 1;
const POLL_MS = 25;
const MAX_QUEUE = 1024;
const BUS_TIMEOUT_MS = 2000;
const MAX_PENDING = 8; // connections waiting for the peer check
const VERIFY_TIMEOUT_S = 3;
const LOG = 'EchoDiar helper:';

// GNOME 50 (measured in spike 1.7): BUTTON2_MASK is the right button and BUTTON3_MASK the middle one.
const BUTTONS = [
    ['left', Clutter.ModifierType.BUTTON1_MASK],
    ['right', Clutter.ModifierType.BUTTON2_MASK],
    ['middle', Clutter.ModifierType.BUTTON3_MASK],
];
const BUTTONS_MASK = BUTTONS.reduce((all, [, mask]) => all | mask, 0);

// Geometry is followed for these window types only (menus and popups fire geometry events too).
const TRACKED_TYPES = [Meta.WindowType.NORMAL, Meta.WindowType.DIALOG, Meta.WindowType.MODAL_DIALOG];

const encoder = new TextEncoder();

function busCall(method, args, type, cancellable) {
    return new Promise((resolve, reject) => Gio.DBus.session.call('org.freedesktop.DBus', '/org/freedesktop/DBus',
        'org.freedesktop.DBus', method, args, new GLib.VariantType(type), Gio.DBusCallFlags.NONE, BUS_TIMEOUT_MS,
        cancellable, (bus, res) => {
            try {
                resolve(bus.call_finish(res).deepUnpack()[0]);
            } catch (e) {
                reject(e);
            }
        }));
}

// One socket connection: an asynchronous write queue (capped, so a stuck app can't block or grow the shell) and a
// line reader.
class Client {
    constructor(conn, onClosed) {
        this.conn = conn;
        this.owner = null;
        this.closed = false;
        this.verifyId = 0; // the extension's peer-check timeout source, 0 when none
        this._onClosed = onClosed;
        this._out = conn.get_output_stream();
        this._queue = [];
        this._writing = false;
        this._closeWhy = null;
        this._cancel = new Gio.Cancellable();
    }

    send(obj) {
        if (this.closed || this._closeWhy)
            return;
        if (this._queue.length >= MAX_QUEUE) {
            this.close('queue full');
            return;
        }
        this._queue.push(encoder.encode(`${JSON.stringify(obj)}\n`));
        this._flush();
    }

    // Sends obj, then closes once it is written.
    sendAndClose(obj, why) {
        this.send(obj);
        this._closeWhy = why;
        this._flush();
    }

    _flush() {
        if (this._writing || this.closed)
            return;
        if (!this._queue.length) {
            if (this._closeWhy)
                this.close(this._closeWhy);
            return;
        }
        this._writing = true;
        const bytes = this._queue.shift();
        this._out.write_bytes_async(new GLib.Bytes(bytes), GLib.PRIORITY_DEFAULT, this._cancel, (stream, res) => {
            this._writing = false;
            let written;
            try {
                written = stream.write_bytes_finish(res);
            } catch (e) {
                this.close(`write: ${e.message}`);
                return;
            }
            if (written < bytes.length)
                this._queue.unshift(bytes.subarray(written));
            this._flush();
        });
    }

    // Reads one line at a time and sends handle(line)'s reply.
    readLines(handle) {
        const input = new Gio.DataInputStream({base_stream: this.conn.get_input_stream(), close_base_stream: false});
        const next = () => input.read_line_async(GLib.PRIORITY_DEFAULT, this._cancel, (stream, res) => {
            let line;
            try {
                [line] = stream.read_line_finish_utf8(res);
            } catch (e) {
                this.close(`read: ${e.message}`);
                return;
            }
            if (line === null) {
                this.close('eof');
                return;
            }
            this.send(handle(line));
            next();
        });
        next();
    }

    close(why) {
        if (this.closed)
            return;
        this.closed = true;
        this._queue = [];
        this._cancel.cancel();
        try {
            this.conn.close(null);
        } catch (e) {
            // Already closed by the peer.
        }
        this._onClosed(this, why);
    }
}

export default class EchoDiarHelper extends Extension {
    enable() {
        this._client = null;
        this._pending = new Set();
        this._windowSignals = new Map();
        this._cancel = new Gio.Cancellable();
        this._pollId = 0;
        this._createdId = 0;
        this._buttons = 0;
        try {
            const dir = GLib.build_filenamev([GLib.get_user_runtime_dir(), 'echodiar']);
            if (GLib.mkdir_with_parents(dir, 0o700) !== 0)
                throw new Error(`cannot create ${dir}`);
            // mkdir_with_parents leaves an existing directory's mode alone.
            Gio.File.new_for_path(dir).set_attribute_uint32('unix::mode', 0o700,
                Gio.FileQueryInfoFlags.NOFOLLOW_SYMLINKS, null);
            const path = GLib.build_filenamev([dir, 'shell-helper.sock']);
            removeFile(path); // a stale socket from a shell that ended without disable()
            this._service = new Gio.SocketService();
            this._service.add_address(Gio.UnixSocketAddress.new(path), Gio.SocketType.STREAM,
                Gio.SocketProtocol.DEFAULT, null);
            this._path = path;
            this._incomingId = this._service.connect('incoming', (service, conn) => {
                this._incoming(conn);
                return true;
            });
            this._service.start();
            this._watchId = Gio.bus_watch_name(Gio.BusType.SESSION, APP_NAME, Gio.BusNameWatcherFlags.NONE,
                (bus, name, owner) => {
                    if (this._client && this._client.owner !== owner)
                        this._client.close('name owner changed');
                },
                () => {
                    // Also on an owner change (before the appeared handler), and for connections still verifying.
                    for (const client of [...this._pending])
                        client.close('name vanished');
                    this._client?.close('name vanished');
                });
        } catch (e) {
            this.disable();
            throw e;
        }
    }

    disable() {
        this._cancel?.cancel();
        for (const client of [...this._pending ?? []]) {
            this._stopVerifyTimer(client);
            client.close('disabled');
        }
        this._client?.close('disabled');
        this._stopEvents();
        if (this._watchId)
            Gio.bus_unwatch_name(this._watchId);
        if (this._service) {
            if (this._incomingId)
                this._service.disconnect(this._incomingId);
            this._service.stop();
            this._service.close();
        }
        if (this._path)
            removeFile(this._path);
        this._client = null;
        this._pending = null;
        this._windowSignals = null;
        this._cancel = null;
        this._service = null;
        this._incomingId = 0;
        this._watchId = 0;
        this._path = null;
    }

    _incoming(conn) {
        if (this._pending.size >= MAX_PENDING) {
            console.log(`${LOG} ${MAX_PENDING} connections already wait for the peer check: closed a new one`);
            try {
                conn.close(null);
            } catch (e) {
                // Already closed by the peer.
            }
            return;
        }
        const client = new Client(conn, (c, why) => this._closed(c, why));
        this._pending.add(client);
        client.verifyId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, VERIFY_TIMEOUT_S, () => {
            client.verifyId = 0;
            if (!client.closed) {
                console.log(`${LOG} peer check not done within ${VERIFY_TIMEOUT_S} s: closed`);
                client.close('verify timeout');
            }
            return GLib.SOURCE_REMOVE;
        });
        this._verify(client);
    }

    _stopVerifyTimer(client) {
        if (client.verifyId) {
            GLib.source_remove(client.verifyId);
            client.verifyId = 0;
        }
    }

    async _verify(client) {
        let detail = 'pid ?', ok = false;
        try {
            const pid = client.conn.get_socket().get_credentials().get_unix_pid();
            detail = `pid ${pid}`;
            const exe = GLib.file_read_link(`/proc/${pid}/exe`);
            detail = `pid ${pid} exe ${exe}`;
            if (GLib.path_get_basename(exe) === EXE_NAME) {
                const owner = await busCall('GetNameOwner', new GLib.Variant('(s)', [APP_NAME]), '(s)',
                    this._cancel);
                const ownerPid = await busCall('GetConnectionUnixProcessID', new GLib.Variant('(s)', [owner]),
                    '(u)', this._cancel);
                client.owner = owner;
                // Read again: the peer may have exec'd another program while the bus calls ran.
                const exeAfter = GLib.file_read_link(`/proc/${pid}/exe`);
                if (exeAfter !== exe)
                    detail += ` then exe ${exeAfter}`;
                ok = ownerPid === pid && exeAfter === exe;
            }
        } catch (e) {
            detail += ` (${e.message})`;
        }
        if (client.closed) // disable() ran, or the peer went away, while the bus calls were pending
            return;
        if (!ok) {
            console.log(`${LOG} ${detail}: AccessDenied`);
            client.sendAndClose({error: 'AccessDenied'}, 'denied');
            return;
        }
        this._pending.delete(client);
        this._stopVerifyTimer(client);
        this._client?.close('replaced');
        this._client = client;
        client.send({hello: 'EchoDiar helper', version: PROTOCOL_VERSION, t: GLib.get_monotonic_time()});
        client.readLines(line => this._handle(line));
        this._startEvents();
    }

    _closed(client, why) {
        this._pending?.delete(client);
        this._stopVerifyTimer(client);
        if (client !== this._client)
            return;
        console.log(`${LOG} client closed (${why})`);
        this._client = null;
        this._stopEvents();
    }

    _handle(line) {
        let req;
        try {
            req = JSON.parse(line);
        } catch (e) {
            return {id: null, error: 'BadRequest'};
        }
        if (req === null || typeof req !== 'object' || Array.isArray(req))
            return {id: null, error: 'BadRequest'};
        const id = typeof req.id === 'number' || typeof req.id === 'string' ? req.id : null;
        let run;
        switch (req.method) {
        case 'ListWindows':
            run = () => this._windows().map(w => this._describe(w));
            break;
        case 'GetPointer':
            run = () => this._pointer();
            break;
        default:
            return {id, error: 'UnknownMethod'};
        }
        try {
            return {id, result: run(), t: GLib.get_monotonic_time()};
        } catch (e) {
            console.error(`${LOG} ${req.method}: ${e.message}`);
            return {id, error: 'Failed'};
        }
    }

    _startEvents() {
        if (this._pollId)
            return;
        // A button already held when the client connects is not a press.
        this._buttons = global.get_pointer()[2] & BUTTONS_MASK;
        this._pollId = GLib.timeout_add(GLib.PRIORITY_DEFAULT, POLL_MS, () => {
            this._poll();
            return GLib.SOURCE_CONTINUE;
        });
        for (const actor of global.get_window_actors())
            this._hookWindow(actor.meta_window);
        this._createdId = global.display.connect('window-created', (display, w) => this._hookWindow(w));
    }

    _stopEvents() {
        if (this._pollId) {
            GLib.source_remove(this._pollId);
            this._pollId = 0;
        }
        if (this._createdId) {
            global.display.disconnect(this._createdId);
            this._createdId = 0;
        }
        for (const w of [...this._windowSignals?.keys() ?? []])
            this._unhookWindow(w);
    }

    _poll() {
        const [x, y, mods] = global.get_pointer();
        const buttons = mods & BUTTONS_MASK;
        for (const [button, mask] of BUTTONS) {
            if ((buttons & mask) && !(this._buttons & mask)) {
                const w = this._windowAt(x, y);
                this._client?.send({signal: 'ButtonPressed', button, x, y, window: w ? w.get_id() : null,
                    t: GLib.get_monotonic_time()});
            }
        }
        this._buttons = buttons;
    }

    _hookWindow(w) {
        if (!w || this._windowSignals.has(w) || !TRACKED_TYPES.includes(w.get_window_type()))
            return;
        // Checked again here: a window's type may still change after window-created.
        const emit = () => {
            if (TRACKED_TYPES.includes(w.get_window_type()))
                this._client?.send({signal: 'WindowGeometryChanged', window: this._describe(w),
                    t: GLib.get_monotonic_time()});
        };
        this._windowSignals.set(w, [
            w.connect('position-changed', emit),
            w.connect('size-changed', emit),
            w.connect('notify::minimized', emit),
            w.connect('unmanaged', () => {
                const tracked = TRACKED_TYPES.includes(w.get_window_type());
                this._unhookWindow(w);
                if (tracked)
                    this._client?.send({signal: 'WindowClosed', window: w.get_id(), t: GLib.get_monotonic_time()});
            }),
        ]);
    }

    _unhookWindow(w) {
        const ids = this._windowSignals.get(w);
        if (!ids)
            return;
        for (const id of ids)
            w.disconnect(id);
        this._windowSignals.delete(w);
    }

    _windows() {
        return global.get_window_actors().map(a => a.meta_window)
            .filter(w => w && TRACKED_TYPES.includes(w.get_window_type()));
    }

    _describe(w) {
        const r = w.get_frame_rect();
        return {
            id: w.get_id(),
            title: w.get_title(),
            wmClass: w.get_wm_class(),
            pid: w.get_pid(),
            rect: [r.x, r.y, r.width, r.height],
            monitor: w.get_monitor(),
            client: w.get_client_type() === Meta.WindowClientType.WAYLAND ? 'wayland' : 'x11',
            minimized: w.minimized,
            focused: w.has_focus(),
        };
    }

    // The topmost tracked window on the active workspace that contains (x, y), or null.
    _windowAt(x, y) {
        const workspace = global.workspace_manager.get_active_workspace();
        const stack = global.display.sort_windows_by_stacking(this._windows()).reverse();
        return stack.find(w => {
            if (w.minimized || !(w.is_on_all_workspaces() || w.located_on_workspace(workspace)))
                return false;
            const r = w.get_frame_rect();
            return x >= r.x && y >= r.y && x < r.x + r.width && y < r.y + r.height;
        }) ?? null;
    }

    _pointer() {
        const [x, y] = global.get_pointer();
        const w = this._windowAt(x, y);
        return {x, y, monitor: global.display.get_current_monitor(), window: w ? this._describe(w) : null};
    }
}

function removeFile(path) {
    try {
        Gio.File.new_for_path(path).delete(null);
    } catch (e) {
        if (!e.matches(Gio.IOErrorEnum, Gio.IOErrorEnum.NOT_FOUND))
            console.error(`${LOG} cannot remove ${path}: ${e.message}`);
    }
}
