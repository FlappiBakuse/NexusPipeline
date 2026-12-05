"""Prevent simultaneous producers from publishing into one external workspace."""
from contextlib import contextmanager
import os

from source_snapshot import ordinary_path


@contextmanager
def artifact_lock(output):
    output = ordinary_path(output)
    path = ordinary_path(output.parent / (output.name + '.producer.lock'))
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open('a+b') as stream:
        if stream.tell() == 0:
            stream.write(b'0')
            stream.flush()
        stream.seek(0)
        if os.name == 'nt':
            import msvcrt
            acquire = lambda: msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
            release = lambda: msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            acquire = lambda: fcntl.flock(stream.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            release = lambda: fcntl.flock(stream.fileno(), fcntl.LOCK_UN)
        try:
            acquire()
        except OSError as error:
            raise ValueError('Another producer owns this candidate workspace') from error
        try:
            yield
        finally:
            stream.seek(0)
            release()
