#!/usr/bin/env python3
"""Bundles the build VM's libVLC (Ubuntu 22.04: libvlc5, vlc-plugin-base, vlc-plugin-video-output) next to the app.

    bundle-vlc.py <dest>      (run by linux/scripts/buildvm.sh publish, in the build VM, as the build user)

Layout (spikes/9-playback.md), so the bundle never shadows the system's own libraries:
    <dest>/lib/                 libvlc.so.5, libvlccore.so.9, libvlc.so -> libvlc.so.5 (Uno dlopens the unversioned
                                name); the only directory the app puts on LD_LIBRARY_PATH
    <dest>/lib/vlc/             VLC's private libraries; plugins/<category>/ (found by libvlccore from its own place)
    <dest>/deps/                the library closure, found only through $ORIGIN RUNPATHs (patchelf)
Left out of deps: libraries every desktop has (glibc, GL/driver, X11/xcb/Wayland, audio daemons, glib, fontconfig,
freetype, libstdc++). Plugins are trimmed to what EchoDiar plays (CAF/m4a audio, mp4 video, the GL/xcb outputs);
the terminal outputs (caca, aa, fb, flaschen, ncurses) are never kept: without a terminal they exit the process.
"""
import os
import re
import shutil
import subprocess
import sys

# Plugin categories kept whole; the others keep only the listed plugins (file names without lib..._plugin.so).
KEEP_ALL = {'audio_filter', 'audio_mixer', 'logger', 'packetizer', 'stream_filter', 'vaapi', 'vdpau', 'video_chroma',
            'video_filter'}
KEEP = {
    'access': {'filesystem', 'imem', 'access_imem', 'idummy'},
    'audio_output': {'pulse', 'alsa', 'afile', 'adummy', 'amem'},
    'codec': {'avcodec', 'araw', 'lpcm', 'mpg123', 'ddummy', 'edummy', 'vaapi', 'vaapi_drm'},
    'demux': {'mp4', 'caf', 'wav', 'es', 'ogg'},
    'video_output': {'gl', 'gles2', 'glx', 'egl_x11', 'egl_wl', 'glconv_vaapi_drm', 'glconv_vaapi_wl',
                     'glconv_vaapi_x11', 'glconv_vdpau', 'xcb_window', 'xcb_x11', 'xcb_xv', 'vdummy', 'vmem', 'yuv',
                     'wl_shell', 'wl_shm', 'xdg_shell'},
}
EXCLUDE = re.compile(
    r'^(ld-linux|libc\.|libm\.|libdl\.|libpthread\.|librt\.|libresolv\.|libutil\.|libanl\.|libnsl\.|libgcc_s\.'
    r'|libstdc\+\+\.|libGL|libEGL|libGLX|libGLdispatch|libOpenGL|libdrm\.|libgbm|libvulkan|libX11\.so|libX11-xcb\.so'
    r'|libxcb\.so|libwayland-|libasound\.|libpulse\.|libpulse-simple\.|libdbus-1\.|libsystemd\.|libudev\.'
    r'|libglib-2|libgobject-2|libgio-2|libgmodule-2|libgthread-2|libfontconfig\.|libfreetype\.|libz\.|libexpat\.'
    r'|libuuid\.|libselinux\.|libmount\.|libblkid\.|libpcre2-8\.|libffi\.)')


def multiarch():
    return subprocess.run(['dpkg-architecture', '-qDEB_HOST_MULTIARCH'], capture_output=True, text=True,
                          check=True).stdout.strip()


def trim(plugins):
    kept = 0
    for category in sorted(os.listdir(plugins)):
        path = os.path.join(plugins, category)
        if not os.path.isdir(path):
            os.remove(path)  # plugins.dat: stale once trimmed and patched; libvlccore rescans without it
            continue
        if category not in KEEP_ALL and category not in KEEP:
            shutil.rmtree(path)
            continue
        for name in sorted(os.listdir(path)):
            plugin = re.sub(r'^lib(.*)_plugin\.so$', r'\1', name)
            if category in KEEP and plugin not in KEEP[category]:
                os.remove(os.path.join(path, name))
            else:
                kept += 1
    return kept


def main():
    if len(sys.argv) != 2:
        sys.exit('usage: bundle-vlc.py <dest>')
    root = os.path.abspath(sys.argv[1])
    system = os.path.join('/usr/lib', multiarch())
    lib, deps = os.path.join(root, 'lib'), os.path.join(root, 'deps')
    vlcpriv = os.path.join(lib, 'vlc')
    if os.path.exists(root):
        shutil.rmtree(root)
    os.makedirs(lib)
    os.makedirs(deps)
    for name in ('libvlc.so.5', 'libvlccore.so.9'):
        shutil.copy2(os.path.join(system, name), lib, follow_symlinks=True)
    os.symlink('libvlc.so.5', os.path.join(lib, 'libvlc.so'))
    shutil.copytree(os.path.join(system, 'vlc'), vlcpriv, symlinks=True, ignore=shutil.ignore_patterns('lua'))
    kept = trim(os.path.join(vlcpriv, 'plugins'))
    # Without vlc-plugin-video-output the bundle still builds, and videos play with sound only.
    if not os.path.exists(os.path.join(vlcpriv, 'plugins/video_output/libxcb_window_plugin.so')):
        sys.exit('bundle-vlc: no X11 video output: install the packages with buildvm.sh <arch> setup')

    # The closure of everything kept, minus the desktop's own libraries.
    todo = [os.path.join(r, n) for r, _, fs in os.walk(lib) for n in fs
            if '.so' in n and not os.path.islink(os.path.join(r, n))]
    done, missing = set(), set()
    env = {'PATH': '/usr/bin:/bin', 'LD_LIBRARY_PATH': lib + ':' + vlcpriv}
    while todo:
        f = todo.pop()
        if f in done:
            continue
        done.add(f)
        out = subprocess.run(['ldd', f], capture_output=True, text=True, env=env).stdout
        for name, path in re.findall(r'^\s*(\S+) => (\S+)', out, re.M):
            if path == 'not':
                missing.add(name)
                continue
            if EXCLUDE.match(name) or name.startswith('libvlc') or os.path.exists(os.path.join(deps, name)):
                continue
            shutil.copy2(path, os.path.join(deps, name), follow_symlinks=True)
            todo.append(os.path.join(deps, name))
    for f in done:
        here = os.path.dirname(f)
        if here == deps:
            runpath = '$ORIGIN'
        else:
            runpath = ':'.join('$ORIGIN' if os.path.relpath(d, here) == '.' else '$ORIGIN/' + os.path.relpath(d, here)
                               for d in (deps, vlcpriv, lib))
        subprocess.run(['patchelf', '--set-rpath', runpath, f], check=True)
    if missing:
        sys.exit(f'bundle-vlc: unresolved libraries: {sorted(missing)}')
    print(f'libvlc bundle: {kept} plugins, {len(os.listdir(deps))} libraries in deps/, {len(done)} objects with a RUNPATH')


main()
