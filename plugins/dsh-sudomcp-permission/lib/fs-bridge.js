/**
 * Transparent `write` and `edit` execution over SudoMCP for out-of-workspace
 * file mutations. Preserves DSH's exact canonical output shapes, diff basis,
 * observation events, and pre-flight validation (so malformed edits fail fast
 * without triggering a Tray approval prompt).
 *
 * @module @sudomcp/dsh-sudomcp-permission/lib/fs-bridge
 */
import {
  ErrorCodes,
  Events,
  FsOperations,
  SudoMcpPrivileges,
  WriteIntents,
} from './constants.js'

/**
 * Structured filesystem error matching DSH's `FsError` code convention.
 */
export class BridgeFsError extends Error {
  /**
   * @param {string} message
   * @param {string} code
   */
  constructor(message, code) {
    super(message)
    this.name = 'FsError'
    this.code = code
  }
}

/**
 * Build a PowerShell script that atomically writes UTF-8 (no BOM) text to
 * `targetPath`, creating parent directories when needed. Both path and content
 * are passed as base64 UTF-8 to avoid shell escaping or newline corruption,
 * preceded by a readable comment line for SudoMCP Tray audit review.
 *
 * @param {string} targetPath
 * @param {string} content
 * @param {string} [auditComment]
 * @returns {string}
 */
export function buildAtomicWriteScript(targetPath, content, auditComment) {
  const pathB64 = Buffer.from(targetPath, 'utf8').toString('base64')
  const contentBuf = Buffer.from(content, 'utf8')
  const contentB64 = contentBuf.toString('base64')
  const header = (auditComment ?? `write ${targetPath} (${contentBuf.byteLength} bytes)`)
    .replace(/[\r\n]+/g, ' ')
    .trim()
  return [
    `# ${header}`,
    "$ErrorActionPreference = 'Stop'",
    `$p = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('${pathB64}'))`,
    `$b = [System.Convert]::FromBase64String('${contentB64}')`,
    '$d = [System.IO.Path]::GetDirectoryName($p)',
    'if (-not [string]::IsNullOrEmpty($d) -and -not [System.IO.Directory]::Exists($d)) { [void][System.IO.Directory]::CreateDirectory($d) }',
    '$t = Join-Path $d (".dsh-sudomcp-" + [System.Guid]::NewGuid().ToString("N") + ".tmp")',
    'try {',
    '  [System.IO.File]::WriteAllBytes($t, $b)',
    '  Move-Item -LiteralPath $t -Destination $p -Force',
    '} finally {',
    '  if ([System.IO.File]::Exists($t)) { [System.IO.File]::Delete($t) }',
    '}',
  ].join('\n')
}

/**
 * Count literal non-overlapping occurrences of `needle` in `haystack`.
 *
 * @param {string} haystack
 * @param {string} needle
 * @returns {number}
 */
function countLiteralMatches(haystack, needle) {
  let count = 0
  let pos = 0
  while (true) {
    const idx = haystack.indexOf(needle, pos)
    if (idx === -1) return count
    count += 1
    pos = idx + needle.length
  }
}

/**
 * Perform literal string replacement without `$` replacement-pattern pitfalls.
 *
 * @param {string} source
 * @param {string} oldString
 * @param {string} newString
 * @param {boolean} replaceAll
 * @returns {string}
 */
export function applyLiteralEdit(source, oldString, newString, replaceAll) {
  const matches = countLiteralMatches(source, oldString)
  if (matches === 0) {
    throw new BridgeFsError(
      'old_string not found in file; verify the exact text and try again.',
      ErrorCodes.FS_EDIT_NOT_FOUND,
    )
  }
  if (!replaceAll && matches > 1) {
    throw new BridgeFsError(
      `old_string matched ${matches} locations; provide more context or set replace_all to true.`,
      ErrorCodes.FS_EDIT_AMBIGUOUS,
    )
  }
  if (replaceAll) {
    return source.split(oldString).join(newString)
  }
  const idx = source.indexOf(oldString)
  return `${source.slice(0, idx)}${newString}${source.slice(idx + oldString.length)}`
}

/**
 * Resolve the local filesystem path for a resolved DSH `FsTarget`.
 *
 * @param {object} fsService
 * @param {object} target
 * @returns {string}
 */
function resolveHostPath(fsService, target) {
  if (typeof fsService?.processPath === 'function') {
    return fsService.processPath(target)
  }
  return target.targetKey ?? target.displayPath
}

/**
 * Read existing text content via `ctx.fs.readText`, returning `null` if absent.
 *
 * @param {object} fsService
 * @param {object} target
 * @param {AbortSignal | undefined} signal
 * @returns {Promise<string | null>}
 */
async function readExistingText(fsService, target, signal) {
  try {
    const result = await fsService.readText(target, signal)
    if (typeof result === 'string') return result
    if (typeof result?.text === 'string') return result.text
    if (typeof result?.content === 'string') return result.content
    return null
  } catch (error) {
    const code = error?.code
    if (code === 'ENOENT' || code === 'FS_NOT_FOUND') return null
    throw error
  }
}

/**
 * Refresh DSH's `fs/observed` event after an out-of-workspace write so
 * subsequent edits in the same session see the up-to-date file version.
 *
 * @param {object} ctx
 * @param {object} fsService
 * @param {object} target
 * @param {object} exec
 */
async function emitObservedBestEffort(ctx, fsService, target, exec) {
  if (typeof ctx.emit !== 'function' || typeof fsService?.stat !== 'function') return
  try {
    const info = await fsService.stat(target, exec.signal)
    if (info?.version !== undefined) {
      ctx.emit(Events.FS_OBSERVED, target, { kind: 'present', version: info.version }, exec)
    }
  } catch {
    // Observation refresh is best-effort.
  }
}

/**
 * Execute a DSH `write` tool call outside the workspace through SudoMCP.
 *
 * @param {object} params
 * @param {object} params.ctx
 * @param {import('./mcp-client.js').SudoMcpClient} params.client
 * @param {object} params.exec
 * @param {{ file_path: string, content: string }} params.args
 * @param {string} params.cwd
 * @param {string} params.taskName
 * @returns {Promise<{ path: string, operation: string, before: string | null, after: string }>}
 */
export async function executeWriteViaSudoMcp({ ctx, client, exec, args, cwd, taskName }) {
  const fsService = ctx.get?.('fs') ?? ctx.fs
  if (fsService === undefined) {
    throw new BridgeFsError('fs service is unavailable', ErrorCodes.SUDOMCP_UNAVAILABLE)
  }
  const target = await fsService.resolve(args.file_path, { cwd, signal: exec.signal })
  const intent = typeof ctx.waterfall === 'function'
    ? await ctx.waterfall(Events.FS_WRITE_INTENT, target, exec, () => undefined)
    : undefined

  const before = await readExistingText(fsService, target, exec.signal)
  if (intent?.kind === WriteIntents.CREATE_IF_ABSENT && before !== null) {
    throw new BridgeFsError(
      `File "${target.displayPath}" already exists; read it before overwriting.`,
      ErrorCodes.FS_ALREADY_EXISTS,
    )
  }

  const hostPath = resolveHostPath(fsService, target)
  const opLabel = before === null ? FsOperations.CREATE : FsOperations.UPDATE
  const byteLen = Buffer.byteLength(args.content, 'utf8')
  const script = buildAtomicWriteScript(hostPath, args.content, `write (${opLabel}) ${target.displayPath} (${byteLen} bytes)`)
  const run = await client.executeCommand({
    code: script,
    description: `Write file: ${target.displayPath}`,
    taskName,
    cwd,
    privilege: SudoMcpPrivileges.ELEVATED,
    signal: exec.signal,
  })
  if (run.cancelled) {
    throw new BridgeFsError('tool call aborted', ErrorCodes.TOOL_ABORTED)
  }
  if (run.exitCode !== 0) {
    const detail = (run.stderr || run.stdout || `exit code ${run.exitCode}`).trim()
    throw new BridgeFsError(`Failed to write "${target.displayPath}" via SudoMCP: ${detail}`, ErrorCodes.SUDOMCP_UNAVAILABLE)
  }

  await emitObservedBestEffort(ctx, fsService, target, exec)
  return {
    path: target.displayPath,
    operation: before === null ? FsOperations.CREATE : FsOperations.UPDATE,
    before,
    after: args.content,
  }
}

/**
 * Execute a DSH `edit` tool call outside the workspace through SudoMCP.
 *
 * @param {object} params
 * @param {object} params.ctx
 * @param {import('./mcp-client.js').SudoMcpClient} params.client
 * @param {object} params.exec
 * @param {{ file_path: string, old_string: string, new_string: string, replace_all?: boolean }} params.args
 * @param {string} params.cwd
 * @param {string} params.taskName
 * @returns {Promise<{ path: string, before: string, after: string }>}
 */
export async function executeEditViaSudoMcp({ ctx, client, exec, args, cwd, taskName }) {
  const fsService = ctx.get?.('fs') ?? ctx.fs
  if (fsService === undefined) {
    throw new BridgeFsError('fs service is unavailable', ErrorCodes.SUDOMCP_UNAVAILABLE)
  }
  const target = await fsService.resolve(args.file_path, { cwd, signal: exec.signal })
  if (typeof ctx.waterfall === 'function') {
    await ctx.waterfall(Events.FS_EDIT_INTENT, target, exec, () => undefined)
  }

  const before = await readExistingText(fsService, target, exec.signal)
  if (before === null) {
    throw new BridgeFsError(`File not found: ${target.displayPath}`, 'ENOENT')
  }

  const after = applyLiteralEdit(before, args.old_string, args.new_string, args.replace_all === true)
  const hostPath = resolveHostPath(fsService, target)
  const byteLen = Buffer.byteLength(after, 'utf8')
  const script = buildAtomicWriteScript(hostPath, after, `edit ${target.displayPath} (${byteLen} bytes)`)
  const run = await client.executeCommand({
    code: script,
    description: `Edit file: ${target.displayPath}`,
    taskName,
    cwd,
    privilege: SudoMcpPrivileges.ELEVATED,
    signal: exec.signal,
  })
  if (run.cancelled) {
    throw new BridgeFsError('tool call aborted', ErrorCodes.TOOL_ABORTED)
  }
  if (run.exitCode !== 0) {
    const detail = (run.stderr || run.stdout || `exit code ${run.exitCode}`).trim()
    throw new BridgeFsError(`Failed to edit "${target.displayPath}" via SudoMCP: ${detail}`, ErrorCodes.SUDOMCP_UNAVAILABLE)
  }

  await emitObservedBestEffort(ctx, fsService, target, exec)
  return {
    path: target.displayPath,
    before,
    after,
  }
}
