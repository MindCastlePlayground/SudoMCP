"""End-to-end coverage for isolated worker hot updates.

Run only against artifacts/hot-test-package/SudoMcp.Host.exe, compiled with
PWMC_TEST_CHANNEL. The test creates a private directory and never targets the
installed product.
"""

import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import uuid


class HotUpdate:
    SOURCE = Path(__file__).resolve().parent.parent / 'artifacts/hot-test-package'
    FLAGS = subprocess.CREATE_NO_WINDOW
    CLIENT = 'hot-update-' + uuid.uuid4().hex[:10]

    @classmethod
    def ctl(cls, host, **request):
        proc = subprocess.run(
            [str(host), 'ctl'], input=json.dumps(request), capture_output=True,
            text=True, encoding='utf-8', creationflags=cls.FLAGS, timeout=15,
        )
        if proc.returncode:
            raise RuntimeError(proc.stderr)
        return json.loads(proc.stdout)

    @classmethod
    def wait_state(cls, host, task_id, expected, timeout=20):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = cls.ctl(host, op='status', id=task_id)['job']
            if last['state'] == expected:
                return last
            if last['state'] not in ('running', 'queued'):
                raise AssertionError(f'{task_id} ended as {last["state"]}; expected {expected}')
            time.sleep(.1)
        raise TimeoutError(f'{task_id} did not reach {expected}; last={last}')

    @classmethod
    def wait_done(cls, host, task_id, timeout=25):
        deadline = time.monotonic() + timeout
        last = None
        while time.monotonic() < deadline:
            last = cls.ctl(host, op='status', id=task_id)['job']
            if last['state'] not in ('running', 'queued'):
                return last
            time.sleep(.1)
        raise TimeoutError(f'{task_id} did not finish; last={last}')

    @classmethod
    def exchange(cls, proc, request):
        proc.stdin.write(json.dumps(request) + '\n')
        proc.stdin.flush()
        response = json.loads(proc.stdout.readline())
        assert response.get('id') == request['id'] and 'result' in response, response
        return response['result']

    @classmethod
    def run(cls):
        if not cls.SOURCE.is_dir():
            raise FileNotFoundError(f'test-channel build is missing: {cls.SOURCE}')
        if 'SudoMcp.Broker.Tests.v1'.encode('utf-16le') not in (cls.SOURCE / 'SudoMcp.Shared.dll').read_bytes():
            raise RuntimeError('isolated test channel required')
        temp = Path(tempfile.mkdtemp(prefix='sudomcp-hot-update-'))
        processes = []
        try:
            # The root is the baseline release; the new worker is a full copy.
            for item in cls.SOURCE.iterdir():
                target = temp / item.name
                if item.is_dir():
                    shutil.copytree(item, target)
                else:
                    shutil.copy2(item, target)
            host = temp / 'SudoMcp.Host.exe'
            assert host.is_file(), f'test host executable is missing: {host}'
            (temp / '.isolated-update-test').touch()
            harness = cls.SOURCE.parent / 'update-tests'
            for item in harness.glob('SudoMcp.Update.Tests.*'):
                shutil.copy2(item, temp / item.name)

            broker = subprocess.Popen([str(host), 'broker'], cwd=temp, creationflags=cls.FLAGS,
                                      stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            processes.append(broker)
            time.sleep(.8)
            assert broker.poll() is None, 'isolated test broker did not start'

            client = cls.CLIENT
            mcp = subprocess.Popen(
                [str(host), 'mcp', '--client', client], cwd=temp,
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                text=True, encoding='utf-8', creationflags=cls.FLAGS,
            )
            processes.append(mcp)
            cls.exchange(mcp, dict(jsonrpc='2.0', id=1, method='initialize', params={}))

            def submit(req_id, code, description):
                result = cls.exchange(mcp, dict(
                    jsonrpc='2.0', id=req_id, method='tools/call',
                    params=dict(name='run', arguments=dict(
                        description=description, code=code, cwd=str(temp),
                        privilege='normal', timeoutSeconds=40,
                    )),
                ))
                data = json.loads(result['content'][0]['text'])
                assert data.get('job'), data
                return data['job']['id']

            old_id = submit(2, "Start-Sleep -Seconds 12; Write-Output 'old-finished'",
                            '验证热更新期间旧工作进程继续执行并保留输出。')
            cls.wait_state(host, old_id, 'running')

            grant = cls.ctl(host, op='request_access', client=client,
                            taskName='热更新期间保留的待授权请求')
            assert grant['ok'] and grant['grant']['state'] == 'pending', grant
            grant_id = grant['grant']['id']

            cancel_id = submit(3, "Start-Sleep -Seconds 12; Write-Output 'cancel-finished'",
                               '验证热更新后仍可取消旧版本工作。')
            cls.wait_state(host, cancel_id, 'running')

            subprocess.run([str(temp / 'SudoMcp.Update.Tests.exe'), str(cls.SOURCE)],
                           check=True, timeout=30, cwd=temp)

            new_id = submit(4, "Write-Output 'new-finished'",
                            '验证切换后新提交任务由新版工作进程执行。')
            new_job = cls.wait_done(host, new_id)
            assert new_job['state'] == 'succeeded', new_job
            new_output = cls.ctl(host, op='output', id=new_id)
            assert 'new-finished' in new_output['output'], new_output

            old_now = cls.ctl(host, op='status', id=old_id)['job']
            cancel_now = cls.ctl(host, op='status', id=cancel_id)['job']
            assert old_now['state'] == 'running' and cancel_now['state'] == 'running', (old_now, cancel_now)
            assert old_now.get('workerRelease') == '0', old_now
            assert new_job.get('workerRelease') == '1', new_job

            cls.ctl(host, op='cancel', id=cancel_id)
            cancelled = cls.wait_done(host, cancel_id)
            assert cancelled['state'] == 'cancelled', cancelled

            old_done = cls.wait_done(host, old_id, timeout=20)
            assert old_done['state'] == 'succeeded', old_done
            old_output = cls.ctl(host, op='output', id=old_id)
            assert 'old-finished' in old_output['output'], old_output

            fresh = subprocess.run(
                [str(temp / 'SudoMcp.Agent.exe'), 'mcp', '--client', client + '-fresh'],
                input=json.dumps(dict(jsonrpc='2.0', id=5, method='initialize', params={})) + '\n',
                text=True, encoding='utf-8', capture_output=True, timeout=12,
                cwd=temp, creationflags=cls.FLAGS, check=True,
            )
            assert json.loads(fresh.stdout)['result']['serverInfo']['name'] == 'SudoMCP.Tests', fresh

            snapshot = cls.ctl(host, op='snapshot')['snapshot']
            persisted = next(g for g in snapshot['grants'] if g['id'] == grant_id)
            assert persisted['state'] == 'pending' and persisted['id'] == grant_id, persisted
            print(json.dumps({'passed': True, 'oldJob': old_id, 'newJob': new_id,
                              'cancelledOldJob': cancel_id, 'pendingGrant': grant_id}))
        finally:
            if len(processes) > 1 and processes[1].poll() is None:
                processes[1].stdin.close()
                processes[1].wait(timeout=10)
            for proc in reversed(processes):
                if proc.poll() is None:
                    proc.kill()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=10)
            shutil.rmtree(temp, ignore_errors=True)


if __name__ == '__main__':
    HotUpdate.run()
