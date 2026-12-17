"""Windows test channel only. Pause only the broker started below (requires psutil)."""
import os
from pathlib import Path
import subprocess
import tempfile
import time

import psutil

from hot_update import HotUpdate as Test
from pipe_disconnect import PipeClient


def run():
    host = Test.SOURCE / 'SudoMcp.Host.exe'
    assert 'SudoMcp.Broker.Tests.v1'.encode('utf-16le') in (Test.SOURCE / 'SudoMcp.Shared.dll').read_bytes()
    processes = []

    def start(*args):
        process = subprocess.Popen([str(host), *args], creationflags=Test.FLAGS)
        processes.append(process)
        return process

    def broker():
        process = start('broker')
        PipeClient(process.pid).snapshot()
        return process

    def submit(key, code, client=Test.CLIENT):
        reply = Test.ctl(host, op='submit', client=client, id=key, run=dict(
            privilege='normal', code=code, description='Isolated recovery check', cwd=folder, timeoutSeconds=45))
        return reply['job']

    with tempfile.TemporaryDirectory() as folder:
        try:
            server = broker()
            worker = start('worker', '--client', Test.CLIENT, '--parent', str(os.getpid()))
            command = r"Add-Content -Path .\one.txt -Value once; Start-Sleep 2"
            job = submit('one', command)
            Test.wait_state(host, job['id'], 'running')
            marker = Path(folder) / 'one.txt'
            until = time.monotonic() + 12
            while not marker.exists() and time.monotonic() < until:
                time.sleep(.1)
            assert marker.exists()
            paused = psutil.Process(server.pid)
            assert server.poll() is None and paused.exe().lower() == str(host).lower()
            paused.suspend()
            try:
                time.sleep(9)  # exceed both heartbeat RPC and result RPC timeouts
            finally:
                paused.resume()
            assert worker.poll() is None
            Test.wait_state(host, job['id'], 'succeeded')
            assert submit('one', command)['id'] == job['id']
            Test.wait_state(host, submit('two', 'Write-Output recovered')['id'], 'succeeded')
            assert marker.read_text().splitlines() == ['once']
            print('PASS worker survived 9s broker pause, result delivered, side effect once', flush=True)

            other = Test.CLIENT + '-unclaimed'
            queued = submit('queued', 'Write-Output unclaimed', other)
            assert queued['state'] == 'queued'
            running = submit('uncertain', 'Start-Sleep 20')
            Test.wait_state(host, running['id'], 'running')
            server.terminate()
            server.wait(timeout=10)
            broker()
            assert submit('queued', 'Write-Output unclaimed', other)['state'] == 'expired'
            duplicate = submit('uncertain', 'Start-Sleep 20')
            assert duplicate['id'] == running['id'] and duplicate['state'] == 'outcomeUnknown'
            print('PASS restart expires undelivered queue, uncertain task not replayed')
        finally:
            for process in reversed(processes):
                if process.poll() is None:
                    process.terminate()
                process.wait(timeout=10)


if __name__ == '__main__':
    run()
