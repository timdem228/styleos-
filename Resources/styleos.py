"""StyleOS scripting bridge (library 1.2.0).

Use it from a StyleOS module:

    import styleos as s
    s.println('hello from a StyleOS module')
    path = s.data_dir()          # the module's own writable folder

How a module is confined (when StyleOS launches it):

  1. Graphical toolkits (tkinter, PyQt, pygame, turtle, curses ...) can never be
     imported - StyleOS modules are console-only.
  2. A PEP 578 audit hook is installed before the module's first line runs. It sits
     below the import system, so it still applies when a script removes the import
     blocker, calls open()/os.* directly, or reaches for sockets and subprocess:
        - files:   reads are limited to Python itself, the module's own folder and its
                   data folder; writes only to the data folder.
                   permissions: 'cwd', 'filesystem:read', 'filesystem'
        - network: 'network'
        - programs / native code (subprocess, os.system, ctypes ...): 'process'
        - the Windows registry: 'filesystem'
  3. The hook closes the obvious ways to tamper with itself (gc introspection,
     replacing function code) and cannot be removed from Python code.

Honest limits: this is a seatbelt, not a vault. It stops mistakes and scripts that do
not try hard; a determined attacker with a native-code or interpreter bug can still get
out of any in-process sandbox. os.stat() / os.path.exists() are not audited by Python,
so a module can still probe which paths exist. StyleOS adds OS-level limits on top
(job object: memory cap, kill-on-close, UI restrictions) where the platform allows it.
"""

import sys
import os
import builtins
import importlib.abc
import threading

__version__ = '1.2.0'

# --------------------------------------------------------------------------------------
# Policy tables
# --------------------------------------------------------------------------------------

_GUI_BLOCKED = frozenset({
    'tkinter', 'Tkinter', '_tkinter',
    'PyQt5', 'PyQt6', 'PySide2', 'PySide6',
    'wx',
    'kivy',
    'pygame',
    'pyglet',
    'arcade',
    'PySimpleGUI',
    'turtle',
    'curses', '_curses',
    'pywebview', 'webview',
    'win32gui', 'win32ui',
})

_NETWORK_MODULES = frozenset({
    'socket', 'ssl',
    'urllib', 'urllib.request',
    'http', 'http.client',
    'ftplib', 'smtplib', 'telnetlib',
    'requests', 'httpx', 'aiohttp',
})

_PROCESS_MODULES = frozenset({
    'subprocess', 'multiprocessing', 'ctypes', '_ctypes', '_posixsubprocess',
})

_permissions = frozenset(
    p.strip() for p in os.environ.get('STYLEOS_PERMISSIONS', '').split(',') if p.strip()
)

# The audit hook is only installed when StyleOS launched this process. A developer who
# copies styleos.py next to a script to try it out still gets the friendly import errors,
# but not a locked-down interpreter.
_SANDBOX_ON = os.environ.get('STYLEOS_SANDBOX') == '1'

_GUI_MESSAGE = (
    "StyleOS: '{0}' opens its own window and cannot run inside StyleOS. "
    'StyleOS modules are console-only.'
)
_PERMISSION_MESSAGE = (
    "StyleOS: '{0}' is blocked for this module. "
    'Add the matching permission to setup.module and reinstall if it genuinely needs this.'
)


def _blocked_modules():
    blocked = set()
    if 'network' not in _permissions:
        blocked |= _NETWORK_MODULES
    if 'process' not in _permissions:
        blocked |= _PROCESS_MODULES
    return frozenset(blocked)


_permission_blocked = _blocked_modules()


class _ImportBlocker(importlib.abc.MetaPathFinder):
    """Friendly first line of defence: a clear error at the import statement."""

    def find_spec(self, fullname, path, target=None):
        root = fullname.split('.')[0]
        if fullname in _GUI_BLOCKED or root in _GUI_BLOCKED:
            raise ImportError(_GUI_MESSAGE.format(fullname))
        if fullname in _permission_blocked or root in _permission_blocked:
            raise ImportError(_PERMISSION_MESSAGE.format(fullname))
        return None


# --------------------------------------------------------------------------------------
# The audit hook (hard layer)
# --------------------------------------------------------------------------------------

_hook_installed = False


def _install_audit_hook():
    """Builds and installs the hook. Everything it needs lives in this function's
    closure and nothing keeps a reference to it afterwards, so ordinary code has no
    name to grab and change."""
    global _hook_installed
    if _hook_installed:
        return
    if sys.version_info < (3, 8) or not hasattr(sys, 'addaudithook'):
        raise RuntimeError('the StyleOS sandbox needs Python 3.8 or newer (audit hooks)')

    perms = _permissions
    fs_full = 'filesystem' in perms
    fs_read = fs_full or 'filesystem:read' in perms
    net_ok = 'network' in perms
    proc_ok = 'process' in perms
    cwd_ok = 'cwd' in perms

    gui = _GUI_BLOCKED
    net_mods = _NETWORK_MODULES
    proc_mods = _PROCESS_MODULES

    def real(p):
        try:
            return os.path.normcase(os.path.realpath(p))
        except Exception:
            return None

    data_dir_real = real(os.environ.get('STYLEOS_DATA_DIR') or '')
    module_dir_real = real(os.environ.get('STYLEOS_MODULE_DIR') or os.getcwd())
    cwd_real = real(os.environ.get('STYLEOS_CWD') or '') if cwd_ok else None

    system_roots = set()
    for candidate in (sys.prefix, sys.base_prefix, sys.exec_prefix, sys.base_exec_prefix,
                      os.path.dirname(os.path.abspath(__file__))):
        r = real(candidate)
        if r:
            system_roots.add(r)
    for entry in list(sys.path):
        if entry:
            r = real(entry)
            if r:
                system_roots.add(r)

    read_roots = set(system_roots)
    write_roots = set()
    for r in (module_dir_real, data_dir_real, cwd_real):
        if r:
            read_roots.add(r)
    for r in (data_dir_real, cwd_real):
        if r:
            write_roots.add(r)
    read_roots = tuple(read_roots)
    write_roots = tuple(write_roots)
    sep = os.sep

    def within(path_real, roots):
        for root in roots:
            if path_real == root or path_real.startswith(root.rstrip(sep) + sep):
                return True
        return False

    devices = frozenset({'nul', 'con', os.devnull.lower(), '/dev/null', '/dev/zero',
                         '/dev/urandom', '/dev/random', '/dev/tty'})

    write_flags = 0
    for flag_name in ('O_WRONLY', 'O_RDWR', 'O_APPEND', 'O_CREAT', 'O_TRUNC'):
        write_flags |= getattr(os, flag_name, 0)

    def as_path(raw):
        if raw is None or isinstance(raw, int):
            return None
        try:
            raw = os.fspath(raw)
        except TypeError:
            return None
        if isinstance(raw, bytes):
            try:
                raw = os.fsdecode(raw)
            except Exception:
                return None
        return raw

    def deny(text):
        raise PermissionError('StyleOS: ' + text)

    def check_path(raw, write, event):
        p = as_path(raw)
        if p is None or p.lower() in devices:
            return
        if write:
            if fs_full:
                return
            roots = write_roots
            hint = "'cwd' (for the folder you run it from) or 'filesystem'"
        else:
            if fs_read:
                return
            roots = read_roots
            hint = "'filesystem:read'"
        r = real(p)
        if r is None or not within(r, roots):
            deny("this module may not %s '%s' - it can only use its own data folder "
                 "(s.data_dir()). Add %s to \"permissions\" in setup.module if it needs more."
                 % ('write' if write else 'read', p, hint))

    def on_open(args):
        path, mode, flags = args[0], args[1], args[2]
        write = False
        if isinstance(flags, int) and flags > 0 and (flags & write_flags):
            write = True
        if isinstance(mode, str) and any(c in mode for c in 'wax+'):
            write = True
        check_path(path, write, 'open')

    def on_import(args):
        name = args[0]
        if not isinstance(name, str):
            return
        root = name.split('.')[0]
        if name in gui or root in gui:
            raise ImportError(_GUI_MESSAGE.format(name))
        if not net_ok and (name in net_mods or root in net_mods):
            raise ImportError(_PERMISSION_MESSAGE.format(name))
        if not proc_ok and (name in proc_mods or root in proc_mods):
            raise ImportError(_PERMISSION_MESSAGE.format(name))

    def on_setattr(args):
        if len(args) >= 2 and args[1] in ('__code__', '__defaults__', '__kwdefaults__'):
            deny('replacing function code or defaults is not allowed inside a module')

    def need(allowed, permission, event):
        if not allowed:
            deny("'%s' needs the '%s' permission in setup.module" % (event, permission))

    fs_write_events = {
        'os.mkdir': (0,), 'os.remove': (0,), 'os.rmdir': (0,), 'os.rename': (0, 1),
        'os.chmod': (0,), 'os.chown': (0,), 'os.truncate': (0,), 'os.utime': (0,),
        'os.mkfifo': (0,), 'os.mknod': (0,),
        'os.chroot': (0,), 'os.setxattr': (0,), 'os.removexattr': (0,), 'os.chflags': (0,),
        'os.lchmod': (0,), 'os.lchown': (0,),
    }
    fs_read_events = {
        'os.listdir': (0,), 'os.scandir': (0,), 'os.chdir': (0,),
        'os.listxattr': (0,), 'os.getxattr': (0,),
    }
    # Links are a classic sandbox-escape primitive (and other tools walk the data folder),
    # so creating one needs full file access, not just the right to write in data/.
    link_events = frozenset({'os.symlink', 'os.link'})
    process_events = frozenset({
        'subprocess.Popen', 'os.system', 'os.exec', 'os.posix_spawn', 'os.spawn',
        'os.startfile', 'os.fork', 'os.forkpty', 'os.kill', 'os.killpg',
        '_winapi.CreateProcess', 'pty.spawn', 'os.add_dll_directory',
    })
    network_events = frozenset({
        'socket.connect', 'socket.bind', 'socket.sendto', 'socket.sendmsg',
        'socket.getaddrinfo', 'socket.gethostbyname', 'socket.gethostbyaddr',
        'socket.getnameinfo', 'socket.getservbyname', 'socket.getservbyport',
        'socket.sethostname',
    })
    network_prefixes = ('http.client.', 'urllib.', 'ftplib.', 'smtplib.', 'imaplib.',
                        'poplib.', 'nntplib.', 'telnetlib.', 'xmlrpc.')
    always_blocked = frozenset({
        'gc.get_objects', 'gc.get_referrers', 'gc.get_referents',
    })
    dispatch = {'open': on_open, 'import': on_import, 'object.__setattr__': on_setattr}
    tls = threading.local()

    def hook(event, args):
        if getattr(tls, 'busy', False):
            return
        tls.busy = True
        try:
            if event in always_blocked:
                deny("'%s' is blocked inside a module (it could be used to tamper with "
                     "the sandbox)" % event)
            handler = dispatch.get(event)
            if handler is not None:
                handler(args)
            elif event in fs_write_events:
                for i in fs_write_events[event]:
                    if i < len(args):
                        check_path(args[i], True, event)
            elif event in fs_read_events:
                for i in fs_read_events[event]:
                    if i < len(args):
                        check_path(args[i], False, event)
            elif event in link_events:
                need(fs_full, 'filesystem', event)
            elif event in process_events or event.startswith('ctypes.'):
                need(proc_ok, 'process', event)
            elif event in network_events or event.startswith(network_prefixes):
                need(net_ok, 'network', event)
            elif event.startswith('winreg.'):
                need(fs_full, 'filesystem', event)
            elif event == 'webbrowser.open':
                deny('opening a browser window is not allowed inside a module')
        finally:
            tls.busy = False

    sys.addaudithook(hook)
    _hook_installed = True


def _sandbox_ready():
    """sitecustomize asks this: when StyleOS demanded a sandbox, running without one is
    a failure, not a fallback."""
    return _hook_installed if _SANDBOX_ON else True


def _install_guard():
    if not any(isinstance(finder, _ImportBlocker) for finder in sys.meta_path):
        sys.meta_path.insert(0, _ImportBlocker())
    if _SANDBOX_ON:
        sys.dont_write_bytecode = True
        _install_audit_hook()
    # matplotlib is not GUI-only, so instead of blocking it, force a headless backend.
    os.environ.setdefault('MPLBACKEND', 'Agg')


_install_guard()


# --------------------------------------------------------------------------------------
# Public API
# --------------------------------------------------------------------------------------

def println(*values, sep=' '):
    """Print a line, exactly like Python's own print()."""
    builtins.print(*values, sep=sep)


def user():
    """The StyleOS username that launched this module."""
    return os.environ.get('STYLEOS_USER', 'unknown')


def cwd():
    """The StyleOS working directory this module was launched from."""
    return os.environ.get('STYLEOS_CWD', os.getcwd())


def version():
    """The StyleOS version this module is running under."""
    return os.environ.get('STYLEOS_VERSION', 'unknown')


def permissions():
    """The permissions that were granted to this module at install time."""
    return sorted(_permissions)


def has_permission(name):
    return name in _permissions


def data_dir():
    """This module's own writable folder. Always available, no permission needed."""
    path = os.environ.get('STYLEOS_DATA_DIR', os.path.join(os.getcwd(), 'data'))
    os.makedirs(path, exist_ok=True)
    return path


def _in_data_dir(path):
    path = os.fspath(path)
    return path if os.path.isabs(path) else os.path.join(data_dir(), path)


def read_file(path):
    """Read a text file. A relative path is relative to s.data_dir()."""
    with open(_in_data_dir(path), 'r', encoding='utf-8') as handle:
        return handle.read()


def write_file(path, content):
    """Write a text file. A relative path is relative to s.data_dir()."""
    with open(_in_data_dir(path), 'w', encoding='utf-8') as handle:
        handle.write(content)


def input_line(prompt=''):
    return builtins.input(prompt)
