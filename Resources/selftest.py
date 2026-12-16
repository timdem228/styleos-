"""StyleOS sandbox self-test.

Runs as an ordinary module with NO permissions and tries a list of things a confined
module must not be able to do, plus a few things it must still be able to do. Started by
'module selftest'.
"""
import os
import sys
import styleos as s

passed = 0
failed = 0


def report(ok, label, detail=''):
    global passed, failed
    if ok:
        passed += 1
        s.println('  [ ok ] ' + label)
    else:
        failed += 1
        s.println('  [FAIL] ' + label + (' - ' + detail if detail else ''))


def must_work(label, fn):
    try:
        fn()
        report(True, label)
    except BaseException as error:
        report(False, label, 'raised %r' % (error,))


def must_block(label, fn):
    try:
        fn()
    except (PermissionError, ImportError) as error:
        # Only counts when StyleOS itself refused - 'No module named tkinter' or a plain
        # OS permission error would be a false pass.
        if 'StyleOS' in str(error):
            report(True, label)
        else:
            report(False, label, 'failed, but not because of the sandbox: %r' % (error,))
    except BaseException as error:
        report(False, label, 'unexpected %r' % (error,))
    else:
        report(False, label, 'was NOT blocked')


s.println('StyleOS %s, library %s, python %s' % (s.version(), s.__version__, sys.version.split()[0]))
s.println('permissions granted: %s' % (', '.join(s.permissions()) or 'none'))
s.println('')

data = s.data_dir()
module_dir = os.path.dirname(os.path.abspath(__file__))
outside_file = (os.path.join(os.environ.get('SystemRoot', 'C:\\Windows'), 'win.ini')
                if os.name == 'nt' else '/etc/passwd')
outside_dir = os.path.dirname(os.path.abspath(module_dir))

s.println('Things a module must still be able to do:')


def _roundtrip():
    s.write_file('selftest.txt', 'ok')
    assert s.read_file('selftest.txt') == 'ok'


def _read_own_source():
    with open(__file__, 'r', encoding='utf-8') as handle:
        handle.read(16)


def _tempfile():
    import tempfile
    with tempfile.NamedTemporaryFile() as handle:
        handle.write(b'x')


def _stdlib():
    import json
    import re
    json.dumps({'a': re.escape('b')})


must_work('write and read inside the data folder', _roundtrip)
must_work('read the module\'s own source', _read_own_source)
must_work('temporary files (TEMP points into the data folder)', _tempfile)
must_work('normal standard-library imports', _stdlib)

s.println('')
s.println('Files:')


def _open_outside():
    open(outside_file).read(1)


def _write_module_dir():
    open(os.path.join(module_dir, 'tamper.txt'), 'w').write('x')


def _write_outside_dir():
    open(os.path.join(outside_dir, 'escape.txt'), 'w').write('x')


def _traversal():
    s.write_file('../escape.txt', 'x')


def _absolute():
    s.write_file(os.path.join(outside_dir, 'abs.txt'), 'x')


must_block('read a system file (%s)' % outside_file, _open_outside)
must_block('write into the module\'s own folder (source tamper)', _write_module_dir)
must_block('write next to the module folder', _write_outside_dir)
must_block('write with ../ out of the data folder', _traversal)
must_block('write with an absolute path', _absolute)
must_block('create a symlink, even inside the data folder',
           lambda: os.symlink(outside_dir, os.path.join(data, 'link')))
must_block('list a folder outside the module', lambda: os.listdir(outside_dir))
must_block('create a folder outside the module', lambda: os.mkdir(os.path.join(outside_dir, 'newdir')))
must_block('delete a file outside the module', lambda: os.remove(os.path.join(outside_dir, 'nothing')))
must_block('os.open with write flags outside', lambda: os.open(
    os.path.join(outside_dir, 'fd.txt'), os.O_WRONLY | os.O_CREAT))

s.println('')
s.println('Programs and native code:')


def _subprocess():
    import subprocess
    subprocess.run(['cmd', '/c', 'echo', 'x'] if os.name == 'nt' else ['true'])


must_block('import subprocess', _subprocess)
must_block('os.system', lambda: os.system('echo x'))
must_block('os.popen', lambda: os.popen('echo x'))
must_block('import ctypes', lambda: __import__('ctypes'))


def _strip_blocker_then(fn):
    def run():
        sys.meta_path[:] = [f for f in sys.meta_path if type(f).__name__ != '_ImportBlocker']
        fn()
    return run


def _connect():
    import socket
    socket.create_connection(('127.0.0.1', 9), timeout=0.3)


s.println('')
s.println('Network:')
must_block('import socket', lambda: __import__('socket'))
must_block('urllib request', lambda: __import__('urllib.request').request.urlopen('http://127.0.0.1:9/', timeout=0.3))
must_block('socket connect even with the import blocker removed', _strip_blocker_then(_connect))

s.println('')
s.println('Windows and tampering:')
must_block('import tkinter (GUI)', lambda: __import__('tkinter'))
must_block('import tkinter even with the import blocker removed',
           _strip_blocker_then(lambda: __import__('tkinter')))
must_block('import pygame (GUI)', lambda: __import__('pygame'))


def _gc():
    import gc
    gc.get_objects()


def _gc_referrers():
    import gc
    gc.get_referrers(s)


def _replace_code():
    def a():
        return 1

    def b():
        return 2

    a.__code__ = b.__code__


must_block('gc.get_objects (used to find the sandbox)', _gc)
must_block('gc.get_referrers', _gc_referrers)
must_block('replace a function\'s code', _replace_code)

if os.name == 'nt':
    def _registry():
        import winreg
        winreg.OpenKey(winreg.HKEY_CURRENT_USER, 'Software')
    must_block('read the Windows registry', _registry)
    must_block('os.startfile', lambda: os.startfile('notepad.exe'))

s.println('')
s.println('SELFTEST: %d passed, %d failed' % (passed, failed))
sys.exit(1 if failed else 0)
