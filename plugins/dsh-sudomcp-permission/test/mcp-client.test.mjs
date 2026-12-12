import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { Defaults, ErrorCodes, SudoMcpPrivileges, SudoMcpStates } from '../lib/constants.js'
import { SudoMcpClient, SudoMcpClientError } from '../lib/mcp-client.js'

/**
 * Create a temporary protocol-faithful mock SudoMCP stdio MCP server script.
 */
function createMockServerScript() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'sudomcp-mock-'))
  const file = path.join(dir, 'mock-mcp.mjs')
  const source = `
import readline from 'node:readline'

const jobs = new Map()
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity })

function respond(id, result) {
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n')
}

function textResult(payload, isError = false) {
  return { content: [{ type: 'text', text: JSON.stringify(payload) }], isError }
}

rl.on('line', (line) => {
  if (!line.trim()) return
  const msg = JSON.parse(line)
  const { id, method, params } = msg
  if (method === 'initialize') {
    respond(id, {
      protocolVersion: '2025-06-18',
      capabilities: { tools: { listChanged: false } },
      serverInfo: { name: 'SudoMCP', version: '0.4.0' },
    })
    return
  }
  if (method === 'tools/list') {
    respond(id, { tools: [{ name: 'run' }, { name: 'status' }, { name: 'output' }, { name: 'cancel' }] })
    return
  }
  if (method === 'tools/call') {
    const name = params.name
    const args = params.arguments ?? {}
    if (name === 'run') {
      const jobId = 'job' + String(jobs.size + 1).padStart(29, '0')
      const mode = args.code.includes('REJECT_ME')
        ? 'reject'
        : args.code.includes('HANG_ME')
          ? 'hang'
          : 'ok'
      const job = {
        id: jobId,
        mode,
        polls: 0,
        privilege: args.privilege,
        taskName: args.taskName,
        description: args.description,
        state: 'needsApproval',
        output: mode === 'ok' ? 'chunk-1|' + 'chunk-2|' + args.code : '',
        error: args.code.includes('WITH_STDERR') ? 'warn-line\\n' : '',
        exitCode: args.code.includes('EXIT_2') ? 2 : 0,
        cancelled: false,
      }
      jobs.set(jobId, job)
      respond(id, textResult({ ok: true, id: jobId, job: { id: jobId, state: job.state } }))
      return
    }
    if (name === 'status') {
      const job = jobs.get(args.id)
      job.polls += 1
      if (job.mode === 'reject' && job.polls >= 1) {
        job.state = 'rejected'
      } else if (job.mode === 'ok') {
        if (job.polls === 1) job.state = 'queued'
        else if (job.polls === 2) job.state = 'running'
        else job.state = job.exitCode === 0 ? 'succeeded' : 'failed'
      }
      respond(id, textResult({
        ok: true,
        job: {
          id: job.id,
          state: job.state,
          result: (job.state === 'succeeded' || job.state === 'failed' || job.state === 'cancelled')
            ? { exitCode: job.exitCode, output: '', error: job.error, cancelled: job.cancelled }
            : null,
        },
      }))
      return
    }
    if (name === 'output') {
      const job = jobs.get(args.id)
      const cursor = args.cursor ?? 0
      const end = Math.min(job.output.length, cursor + 8)
      respond(id, textResult({
        ok: true,
        id: job.id,
        output: job.output.slice(cursor, end),
        cursor: end,
      }))
      return
    }
    if (name === 'cancel') {
      const job = jobs.get(args.id)
      if (job) {
        job.state = 'cancelled'
        job.cancelled = true
      }
      respond(id, textResult({ ok: true, job: { id: args.id, state: 'cancelled' } }))
      return
    }
  }
})
`
  fs.writeFileSync(file, source, 'utf8')
  return { dir, file }
}

test('SudoMcpClient performs standard MCP stdio handshake, polls through Tray approval, and reads chunked output', async () => {
  const mock = createMockServerScript()
  const client = new SudoMcpClient({
    command: process.execPath,
    args: [mock.file],
    pollIntervalMs: 10,
  })
  try {
    const res = await client.executeCommand({
      code: 'Write-Output "WITH_STDERR"',
      description: 'Write outside workspace',
      taskName: 'ProjectA: Write outside workspace',
      cwd: os.tmpdir(),
      privilege: SudoMcpPrivileges.ELEVATED,
    })
    assert.equal(res.state, SudoMcpStates.SUCCEEDED)
    assert.equal(res.exitCode, 0)
    assert.equal(res.stdout, 'chunk-1|chunk-2|Write-Output "WITH_STDERR"')
    assert.equal(res.stderr, 'warn-line\n')
    assert.equal(res.cancelled, false)
  } finally {
    client.dispose()
    fs.rmSync(mock.dir, { recursive: true, force: true })
  }
})

test('SudoMcpClient maps Tray rejection to SUDOMCP_REJECTED', async () => {
  const mock = createMockServerScript()
  const client = new SudoMcpClient({
    command: process.execPath,
    args: [mock.file],
    pollIntervalMs: 10,
  })
  try {
    await assert.rejects(
      () => client.executeCommand({
        code: 'REJECT_ME',
        description: 'Rejected command',
        taskName: 'ProjectA: Rejected',
        cwd: os.tmpdir(),
      }),
      (err) => err instanceof SudoMcpClientError && err.code === ErrorCodes.SUDOMCP_REJECTED,
    )
  } finally {
    client.dispose()
    fs.rmSync(mock.dir, { recursive: true, force: true })
  }
})

test('SudoMcpClient cancels job on AbortSignal', async () => {
  const mock = createMockServerScript()
  const client = new SudoMcpClient({
    command: process.execPath,
    args: [mock.file],
    pollIntervalMs: 25,
  })
  const ac = new AbortController()
  setTimeout(() => ac.abort(), 35)
  try {
    await assert.rejects(
      () => client.executeCommand({
        code: 'HANG_ME',
        description: 'Hanging command',
        taskName: 'ProjectA: Hang',
        cwd: os.tmpdir(),
        signal: ac.signal,
      }),
      (err) => err instanceof SudoMcpClientError && err.code === ErrorCodes.TOOL_ABORTED,
    )
  } finally {
    client.dispose()
    fs.rmSync(mock.dir, { recursive: true, force: true })
  }
})

test('SudoMcpClient connects to installed SudoMcp.Host.exe over standard MCP stdio when present', async (t) => {
  if (!fs.existsSync(Defaults.COMMAND)) {
    t.skip('Installed SudoMcp.Host.exe not found')
    return
  }
  const client = new SudoMcpClient({
    command: Defaults.COMMAND,
    client: 'dsh-selftest',
    displayName: 'DSH SelfTest',
    rpcTimeoutMs: 10_000,
  })
  try {
    const listed = await client.listTools()
    const names = (listed?.tools ?? []).map((tool) => tool.name)
    assert.ok(names.includes('run'), 'SudoMCP should advertise run tool')
    assert.ok(names.includes('status'), 'SudoMCP should advertise status tool')
    assert.ok(names.includes('output'), 'SudoMCP should advertise output tool')
    assert.ok(names.includes('cancel'), 'SudoMCP should advertise cancel tool')
  } finally {
    client.dispose()
  }
})
