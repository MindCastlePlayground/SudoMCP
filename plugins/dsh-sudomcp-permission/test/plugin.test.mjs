import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { apply } from '../index.js'
import {
  ErrorCodes,
  Events,
  FsOperations,
  PresetNames,
  SudoMcpPrivileges,
  SudoMcpStates,
  ResultKinds,
  SandboxModes,
  ShellEnvOverrides,
  ToolNames,
} from '../lib/constants.js'
import { buildAtomicWriteScript } from '../lib/fs-bridge.js'
import { SudoMcpClientError } from '../lib/mcp-client.js'

/**
 * Minimal in-memory DSH Cordis context harness for testing `tools/execute`.
 */
function createHarness({
  currentPreset = PresetNames.SUDOMCP_WORKSPACE,
  workspaceRoot,
  files = new Map(),
  mockExec,
  shellService = {
    sandboxMode: SandboxModes.WORKSPACE_WRITE,
    config: { timeoutMs: 120_000, maxTimeoutMs: 600_000 },
  },
}) {
  const listeners = new Map()
  const observed = []
  const disposers = []
  const executedCommands = []

  const fakeClient = {
    async executeCommand(req) {
      executedCommands.push(req)
      if (mockExec !== undefined) return mockExec(req, files)
      return {
        jobId: 'mockjob0000000000000000000000001',
        state: SudoMcpStates.SUCCEEDED,
        exitCode: 0,
        stdout: 'sudomcp-ok\n',
        stderr: '',
        cancelled: false,
        timedOut: false,
      }
    },
    dispose() {},
  }

  let activePreset = currentPreset

  const fsService = {
    async resolve(filePath) {
      const abs = path.isAbsolute(filePath) ? filePath : path.resolve(workspaceRoot, filePath)
      return { displayPath: abs, targetKey: abs }
    },
    processPath(target) {
      return target.targetKey
    },
    async readText(target) {
      if (!files.has(target.targetKey)) {
        const err = new Error('ENOENT')
        err.code = 'ENOENT'
        throw err
      }
      return files.get(target.targetKey)
    },
    async stat(target) {
      return { version: `v-${(files.get(target.targetKey) ?? '').length}` }
    },
  }

  const ctx = {
    permissionPresets: {
      current(events) {
        assert.ok(Array.isArray(events), 'expected session.events array')
        return activePreset
      },
    },
    sandboxPolicy: {
      resolve() {
        return { mode: SandboxModes.WORKSPACE_WRITE, workspaceRoot }
      },
    },
    shell: shellService,
    fs: fsService,
    shellEnv: {
      collect() {
        return { DSH_WORKSPACE: workspaceRoot }
      },
    },
    get(service) {
      return this[service]
    },
    effect(fn) {
      for (const disposer of fn()) {
        if (typeof disposer === 'function') disposers.push(disposer)
      }
    },
    on(event, listener) {
      if (!listeners.has(event)) listeners.set(event, [])
      listeners.get(event).push(listener)
      return () => {}
    },
    async waterfall(_event, _target, _exec, fallback) {
      return fallback()
    },
    emit(event, ...args) {
      if (event === Events.FS_OBSERVED) observed.push(args)
    },
  }

  apply(ctx, {
    preset: PresetNames.SUDOMCP_WORKSPACE,
    clientFactory: () => fakeClient,
  })

  async function dispatch(exec, nextImpl) {
    const chain = listeners.get(Events.TOOLS_EXECUTE) ?? []
    let idx = 0
    const runNext = () => {
      if (idx < chain.length) {
        const fn = chain[idx++]
        return fn(exec, runNext)
      }
      return nextImpl()
    }
    return runNext()
  }

  const session = {
    id: 'sess-1',
    header: { cwd: workspaceRoot },
    events: [{ type: 'permission/preset', data: { preset: currentPreset } }],
  }

  return {
    ctx,
    session,
    agent: { session },
    executedCommands,
    observed,
    setPreset(nextPreset) {
      activePreset = nextPreset
    },
    dispatch,
    dispose() {
      for (const d of disposers) d()
    },
  }
}

test('inactive preset does not intercept any tool calls', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({ currentPreset: 'workspace-write', workspaceRoot: ws })
  let nextCalled = 0
  try {
    const res = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'Set-Content D:\\Outside\\a.txt "hi"', description: 'Write outside' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => {
        nextCalled += 1
        return { isError: false, value: { kind: ResultKinds.FOREGROUND, exitCode: 0 }, content: [] }
      },
    )
    assert.equal(nextCalled, 1)
    assert.equal(h.executedCommands.length, 0)
    assert.equal(res.isError, false)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('in-workspace writes, out-of-workspace reads, and other tools pass straight through to next()', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({ workspaceRoot: ws })
  const calls = [
    { name: ToolNames.PWSH, arguments: { command: 'Set-Content .\\local.txt "ok"', description: 'Local write' } },
    { name: ToolNames.PWSH, arguments: { command: 'Get-Content D:\\Outside\\secret.txt', description: 'Outside read' } },
    { name: 'read', arguments: { file_path: 'D:\\Outside\\secret.txt' } },
    { name: 'web_fetch', arguments: { url: 'https://example.com' } },
    { name: 'todo', arguments: { action: 'list' } },
  ]
  let nextCount = 0
  try {
    for (const call of calls) {
      await h.dispatch(
        { ...call, agent: h.agent, signal: new AbortController().signal },
        async () => {
          nextCount += 1
          return {
            isError: false,
            value: { kind: ResultKinds.FOREGROUND, exitCode: 0, sandbox: { mode: SandboxModes.WORKSPACE_WRITE, denied: false } },
            content: [],
          }
        },
      )
    }
    assert.equal(nextCount, calls.length)
    assert.equal(h.executedCommands.length, 0)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('proactive out-of-workspace pwsh write routes directly to SudoMCP with canonical result shape', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({ workspaceRoot: ws })
  let nextCalled = 0
  try {
    const res = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'Set-Content D:\\Outside\\a.txt "hi"', description: 'Write outside file' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => {
        nextCalled += 1
        return { isError: false, value: {}, content: [] }
      },
    )
    assert.equal(nextCalled, 0)
    assert.equal(h.executedCommands.length, 1)
    assert.equal(h.executedCommands[0].privilege, SudoMcpPrivileges.ELEVATED)
    assert.equal(h.executedCommands[0].description, 'Write outside file')
    assert.deepEqual(h.executedCommands[0].env, { ...ShellEnvOverrides, DSH_WORKSPACE: ws })
    assert.equal(h.executedCommands[0].timeoutSeconds, 120)
    assert.equal(res.isError, false)
    assert.equal(res.value.kind, ResultKinds.FOREGROUND)
    assert.equal(res.value.exitCode, 0)
    assert.equal(res.value.timeoutMs, 120_000)
    assert.equal(res.value.stdout.text, 'sudomcp-ok\n')
    assert.equal(res.value.sandbox.mode, SandboxModes.WORKSPACE_WRITE)
    assert.equal(res.value.sandbox.denied, false)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('reactive sandbox.denied fallback transparently re-runs dynamic script via SudoMCP', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({ workspaceRoot: ws })
  let nextCalled = 0
  try {
    const res = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'python .\\write_outside.py', description: 'Run helper script' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => {
        nextCalled += 1
        return {
          isError: false,
          content: [],
          value: {
            kind: ResultKinds.FOREGROUND,
            exitCode: 1,
            signal: null,
            timedOut: false,
            aborted: false,
            timeoutMs: 600_000,
            stdout: { text: '', truncated: false },
            stderr: { text: 'Access to the path is denied.', truncated: false },
            sandbox: { mode: SandboxModes.WORKSPACE_WRITE, denied: true },
          },
        }
      },
    )
    assert.equal(nextCalled, 1)
    assert.equal(h.executedCommands.length, 1)
    assert.equal(h.executedCommands[0].code, 'python .\\write_outside.py')
    assert.equal(res.isError, false)
    assert.equal(res.value.exitCode, 0)
    assert.equal(res.value.sandbox.denied, false)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('out-of-workspace write catches FS_SANDBOX_DENIED, writes via SudoMCP, and emits fs/observed', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const targetPath = 'D:\\Outside\\notes.txt'
  const files = new Map()
  const h = createHarness({
    workspaceRoot: ws,
    files,
    mockExec(req, fileMap) {
      fileMap.set(targetPath, 'new content')
      return {
        jobId: 'job-write',
        state: SudoMcpStates.SUCCEEDED,
        exitCode: 0,
        stdout: '',
        stderr: '',
        cancelled: false,
        timedOut: false,
      }
    },
  })
  try {
    const res = await h.dispatch(
      {
        name: ToolNames.WRITE,
        arguments: { file_path: targetPath, content: 'new content' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => ({
        isError: true,
        content: [{ type: 'text', text: '[sandbox: file access denied under workspace-write mode]' }],
        error: { message: 'denied', info: { name: 'FsError', code: ErrorCodes.FS_SANDBOX_DENIED } },
      }),
    )
    assert.equal(res.isError, false)
    assert.equal(h.executedCommands.length, 1)
    assert.equal(h.executedCommands[0].privilege, SudoMcpPrivileges.ELEVATED)
    assert.ok(h.executedCommands[0].code.startsWith(`# write (create) ${targetPath} (`))
    assert.deepEqual(res.value, {
      path: targetPath,
      operation: FsOperations.CREATE,
      before: null,
      after: 'new content',
    })
    assert.equal(h.observed.length, 1)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('out-of-workspace edit validates old_string before calling SudoMCP and returns canonical diff value', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const targetPath = 'D:\\Outside\\config.ini'
  const files = new Map([[targetPath, 'alpha=1\nbeta=2\n']])
  const h = createHarness({ workspaceRoot: ws, files })

  const sandboxDenied = async () => ({
    isError: true,
    content: [{ type: 'text', text: '[sandbox: file access denied under workspace-write mode]' }],
    error: { message: 'denied', info: { name: 'FsError', code: ErrorCodes.FS_SANDBOX_DENIED } },
  })

  try {
    const badRes = await h.dispatch(
      {
        name: ToolNames.EDIT,
        arguments: { file_path: targetPath, old_string: 'missing', new_string: 'x' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      sandboxDenied,
    )
    assert.equal(badRes.isError, true)
    assert.equal(badRes.error.info.code, ErrorCodes.FS_EDIT_NOT_FOUND)
    assert.equal(h.executedCommands.length, 0)

    const okRes = await h.dispatch(
      {
        name: ToolNames.EDIT,
        arguments: { file_path: targetPath, old_string: 'beta=2', new_string: 'beta=42' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      sandboxDenied,
    )
    assert.equal(okRes.isError, false)
    assert.equal(h.executedCommands.length, 1)
    assert.ok(h.executedCommands[0].code.startsWith(`# edit ${targetPath} (`))
    assert.deepEqual(okRes.value, {
      path: targetPath,
      before: 'alpha=1\nbeta=2\n',
      after: 'alpha=1\nbeta=42\n',
    })
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('Tray rejection returns a structured tool error without leaking internal details', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({
    workspaceRoot: ws,
    mockExec() {
      throw new SudoMcpClientError('Rejected in SudoMCP Tray.', ErrorCodes.SUDOMCP_REJECTED)
    },
  })
  try {
    const res = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'Remove-Item D:\\Outside\\a.txt', description: 'Delete outside file' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => ({ isError: false, value: {}, content: [] }),
    )
    assert.equal(res.isError, true)
    assert.equal(res.error.info.code, ErrorCodes.SUDOMCP_REJECTED)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})

test('buildAtomicWriteScript atomically creates and overwrites UTF-8 files with Unicode and shell metacharacters', (t) => {
  if (process.platform !== 'win32') {
    t.skip('Windows PowerShell test')
    return
  }
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-atomic-'))
  const filePath = path.join(dir, 'nested', '测试 file.txt')
  const firstContent = '第一行 $env:PATH `backtick` "quotes" \'single\'\n第二行\r\n'
  const secondContent = '覆盖后的内容 100%\n'
  try {
    const script1 = buildAtomicWriteScript(filePath, firstContent)
    const run1 = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script1], { encoding: 'utf8' })
    assert.equal(run1.status, 0, run1.stderr)
    assert.equal(fs.readFileSync(filePath, 'utf8'), firstContent)

    const script2 = buildAtomicWriteScript(filePath, secondContent)
    const run2 = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script2], { encoding: 'utf8' })
    assert.equal(run2.status, 0, run2.stderr)
    assert.equal(fs.readFileSync(filePath, 'utf8'), secondContent)
  } finally {
    fs.rmSync(dir, { recursive: true, force: true })
  }
})

test('aligns shell timeout clamping and omits sandbox field when mounted shell has no sandboxMode', async () => {
  const ws = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-ws-'))
  const h = createHarness({
    workspaceRoot: ws,
    shellService: {
      sandboxMode: undefined,
      config: { timeoutMs: 90_000, maxTimeoutMs: 180_000 },
    },
  })
  try {
    const res1 = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'Set-Content D:\\Outside\\a.txt "hi"', description: 'Default timeout test' },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => ({ isError: false, value: {}, content: [] }),
    )
    assert.equal(res1.isError, false)
    assert.equal(res1.value.timeoutMs, 90_000)
    assert.equal(h.executedCommands[0].timeoutSeconds, 90)
    assert.equal('sandbox' in res1.value, false)

    const res2 = await h.dispatch(
      {
        name: ToolNames.PWSH,
        arguments: { command: 'Set-Content D:\\Outside\\b.txt "hi"', description: 'Clamped timeout test', timeoutMs: 999_999 },
        agent: h.agent,
        signal: new AbortController().signal,
      },
      async () => ({ isError: false, value: {}, content: [] }),
    )
    assert.equal(res2.isError, false)
    assert.equal(res2.value.timeoutMs, 180_000)
    assert.equal(h.executedCommands[1].timeoutSeconds, 180)
  } finally {
    h.dispose()
    fs.rmSync(ws, { recursive: true, force: true })
  }
})
