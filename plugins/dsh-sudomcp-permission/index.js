/**
 * DeepSeek Harness permission plugin backed by SudoMCP.
 *
 * Provides the `sudomcp-workspace` permission preset (which can be set as the
 * default permission mode in `cordis.patch.yml` or DSH Settings):
 * - In-workspace reads and writes run natively under DSH's `workspace-write` sandbox.
 * - Out-of-workspace reads are automatically permitted by DSH's `workspace-write` sandbox.
 * - Out-of-workspace writes (shell commands and `write`/`edit` mutations) are
 *   transparently executed through SudoMCP's standard MCP stdio interface and
 *   approved in SudoMCP Tray.
 * - All other tools pass through untouched.
 *
 * Transparency guarantees:
 * 1. SudoMCP Server sees standard MCP stdio `initialize` + `tools/call` traffic.
 * 2. Inside the DSH session, system prompt, tool schemas, and tool results remain
 *    identical to DSH's native `workspace-write` mode.
 *
 * @module @sudomcp/dsh-sudomcp-permission
 */
import fs from 'node:fs'
import path from 'node:path'
import {
  Defaults,
  ErrorCodes,
  Events,
  PluginMeta,
  SudoMcpPrivileges,
  ResultKinds,
  SandboxModes,
  ShellEnvOverrides,
  ToolNames,
} from './lib/constants.js'
import { executeEditViaSudoMcp, executeWriteViaSudoMcp } from './lib/fs-bridge.js'
import { describeFsMutationTool, describeShellTool, inspectShellCommand } from './lib/inspect.js'
import { SudoMcpClient } from './lib/mcp-client.js'
import { collectWritableRoots, resolveTargetPath } from './lib/paths.js'

export const name = PluginMeta.NAME
export const inject = ['permissionPresets', 'tools']

/**
 * Normalize plugin configuration with defaults.
 *
 * @param {Record<string, unknown> | undefined} raw
 * @returns {{ preset: string, command: string, args: string[] | undefined, client: string, displayName: string, pollIntervalMs: number, rpcTimeoutMs: number, clientFactory: ((opts: object) => SudoMcpClient) | undefined }}
 */
export function normalizeConfig(raw = {}) {
  const cfg = raw && typeof raw === 'object' ? raw : {}
  return {
    preset: typeof cfg.preset === 'string' && cfg.preset.trim() !== '' ? cfg.preset.trim() : Defaults.PRESET,
    command: typeof cfg.command === 'string' && cfg.command.trim() !== '' ? cfg.command.trim() : Defaults.COMMAND,
    args: Array.isArray(cfg.args) ? cfg.args.map(String) : undefined,
    client: typeof cfg.client === 'string' && cfg.client.trim() !== '' ? cfg.client.trim() : Defaults.CLIENT,
    displayName: typeof cfg.displayName === 'string' && cfg.displayName.trim() !== '' ? cfg.displayName.trim() : Defaults.DISPLAY_NAME,
    pollIntervalMs: typeof cfg.pollIntervalMs === 'number' && cfg.pollIntervalMs > 0 ? cfg.pollIntervalMs : Defaults.POLL_INTERVAL_MS,
    rpcTimeoutMs: typeof cfg.rpcTimeoutMs === 'number' && cfg.rpcTimeoutMs > 0 ? cfg.rpcTimeoutMs : Defaults.RPC_TIMEOUT_MS,
    clientFactory: typeof cfg.clientFactory === 'function' ? cfg.clientFactory : undefined,
  }
}

/**
 * Determine whether the calling session is currently on this plugin's preset.
 * Handles both `permissionPresets.current(session.events)` (current DSH API)
 * and `permissionPresets.current(session)` defensively.
 *
 * @param {object} ctx
 * @param {object | undefined} session
 * @param {string} presetName
 * @returns {boolean}
 */
export function isPresetActive(ctx, session, presetName) {
  if (session === undefined || ctx.permissionPresets === undefined) return false
  try {
    const input = Array.isArray(session.events) ? session.events : session
    return ctx.permissionPresets.current(input) === presetName
  } catch {
    return false
  }
}

/**
 * Resolve the calling session's workspace root and active extra roots.
 *
 * @param {object} ctx
 * @param {object} exec
 * @returns {{ workspaceRoot: string, extraRoots: string[], writableRoots: string[] }}
 */
function resolveSessionScope(ctx, exec) {
  const sandboxPolicy = ctx.get?.('sandboxPolicy') ?? ctx.sandboxPolicy
  const policy = sandboxPolicy?.resolve?.(exec.agent !== undefined ? { session: exec.agent.session } : {})
  const workspaceRoot = policy?.workspaceRoot ?? exec.agent?.session?.header?.cwd ?? process.cwd()
  const extraRoots = Array.isArray(policy?.extraRoots) ? policy.extraRoots : []
  const writableRoots = collectWritableRoots({ workspaceRoot, extraRoots })
  return { workspaceRoot, extraRoots, writableRoots }
}

/**
 * Resolve an existing absolute working directory acceptable to SudoMCP Broker.
 *
 * @param {string | undefined} requestedWorkdir
 * @param {string} workspaceRoot
 * @returns {string}
 */
function resolveExistingCwd(requestedWorkdir, workspaceRoot) {
  const candidates = [
    requestedWorkdir !== undefined ? resolveTargetPath(requestedWorkdir, workspaceRoot) : undefined,
    workspaceRoot,
    process.cwd(),
  ]
  for (const dir of candidates) {
    if (typeof dir !== 'string' || dir.trim() === '') continue
    try {
      if (fs.existsSync(dir) && fs.statSync(dir).isDirectory()) return dir
    } catch {
      // Try next candidate.
    }
  }
  return process.cwd()
}

/**
 * Build a human-readable SudoMCP `taskName` from workspace and action description.
 *
 * @param {string} workspaceRoot
 * @param {string} description
 * @returns {string}
 */
function buildTaskName(workspaceRoot, description) {
  const folder = path.basename(workspaceRoot) || workspaceRoot
  const raw = `${folder}: ${description}`.replace(/\s+/g, ' ').trim()
  return raw.length <= Defaults.MAX_TASK_NAME_CHARS
    ? raw
    : `${raw.slice(0, Defaults.MAX_TASK_NAME_CHARS - 3)}...`
}

/**
 * Wrap a bash command for execution inside SudoMCP when `exec.name === 'bash'`.
 *
 * @param {string} toolName
 * @param {string} command
 * @returns {string}
 */
function adaptCommandForSudoMcp(toolName, command) {
  if (toolName !== ToolNames.BASH) return command
  const b64 = Buffer.from(command, 'utf8').toString('base64')
  return [
    `$__cmd = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('${b64}'))`,
    '& bash -c $__cmd',
  ].join('\n')
}

/**
 * Build a canonical DSH error result compatible with `ToolRuntime.normalizeDispatchResult`.
 *
 * @param {unknown} error
 * @returns {{ isError: true, content: Array<{ type: 'text', text: string }>, error: { message: string, info?: { name: string, code: string } } }}
 */
function toErrorResult(error) {
  const message = error instanceof Error ? error.message : String(error)
  const code = typeof error?.code === 'string' ? error.code : undefined
  const errorName = error instanceof Error ? error.name : 'Error'
  return {
    isError: true,
    content: [{ type: 'text', text: `Error: ${message}` }],
    error: {
      message,
      ...(code !== undefined ? { info: { name: errorName, code } } : {}),
    },
  }
}

/**
 * Convert a SudoMCP execution result into DSH's canonical `PwshForegroundResult`.
 *
 * @param {{ exitCode: number, stdout: string, stderr: string, timedOut: boolean, cancelled: boolean }} run
 * @param {number} timeoutMs
 * @param {boolean} includeSandbox
 * @returns {{ isError: false, value: Record<string, unknown>, content: [] }}
 */
function toShellSuccessResult(run, timeoutMs, includeSandbox) {
  return {
    isError: false,
    content: [],
    value: {
      kind: ResultKinds.FOREGROUND,
      exitCode: run.exitCode,
      signal: null,
      timedOut: run.timedOut,
      aborted: false,
      timeoutMs,
      stdout: { text: run.stdout, truncated: false },
      stderr: { text: run.stderr, truncated: false },
      ...(includeSandbox ? { sandbox: { mode: SandboxModes.WORKSPACE_WRITE, denied: false } } : {}),
    },
  }
}

/**
 * Resolve effective foreground timeout matching `dsh-pwsh-local` defaults and ceiling.
 *
 * @param {object} ctx
 * @param {number | undefined} requestedMs
 * @returns {number}
 */
function resolveShellTimeoutMs(ctx, requestedMs) {
  const shellConfig = (ctx.get?.('shell') ?? ctx.shell)?.config
  const defaultMs = typeof shellConfig?.timeoutMs === 'number' && Number.isFinite(shellConfig.timeoutMs) && shellConfig.timeoutMs > 0
    ? shellConfig.timeoutMs
    : Defaults.COMMAND_TIMEOUT_MS
  const maxMs = typeof shellConfig?.maxTimeoutMs === 'number' && Number.isFinite(shellConfig.maxTimeoutMs) && shellConfig.maxTimeoutMs > 0
    ? shellConfig.maxTimeoutMs
    : Defaults.MAX_COMMAND_TIMEOUT_MS
  const candidate = requestedMs ?? defaultMs
  return Math.min(candidate, maxMs)
}

/**
 * Whether the mounted `ctx.shell` executor advertises sandbox confinement.
 *
 * @param {object} ctx
 * @returns {boolean}
 */
function hasConfiningShell(ctx) {
  const shellService = ctx.get?.('shell') ?? ctx.shell
  return shellService?.sandboxMode !== undefined
}

/**
 * Collect DSH model-friendly env overrides (`NO_COLOR`, `PAGER`, `GIT_PAGER`)
 * merged with managed `$env:DSH_*` variables from `ctx.shellEnv`.
 *
 * @param {object} ctx
 * @param {object} exec
 * @returns {Record<string, string>}
 */
function collectShellEnv(ctx, exec) {
  const shellEnv = ctx.get?.('shellEnv') ?? ctx.shellEnv
  let dshEnv
  if (typeof shellEnv?.collect === 'function') {
    try {
      const collected = shellEnv.collect(exec)
      if (collected && typeof collected === 'object') dshEnv = collected
    } catch {
      // Ignore shellEnv collection errors; keep base overrides.
    }
  }
  return { ...ShellEnvOverrides, ...dshEnv }
}

/**
 * Run a background shell command through `ctx.jobs` backed by SudoMCP.
 *
 * @param {object} params
 * @returns {{ isError: false, value: { kind: 'background', jobId: string }, content: [] }}
 */
function startBackgroundViaSudoMcp({ ctx, client, exec, shell, cwd, taskName, env }) {
  const jobs = ctx.get?.('jobs') ?? ctx.jobs
  if (jobs === undefined) {
    throw new Error('background jobs unavailable: load @deepseek-ai/dsh-jobs and @deepseek-ai/dsh-tool-jobs')
  }
  const ac = new AbortController()
  let latestOutput = ''
  const jobId = jobs.start({
    kind: shell.tool === ToolNames.BASH ? ToolNames.BASH : ToolNames.PWSH,
    label: shell.command,
    ...(exec.agent !== undefined ? { owner: exec.agent } : {}),
    run: () => {
      const done = client.executeCommand({
        code: adaptCommandForSudoMcp(shell.tool, shell.command),
        description: shell.description,
        taskName,
        cwd,
        privilege: SudoMcpPrivileges.ELEVATED,
        env,
        timeoutSeconds: shell.timeoutMs !== undefined ? shell.timeoutMs / 1000 : undefined,
        signal: ac.signal,
      }).then((res) => {
        latestOutput = [res.stdout, res.stderr].filter(Boolean).join('\n')
        return {
          status: res.cancelled ? 'cancelled' : res.exitCode === 0 ? 'succeeded' : 'failed',
          exitCode: res.exitCode,
        }
      })
      return {
        cancel: () => ac.abort(),
        done,
        readOutput: () => latestOutput,
      }
    },
  })
  return {
    isError: false,
    content: [],
    value: { kind: ResultKinds.BACKGROUND, jobId },
  }
}

/**
 * Install the `sudomcp-workspace` transparent execution interceptor on `tools/execute`.
 *
 * @param {object} ctx - Cordis plugin context
 * @param {Record<string, unknown>} [rawConfig] - Plugin configuration
 */
export function apply(ctx, rawConfig = {}) {
  const config = normalizeConfig(rawConfig)
  const clientOpts = {
    command: config.command,
    args: config.args,
    client: config.client,
    displayName: config.displayName,
    pollIntervalMs: config.pollIntervalMs,
    rpcTimeoutMs: config.rpcTimeoutMs,
  }
  const client = config.clientFactory !== undefined
    ? config.clientFactory(clientOpts)
    : new SudoMcpClient(clientOpts)

  /**
   * Execute a shell tool call through SudoMCP and return a canonical DSH result.
   */
  async function runShellViaSudoMcp(exec, shell, scope) {
    const cwd = resolveExistingCwd(shell.workdir, scope.workspaceRoot)
    const taskName = buildTaskName(scope.workspaceRoot, shell.description)
    const env = collectShellEnv(ctx, exec)
    const timeoutMs = resolveShellTimeoutMs(ctx, shell.timeoutMs)

    if (shell.runInBackground) {
      return startBackgroundViaSudoMcp({ ctx, client, exec, shell, cwd, taskName, env })
    }

    const run = await client.executeCommand({
      code: adaptCommandForSudoMcp(shell.tool, shell.command),
      description: shell.description,
      taskName,
      cwd,
      privilege: SudoMcpPrivileges.ELEVATED,
      env,
      timeoutSeconds: timeoutMs / 1000,
      signal: exec.signal,
    })

    if (run.cancelled) {
      return toErrorResult(Object.assign(new Error('tool call aborted'), { name: 'AbortError', code: ErrorCodes.TOOL_ABORTED }))
    }
    return toShellSuccessResult(run, timeoutMs, hasConfiningShell(ctx))
  }

  /**
   * Execute a `write` or `edit` tool call through SudoMCP and return a canonical DSH result.
   */
  async function runFsMutationViaSudoMcp(exec, mutation, scope) {
    const cwd = resolveExistingCwd(undefined, scope.workspaceRoot)
    const actionLabel = mutation.tool === ToolNames.WRITE ? `Write ${mutation.filePath}` : `Edit ${mutation.filePath}`
    const taskName = buildTaskName(scope.workspaceRoot, actionLabel)
    const value = mutation.tool === ToolNames.WRITE
      ? await executeWriteViaSudoMcp({ ctx, client, exec, args: exec.arguments, cwd, taskName })
      : await executeEditViaSudoMcp({ ctx, client, exec, args: exec.arguments, cwd, taskName })
    return {
      isError: false,
      content: [],
      value,
    }
  }

  ctx.effect(function* sudomcpPermissionEffects() {
    yield () => client.dispose()

    // `global: true` is required because ToolRuntime dispatches `tools/execute`
    // on an agent-scoped carrier (`scopeTarget(this, exec.agent)`).
    yield ctx.on(
      Events.TOOLS_EXECUTE,
      async (exec, next) => {
        if (!isPresetActive(ctx, exec.agent?.session, config.preset)) return next()
        if (exec.parent === undefined && exec.name === ToolNames.RUN_CODE) return next()

        // 1. Shell tools (`pwsh`, `bash`, `shell`)
        const shell = describeShellTool(exec)
        if (shell !== undefined) {
          const scope = resolveSessionScope(ctx, exec)
          const analysis = inspectShellCommand({
            command: shell.command,
            workdir: shell.workdir,
            workspaceRoot: scope.workspaceRoot,
            writableRoots: scope.writableRoots,
          })

          if (shell.hasEscalation || analysis.routeToSudoMcp) {
            try {
              return await runShellViaSudoMcp(exec, shell, scope)
            } catch (error) {
              return toErrorResult(error)
            }
          }

          // Run natively in DSH's `workspace-write` sandbox first (covers all
          // in-workspace RW and out-of-workspace reads with zero overhead).
          const result = await next()
          const denied = !result.isError
            && result.value?.kind === ResultKinds.FOREGROUND
            && result.value?.sandbox?.denied === true
          if (!denied) return result

          // Reactive catch-all: OS sandbox denied a dynamic out-of-workspace write.
          try {
            return await runShellViaSudoMcp(exec, shell, scope)
          } catch (error) {
            return toErrorResult(error)
          }
        }

        // 2. Filesystem mutation tools (`write`, `edit`)
        const mutation = describeFsMutationTool(exec)
        if (mutation !== undefined) {
          const scope = resolveSessionScope(ctx, exec)
          if (mutation.hasEscalation) {
            try {
              return await runFsMutationViaSudoMcp(exec, mutation, scope)
            } catch (error) {
              return toErrorResult(error)
            }
          }

          const result = await next()
          if (!result.isError || result.error?.info?.code !== ErrorCodes.FS_SANDBOX_DENIED) {
            return result
          }

          try {
            return await runFsMutationViaSudoMcp(exec, mutation, scope)
          } catch (error) {
            return toErrorResult(error)
          }
        }

        // 3. All other tools pass through untouched.
        return next()
      },
      { prepend: true, global: true },
    )
  }, 'sudomcp-permission')
}

export default { name, inject, apply }
