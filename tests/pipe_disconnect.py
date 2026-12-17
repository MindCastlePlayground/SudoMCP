"""Windows-only isolated Broker pipe disconnect regression.

Run against a PWMC_TEST_CHANNEL build only. Never targets the production pipe.
No grants, workers, or commands are created by this test.
"""

import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time


SOURCE = Path(__file__).resolve().parent.parent / 'artifacts/hot-test-package'
PIPE_NAME = r'\\.\pipe\SudoMcp.Broker.Tests.v1'
INVALID_HANDLE = ctypes.c_void_p(-1).value
ERROR_PIPE_BUSY = 231
ERROR_FILE_NOT_FOUND = 2
ERROR_NO_DATA = 232
ERROR_BROKEN_PIPE = 109
ERROR_PIPE_NOT_CONNECTED = 233
GENERIC_READ_WRITE = 0xC0000000
OPEN_EXISTING = 3
SECURITY_SQOS_PRESENT = 0x00100000
SECURITY_IMPERSONATION = 0x00020000


class PipeClient:
    def __init__(self, pid):
        self.pid = pid
        self.kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        signatures = {
            'CreateFileW': ([wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                             wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD,
                             wintypes.HANDLE], wintypes.HANDLE),
            'CloseHandle': ([wintypes.HANDLE], wintypes.BOOL),
            'GetNamedPipeServerProcessId': ([wintypes.HANDLE, ctypes.POINTER(wintypes.ULONG)], wintypes.BOOL),
            'WriteFile': ([wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD,
                           ctypes.POINTER(wintypes.DWORD), wintypes.LPVOID], wintypes.BOOL),
            'ReadFile': ([wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD,
                          ctypes.POINTER(wintypes.DWORD), wintypes.LPVOID], wintypes.BOOL),
            'PeekNamedPipe': ([wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD,
                               ctypes.POINTER(wintypes.DWORD), ctypes.POINTER(wintypes.DWORD),
                               ctypes.POINTER(wintypes.DWORD)], wintypes.BOOL),
        }
        for name, (args, result) in signatures.items():
            fn = getattr(self.kernel, name)
            fn.argtypes, fn.restype = args, result

    def connect(self, timeout=5):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            handle = self.kernel.CreateFileW(
                PIPE_NAME, GENERIC_READ_WRITE, 0, None, OPEN_EXISTING,
                SECURITY_SQOS_PRESENT | SECURITY_IMPERSONATION, None)
            if handle != INVALID_HANDLE:
                actual = wintypes.ULONG()
                if not self.kernel.GetNamedPipeServerProcessId(handle, ctypes.byref(actual)) or actual.value != self.pid:
                    self.kernel.CloseHandle(handle)
                    raise RuntimeError(f'test pipe belongs to another process: {actual.value}')
                return handle
            error = ctypes.get_last_error()
            if error not in (ERROR_PIPE_BUSY, ERROR_FILE_NOT_FOUND):
                raise ctypes.WinError(error)
            time.sleep(.002)
        raise TimeoutError('isolated broker pipe unavailable')

    def close(self, handle):
        self.kernel.CloseHandle(handle)

    def write(self, handle, data):
        count = wintypes.DWORD()
        buf = ctypes.create_string_buffer(data)
        if not self.kernel.WriteFile(handle, buf, len(data), ctypes.byref(count), None):
            raise ctypes.WinError(ctypes.get_last_error())
        if count.value != len(data):
            raise IOError('short pipe write')

    def snapshot(self):
        handle = self.connect()
        try:
            self.write(handle, b'{"op":"snapshot"}\n')
            deadline = time.monotonic() + 5
            response = bytearray()
            while time.monotonic() < deadline:
                available = wintypes.DWORD()
                if not self.kernel.PeekNamedPipe(handle, None, 0, None, ctypes.byref(available), None):
                    raise ctypes.WinError(ctypes.get_last_error())
                if not available.value:
                    time.sleep(.005)
                    continue
                buf = ctypes.create_string_buffer(min(available.value, 65536))
                count = wintypes.DWORD()
                if not self.kernel.ReadFile(handle, buf, len(buf), ctypes.byref(count), None):
                    raise ctypes.WinError(ctypes.get_last_error())
                response.extend(buf.raw[:count.value])
                if b'\n' in response:
                    data = json.loads(response.split(b'\n', 1)[0])
                    if not data.get('ok') or 'snapshot' not in data:
                        raise AssertionError(data)
                    return
            raise TimeoutError('snapshot response timed out')
        finally:
            self.close(handle)

    def disconnect(self, payload):
        handle = self.connect()
        try:
            if payload:
                try:
                    self.write(handle, payload)
                except OSError as ex:
                    if ex.winerror not in (ERROR_NO_DATA, ERROR_BROKEN_PIPE, ERROR_PIPE_NOT_CONNECTED):
                        raise
            # Close immediately without reading the server reply.
        finally:
            self.close(handle)


def main():
    if sys.platform != 'win32':
        raise SystemExit('Windows is required')
    if b'SudoMcp.Broker.Tests.v1' not in (SOURCE / 'SudoMcp.Shared.dll').read_bytes().replace(b'\x00', b''):
        raise RuntimeError('isolated PWMC_TEST_CHANNEL build required')
    with tempfile.TemporaryDirectory(prefix='sudomcp-pipe-test-') as temp:
        package = Path(temp) / 'package'
        shutil.copytree(SOURCE, package)
        env = os.environ.copy()
        env['LOCALAPPDATA'] = str(Path(temp) / 'local')
        env['APPDATA'] = str(Path(temp) / 'roaming')
        host = package / 'SudoMcp.Host.exe'
        # Only this process is ever stopped by the test.
        with (Path(temp) / 'broker.log').open('w+b') as log:
            broker = subprocess.Popen([str(host), 'broker'], cwd=package, env=env,
                                      stdout=log, stderr=log, creationflags=subprocess.CREATE_NO_WINDOW)
            try:
                client = PipeClient(broker.pid)
                client.snapshot()
                for i in range(300):
                    payload = (b'', b'{', b'{"op":"snapshot"}\n')[i % 3]
                    client.disconnect(payload)
                    if i % 20 == 19:
                        if broker.poll() is not None:
                            raise AssertionError(f'broker exited: {broker.returncode}')
                        client.snapshot()
                client.snapshot()
                if broker.poll() is not None:
                    raise AssertionError(f'broker exited: {broker.returncode}')
                print(f'PASS: broker PID {broker.pid} survived 300 abrupt disconnects and answered snapshots')
            except BaseException:
                log.flush()
                log.seek(0)
                print(log.read().decode('utf-8', errors='replace'), file=sys.stderr)
                raise
            finally:
                if broker.poll() is None:
                    broker.kill()
                broker.wait(timeout=10)


if __name__ == '__main__':
    main()
