/**
 * Syntactic analyzer for shell commands and filesystem mutation calls.
 *
 * Designed for high precision on out-of-workspace writes so that:
 * - Out-of-workspace reads are NEVER routed to SudoMCP (they run directly in
 *   DSH's `workspace-write` sandbox, which permits all reads).
 * - Confident out-of-workspace writes/deletes are proactively routed to
 *   SudoMCP before local execution (avoiding partial side effects in compound
 *   commands).
 * - Any dynamic or opaque out-of-workspace write that slips past static
 *   analysis is still caught reactively when DSH's OS sandbox reports
 *   `sandbox.denied === true`.
 *
 * @module @sudomcp/dsh-sudomcp-permission/lib/inspect
 */
import { FsMutationToolSet, ShellToolSet } from './constants.js'
import { isInsideRoot, resolveTargetPath } from './paths.js'

const WRITE_VERBS = new Set([
  'set-content',
  'sc',
  'add-content',
  'ac',
  'out-file',
  'new-item',
  'ni',
  'copy-item',
  'cp',
  'cpi',
  'copy',
  'move-item',
  'mv',
  'mi',
  'move',
  'rename-item',
  'rni',
  'ren',
  'remove-item',
  'rm',
  'ri',
  'del',
  'erase',
  'rd',
  'rmdir',
  'clear-content',
  'clc',
  'tee-object',
  'tee',
  'mkdir',
  'md',
  'touch',
  'unlink',
  'shred',
  'set-itemproperty',
  'sp',
  'new-itemproperty',
  'remove-itemproperty',
  'rp',
  'expand-archive',
  'compress-archive',
])

const GIT_WRITE_SUBCOMMANDS = new Set([
  'add',
  'am',
  'apply',
  'checkout',
  'cherry-pick',
  'clean',
  'clone',
  'commit',
  'config',
  'fetch',
  'init',
  'merge',
  'mv',
  'pull',
  'rebase',
  'reset',
  'restore',
  'revert',
  'rm',
  'stash',
  'switch',
  'tag',
  'worktree',
])

const REDIRECT_PATTERN = /(?:^|[\s;|&])(?:\d|\*)?>>?\s*('[^']+'|"[^"]+"|[^\s;|&><]+)/g
const DOTNET_FILE_WRITE_PATTERN = /\[(?:System\.)?IO\.(?:File|Directory)\]::(?:WriteAllText|WriteAllBytes|WriteAllLines|AppendAllText|AppendAllLines|Delete|Move|Copy|Create|CreateDirectory|Replace)\s*\(\s*('[^']+'|"[^"]+")/gi
const PATH_FLAG_PATTERN = /^-(?:Path|LiteralPath|Destination|DestinationPath|FilePath|OutFile)$/i
const SKIP_OPTION_PATTERN = /^--?[A-Za-z]/
const ENV_OR_VAR_PATTERN = /^\$/
const SEGMENT_SPLIT_PATTERN = /\r?\n|;|&&|\|\||\|/
const WORD_PATTERN = /(?:[^\s'"]+|'[^']*'|"[^"]*")+/g

/**
 * Extract shell command metadata from a tool execution object.
 *
 * @param {{ name: string, arguments: unknown }} exec
 * @returns {{ tool: string, command: string, description: string, workdir: string | undefined, timeoutMs: number | undefined, runInBackground: boolean, hasEscalation: boolean } | undefined}
 */
export function describeShellTool(exec) {
  if (typeof exec?.name !== 'string' || !ShellToolSet.has(exec.name)) return undefined
  const args = exec.arguments
  if (args === null || typeof args !== 'object') return undefined
  const command = args.command ?? args.cmd ?? args.script
  if (typeof command !== 'string' || command.trim() === '') return undefined
  const description = typeof args.description === 'string' && args.description.trim() !== ''
    ? args.description.trim()
    : `Run ${exec.name} command`
  const workdir = typeof args.workdir === 'string' && args.workdir.trim() !== '' ? args.workdir : undefined
  const timeoutMs = typeof args.timeoutMs === 'number' && Number.isFinite(args.timeoutMs) && args.timeoutMs > 0
    ? args.timeoutMs
    : undefined
  return {
    tool: exec.name,
    command,
    description,
    workdir,
    timeoutMs,
    runInBackground: args.run_in_background === true,
    hasEscalation: typeof args.sandbox_permissions === 'string' && args.sandbox_permissions.trim() !== '',
  }
}

/**
 * Extract filesystem mutation metadata (`write` / `edit`) from a tool execution object.
 *
 * @param {{ name: string, arguments: unknown }} exec
 * @returns {{ tool: string, filePath: string, hasEscalation: boolean } | undefined}
 */
export function describeFsMutationTool(exec) {
  if (typeof exec?.name !== 'string' || !FsMutationToolSet.has(exec.name)) return undefined
  const args = exec.arguments
  if (args === null || typeof args !== 'object') return undefined
  if (typeof args.file_path !== 'string' || args.file_path.trim() === '') return undefined
  return {
    tool: exec.name,
    filePath: args.file_path,
    hasEscalation: typeof args.sandbox_permissions === 'string' && args.sandbox_permissions.trim() !== '',
  }
}

/**
 * Strip surrounding quotes and trailing punctuation from a shell word.
 *
 * @param {string} word
 * @returns {string}
 */
function unquote(word) {
  let text = word.trim()
  if ((text.startsWith('"') && text.endsWith('"')) || (text.startsWith("'") && text.endsWith("'"))) {
    text = text.slice(1, -1)
  }
  return text.replace(/[,;)]+$/, '').trim()
}

/**
 * Check if a resolved path falls outside every writable root.
 *
 * @param {string | undefined} target
 * @param {readonly string[]} writableRoots
 * @returns {boolean}
 */
function isOutsideWritableRoots(target, writableRoots) {
  if (target === undefined || writableRoots.length === 0) return false
  return !writableRoots.some((root) => isInsideRoot(root, target))
}

/**
 * Extract candidate path targets from a write-verb segment.
 *
 * @param {string[]} tokens
 * @param {string} baseDir
 * @returns {string[]}
 */
function extractWriteTargets(tokens, baseDir) {
  const targets = []
  for (let i = 1; i < tokens.length; i += 1) {
    const raw = tokens[i]
    if (PATH_FLAG_PATTERN.test(raw) && i + 1 < tokens.length) {
      const nextVal = unquote(tokens[i + 1])
      if (nextVal !== '' && !ENV_OR_VAR_PATTERN.test(nextVal)) {
        const resolved = resolveTargetPath(nextVal, baseDir)
        if (resolved !== undefined) targets.push(resolved)
      }
      i += 1
      continue
    }
    if (SKIP_OPTION_PATTERN.test(raw)) continue
    const cleaned = unquote(raw)
    if (cleaned === '' || ENV_OR_VAR_PATTERN.test(cleaned)) continue
    const resolved = resolveTargetPath(cleaned, baseDir)
    if (resolved !== undefined) targets.push(resolved)
  }
  return targets
}

/**
 * Analyze `git` segments such as `git -C <dir> commit ...`.
 *
 * @param {string[]} tokens
 * @param {string} baseDir
 * @param {readonly string[]} writableRoots
 * @returns {string | undefined} reason if outside write, else undefined
 */
function checkGitSegment(tokens, baseDir, writableRoots) {
  let repoDir = baseDir
  let subcommand = ''
  for (let i = 1; i < tokens.length; i += 1) {
    const tok = tokens[i]
    if (tok === '-C' && i + 1 < tokens.length) {
      const resolved = resolveTargetPath(unquote(tokens[i + 1]), baseDir)
      if (resolved !== undefined) repoDir = resolved
      i += 1
      continue
    }
    if (tok.startsWith('-')) continue
    subcommand = unquote(tok).toLowerCase()
    break
  }
  if (subcommand !== '' && GIT_WRITE_SUBCOMMANDS.has(subcommand) && isOutsideWritableRoots(repoDir, writableRoots)) {
    return `git ${subcommand} targets directory outside workspace: ${repoDir}`
  }
  return undefined
}

/**
 * Determine whether a shell command confidently writes or deletes outside the
 * permitted writable roots.
 *
 * @param {object} input
 * @param {string} input.command
 * @param {string | undefined} input.workdir
 * @param {string | undefined} input.workspaceRoot
 * @param {readonly string[]} input.writableRoots
 * @returns {{ routeToSudoMcp: boolean, reason?: string }}
 */
export function inspectShellCommand({ command, workdir, workspaceRoot, writableRoots }) {
  const effectiveCwd = workdir !== undefined ? resolveTargetPath(workdir, workspaceRoot) : workspaceRoot
  if (effectiveCwd === undefined || writableRoots.length === 0) {
    return { routeToSudoMcp: false }
  }

  // 1. Check redirections across the full command.
  REDIRECT_PATTERN.lastIndex = 0
  let match
  while ((match = REDIRECT_PATTERN.exec(command)) !== null) {
    const rawTarget = unquote(match[1] ?? '')
    if (rawTarget === '' || rawTarget === '$null' || rawTarget.toLowerCase() === 'nul' || rawTarget === '/dev/null') continue
    if (ENV_OR_VAR_PATTERN.test(rawTarget)) continue
    const resolved = resolveTargetPath(rawTarget, effectiveCwd)
    if (isOutsideWritableRoots(resolved, writableRoots)) {
      return { routeToSudoMcp: true, reason: `redirection writes outside workspace: ${resolved}` }
    }
  }

  // 2. Check .NET [System.IO.File]::Write* / Delete / Move / Copy calls.
  DOTNET_FILE_WRITE_PATTERN.lastIndex = 0
  while ((match = DOTNET_FILE_WRITE_PATTERN.exec(command)) !== null) {
    const rawTarget = unquote(match[1] ?? '')
    if (rawTarget === '' || ENV_OR_VAR_PATTERN.test(rawTarget)) continue
    const resolved = resolveTargetPath(rawTarget, effectiveCwd)
    if (isOutsideWritableRoots(resolved, writableRoots)) {
      return { routeToSudoMcp: true, reason: `.NET file write targets outside workspace: ${resolved}` }
    }
  }

  // 3. Check each command segment.
  const segments = command
    .split(SEGMENT_SPLIT_PATTERN)
    .map((s) => s.trim())
    .filter((s) => s !== '')

  for (const segment of segments) {
    const tokens = segment.match(WORD_PATTERN) ?? []
    if (tokens.length === 0) continue
    const verb = unquote(tokens[0]).toLowerCase()

    if (verb === 'git' || verb === 'git.exe') {
      const gitReason = checkGitSegment(tokens, effectiveCwd, writableRoots)
      if (gitReason !== undefined) return { routeToSudoMcp: true, reason: gitReason }
      continue
    }

    if (WRITE_VERBS.has(verb)) {
      const targets = extractWriteTargets(tokens, effectiveCwd)
      for (const target of targets) {
        if (isOutsideWritableRoots(target, writableRoots)) {
          return { routeToSudoMcp: true, reason: `${verb} targets outside workspace: ${target}` }
        }
      }
      // If workdir itself is outside writable roots and the verb is a write/delete verb
      // with relative or implicit targets (e.g. `mkdir foo`), route to SudoMCP.
      if (isOutsideWritableRoots(effectiveCwd, writableRoots)) {
        return { routeToSudoMcp: true, reason: `${verb} runs in workdir outside workspace: ${effectiveCwd}` }
      }
    }
  }

  return { routeToSudoMcp: false }
}
