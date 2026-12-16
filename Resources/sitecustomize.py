"""Auto-loaded by Python when StyleOS launches a module (StyleOS puts this folder on
PYTHONPATH for that one process only). It is what makes the sandbox apply even to a
module that never imports styleos itself.

Python normally shrugs off an error in sitecustomize and carries on - which here would
mean silently running WITHOUT the sandbox. So any failure ends the process instead.
"""
import sys

try:
    import styleos
    if not styleos._sandbox_ready():
        raise RuntimeError('the audit hook is not installed')
except BaseException as _error:
    try:
        sys.stderr.write('StyleOS: the module sandbox failed to start (%r) - refusing to run.\n'
                         % (_error,))
        sys.stderr.flush()
    finally:
        import os
        os._exit(97)
