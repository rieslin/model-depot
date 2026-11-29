"""Moving files to the recycle bin. Model Depot never deletes a file outright: what it removes goes where Windows' own
Delete key would put it, so it can be restored from there. A location without a recycle bin (a network share, a USB
stick) is refused rather than deleted from for good, and so is every system other than Windows, for now.

Windows does not keep that promise by itself. Asked to recycle a file its recycle bin will not take (one larger than the
bin's capacity, a bin switched off), it destroys the file and reports success. So a file is refused beforehand where
the drive's settings say so, and each file is deleted under a second hard link: when Windows has destroyed the name
instead of moving it to the bin, the file is put back from the link.
"""
import ctypes
import logging
import os
import sys
import uuid

log = logging.getLogger("depot.trash")


class TrashError(Exception):
    """code: unsupported (not Windows) | no_recycle_bin (the location has none, or it is switched off) | too_large
    (larger than the drive's recycle bin holds) | not_recycled (Windows would not recycle the file; it is back in
    place) | failed (Windows refused; the files are probably in use)"""

    def __init__(self, code, detail=""):
        super().__init__("%s %s" % (code, detail))
        self.code = code
        self.detail = detail


_DRIVE_FIXED = 3
# The recycle bin's settings as Explorer keeps them: per volume, a capacity in megabytes and "delete at once".
_BIN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume"
_POLICY_KEY = r"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer"
# A volume without settings yet starts from Windows' default: a tenth of its first 40 GB and a twentieth of the rest.
_DEFAULT_FIRST = 40 << 30
# The capacity is kept in whole megabytes: a file within one of it is taken as too large.
_BIN_MARGIN = 1 << 20
_KEEP_SUFFIX = ".depot-keep"
_NO_HARD_LINKS = (1, 50)        # ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED: FAT and exFAT volumes


def _volume(path):
    """The root (drive letter, colon, backslash) of the fixed local volume the file really lies on; None for a network
    location, a removable drive, and a link that leads to either."""
    root = None
    for resolve in (os.path.abspath, os.path.realpath):     # the name first: a network name is not opened to find out
        drive = os.path.splitdrive(resolve(path))[0]
        if len(drive) != 2 or drive[1] != ":":
            return None
        root = drive + "\\"
        if ctypes.windll.kernel32.GetDriveTypeW(root) != _DRIVE_FIXED:
            return None
    return root


def _setting(hive, key, name):
    import winreg
    try:
        with winreg.OpenKey(hive, key) as k:
            value, kind = winreg.QueryValueEx(k, name)
    except OSError:
        return None
    return value if kind == winreg.REG_DWORD else None


def _bin_capacity(root):
    """How many bytes the recycle bin of the volume at `root` takes, by its settings: 0 when it is switched off, None
    when the settings cannot be read."""
    import winreg
    if any(_setting(hive, _POLICY_KEY, "NoRecycleFiles") == 1 for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE)):
        return 0
    name = ctypes.create_unicode_buffer(64)
    if not ctypes.windll.kernel32.GetVolumeNameForVolumeMountPointW(root, name, len(name)):
        return None
    key = _BIN_KEY + "\\" + name.value[name.value.find("{"):name.value.find("}") + 1]
    if _setting(winreg.HKEY_CURRENT_USER, key, "NukeOnDelete") == 1:
        return 0
    megabytes = _setting(winreg.HKEY_CURRENT_USER, key, "MaxCapacity")
    if megabytes is not None:
        return megabytes << 20
    total = ctypes.c_ulonglong()
    if not ctypes.windll.kernel32.GetDiskFreeSpaceExW(root, None, ctypes.byref(total), None):
        return None
    first = min(total.value, _DEFAULT_FIRST)
    return first // 10 + (total.value - first) // 20


def bin_problem(path):
    """Why the file at `path` cannot go to a recycle bin, as a TrashError code; None when nothing known stands in the
    way."""
    if sys.platform != "win32":
        return "unsupported"
    root = _volume(path)
    if root is None:
        return "no_recycle_bin"
    capacity = _bin_capacity(root)
    if capacity == 0:
        return "no_recycle_bin"
    if capacity is not None and _size(path) + _BIN_MARGIN > capacity:
        return "too_large"
    return None


def has_recycle_bin(path):
    """Does the place this path is in keep a recycle bin? Only fixed local drives do, unless theirs is switched off."""
    return bin_problem(path) in (None, "too_large")


def _size(path):
    try:
        return os.path.getsize(path)
    except OSError:
        return 0


def to_recycle_bin(paths):
    """Move these files to the recycle bin. Raises TrashError; on success every file is in the recycle bin. A file
    Windows would not recycle stays where it is, and no file after it is touched."""
    paths = [os.path.abspath(p) for p in paths]
    if not paths:
        return
    if sys.platform != "win32":
        raise TrashError("unsupported", sys.platform)
    for p in paths:
        problem = bin_problem(p)
        if problem:
            raise TrashError(problem, p)
    # the largest first: the one a recycle bin is likeliest to turn down goes before anything has moved
    for p in sorted(paths, key=_size, reverse=True):
        _recycle(p)


def _recycle(path):
    keep, names = _safety_link(path)
    try:
        _shell_delete([path])
    except TrashError:
        if keep and (os.path.exists(path) or _names(keep) > names):
            _drop(keep)                 # still in place, or in the bin after all
        elif keep:
            _put_back(keep, path)
        raise
    if os.path.exists(path):
        _drop(keep)
        raise TrashError("failed", path)
    if keep is None:
        return                          # no hard links on this volume: nothing tells where the file went
    if _names(keep) > names:
        _drop(keep)                     # the name moved to the bin, where it still counts as one of the file's names
        return
    _put_back(keep, path)
    raise TrashError("not_recycled", path)


def _safety_link(path):
    """A second name for the file, in its folder, for as long as Windows works on the first. Returns the link and how
    many names the file had without it; (None, 0) on a volume without hard links."""
    try:
        names = os.stat(path).st_nlink
        keep = os.path.join(os.path.dirname(path), uuid.uuid4().hex[:8] + _KEEP_SUFFIX)
        os.link(path, keep)
    except OSError as e:
        if getattr(e, "winerror", None) in _NO_HARD_LINKS:
            return None, 0
        raise TrashError("failed", "%s: %s" % (path, e))
    return keep, names


def _names(path):
    try:
        return os.stat(path).st_nlink
    except OSError:
        return 0


def _drop(keep):
    if not keep:
        return
    try:
        os.remove(keep)
    except OSError as e:
        log.warning("a safety link stays behind: %s (%s)", keep, e)


def _put_back(keep, path):
    try:
        os.replace(keep, path)
    except OSError as e:
        raise TrashError("not_recycled", "%s, kept as %s (%s)" % (path, keep, e))
    log.warning("Windows deleted %s instead of recycling it; the file was put back", path)


def _shell_delete(paths):
    from ctypes import wintypes

    class SHFILEOPSTRUCTW(ctypes.Structure):
        _fields_ = [("hwnd", wintypes.HWND), ("wFunc", wintypes.UINT), ("pFrom", wintypes.LPCWSTR),
                    ("pTo", wintypes.LPCWSTR), ("fFlags", ctypes.c_uint16), ("fAnyOperationsAborted", wintypes.BOOL),
                    ("hNameMappings", ctypes.c_void_p), ("lpszProgressTitle", wintypes.LPCWSTR)]

    FO_DELETE = 3
    # to the recycle bin (ALLOWUNDO), with no dialog of any kind: no question, no progress, no error box
    flags = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x0200     # ALLOWUNDO NOCONFIRMATION SILENT NOERRORUI NOCONFIRMMKDIR
    # the list ends with two NULs: one after each name, and one more after the last
    names = ctypes.create_unicode_buffer("\0".join(paths) + "\0\0")
    op = SHFILEOPSTRUCTW(None, FO_DELETE, ctypes.cast(names, wintypes.LPCWSTR), None, flags, False, None, None)
    result = ctypes.windll.shell32.SHFileOperationW(ctypes.byref(op))
    if result != 0 or op.fAnyOperationsAborted:
        raise TrashError("failed", "SHFileOperation 0x%x" % (result & 0xFFFFFFFF))
