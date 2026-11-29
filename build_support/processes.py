"""Read Windows process identity without launching or terminating a process."""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import os
from pathlib import Path


def _windows():
    if os.name != "nt":
        raise RuntimeError("XA Sweep builds require Windows.")
    native = ctypes.WinDLL("kernel32", use_last_error=True)
    native.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    native.OpenProcess.restype = wintypes.HANDLE
    native.CloseHandle.argtypes = [wintypes.HANDLE]
    native.CloseHandle.restype = wintypes.BOOL
    native.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    native.WaitForSingleObject.restype = wintypes.DWORD
    native.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    native.QueryFullProcessImageNameW.restype = wintypes.BOOL
    native.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    native.GetProcessTimes.restype = wintypes.BOOL
    return native


def process_identity(process_id: int) -> dict | None:
    """Return exact executable/start identity, None only when the process has exited."""
    native = _windows()
    handle = native.OpenProcess(0x1000 | 0x00100000, False, process_id)
    if not handle:
        if ctypes.get_last_error() == 87:  # ERROR_INVALID_PARAMETER: process no longer exists.
            return None
        raise OSError(ctypes.get_last_error(), f"Cannot verify process {process_id}; build refused.")
    try:
        state = native.WaitForSingleObject(handle, 0)
        if state == 0:
            return None
        if state != 258:
            raise OSError(ctypes.get_last_error(), f"Cannot verify process state for {process_id}.")
        path_buffer = ctypes.create_unicode_buffer(32768)
        path_length = wintypes.DWORD(len(path_buffer))
        if not native.QueryFullProcessImageNameW(handle, 0, path_buffer, ctypes.byref(path_length)):
            raise OSError(ctypes.get_last_error(), f"Cannot verify executable for process {process_id}.")
        created, exited, kernel, user = (wintypes.FILETIME() for _ in range(4))
        if not native.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kernel), ctypes.byref(user)):
            raise OSError(ctypes.get_last_error(), f"Cannot verify start time for process {process_id}.")
        return {"processId": process_id, "processPath": path_buffer.value, "processStartFileTime": (created.dwHighDateTime << 32) | created.dwLowDateTime}
    finally:
        native.CloseHandle(handle)


def named_processes(executable_name: str) -> list[dict]:
    native = _windows()

    class ProcessEntry(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD), ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD), ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD), ("pcPriClassBase", wintypes.LONG), ("dwFlags", wintypes.DWORD), ("szExeFile", wintypes.WCHAR * 260)]

    native.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    native.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    native.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(ProcessEntry)]
    native.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(ProcessEntry)]
    native.Process32FirstW.restype = native.Process32NextW.restype = wintypes.BOOL
    snapshot = native.CreateToolhelp32Snapshot(2, 0)
    if snapshot == ctypes.c_void_p(-1).value:
        raise OSError(ctypes.get_last_error(), "Cannot enumerate running applications; build refused.")
    found = []
    try:
        entry = ProcessEntry()
        entry.dwSize = ctypes.sizeof(entry)
        available = native.Process32FirstW(snapshot, ctypes.byref(entry))
        while available:
            if entry.szExeFile.casefold() == executable_name.casefold():
                identity = process_identity(entry.th32ProcessID)
                if identity is not None:
                    found.append(identity)
            available = native.Process32NextW(snapshot, ctypes.byref(entry))
        if ctypes.get_last_error() not in (0, 18):
            raise OSError(ctypes.get_last_error(), "Process enumeration was incomplete; build refused.")
        return found
    finally:
        native.CloseHandle(snapshot)


def same_identity(first: dict, second: dict) -> bool:
    return first["processId"] == second["processId"] and first["processStartFileTime"] == second["processStartFileTime"] and os.path.normcase(first["processPath"]) == os.path.normcase(second["processPath"])


def require_release_stopped(executable: Path) -> None:
    expected = os.path.normcase(str(executable.absolute()))
    for identity in named_processes(executable.name):
        if os.path.normcase(identity["processPath"]) == expected:
            raise RuntimeError(f"Close this exact XA Sweep release before building it: PID {identity['processId']} ({executable}).")
