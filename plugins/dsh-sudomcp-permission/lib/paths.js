/**
 * Path normalization, containment checks, and writable-root resolution
 * matching DSH's `workspace-write` boundary.
 *
 * @module @sudomcp/dsh-sudomcp-permission/lib/paths
 */
import os from 'node:os'
import path from 'node:path'

const WIN_DRIVE_PATTERN = /^[A-Za-z]:[\\/]/
const WIN_UNC_PATTERN = /^\\\\/

/**
 * Detect whether a path string uses Windows drive or UNC semantics.
 *
 * @param {string} value
 * @returns {boolean}
 */
export function isWindowsPath(value) {
  return WIN_DRIVE_PATTERN.test(value) || WIN_UNC_PATTERN.test(value)
}

/**
 * Normalize a path for case-insensitive Windows or case-sensitive POSIX comparison.
 *
 * @param {string} raw
 * @returns {string}
 */
export function normalizePath(raw) {
  if (typeof raw !== 'string') return ''
  const trimmed = raw.trim()
  if (trimmed === '') return ''
  if (isWindowsPath(trimmed) || process.platform === 'win32') {
    const resolved = path.win32.resolve(trimmed.replace(/\//g, '\\'))
    const stripped = resolved.replace(/[\\]+$/, '')
    const rootFixed = /^[A-Za-z]:$/.test(stripped) ? `${stripped}\\` : stripped
    return rootFixed.toLowerCase()
  }
  const resolved = path.posix.resolve(trimmed)
  return resolved === '/' ? '/' : resolved.replace(/\/+$/, '')
}

/**
 * Resolve a possibly relative path against a base directory.
 *
 * @param {string} candidate
 * @param {string | undefined} baseDir
 * @returns {string | undefined}
 */
export function resolveTargetPath(candidate, baseDir) {
  if (typeof candidate !== 'string') return undefined
  const trimmed = candidate.trim()
  if (trimmed === '') return undefined
  if (isWindowsPath(trimmed)) return path.win32.resolve(trimmed.replace(/\//g, '\\'))
  if (trimmed.startsWith('/')) return path.posix.resolve(trimmed)
  if (typeof baseDir !== 'string' || baseDir.trim() === '') return undefined
  if (isWindowsPath(baseDir) || process.platform === 'win32') {
    return path.win32.resolve(baseDir.replace(/\//g, '\\'), trimmed.replace(/\//g, '\\'))
  }
  return path.posix.resolve(baseDir, trimmed)
}

/**
 * Check whether `target` is equal to or nested inside `root`.
 *
 * @param {string} root
 * @param {string} target
 * @returns {boolean}
 */
export function isInsideRoot(root, target) {
  const normRoot = normalizePath(root)
  const normTarget = normalizePath(target)
  if (normRoot === '' || normTarget === '') return false
  if (normRoot === normTarget) return true
  const sep = isWindowsPath(normRoot) || process.platform === 'win32' ? '\\' : '/'
  const prefix = normRoot.endsWith(sep) ? normRoot : `${normRoot}${sep}`
  return normTarget.startsWith(prefix)
}

/**
 * Collect the writable root directories permitted in `workspace-write` mode:
 * the session workspace, any active session extra roots, and platform temp dirs.
 *
 * @param {object} options
 * @param {string | undefined} options.workspaceRoot
 * @param {readonly string[] | undefined} [options.extraRoots]
 * @param {NodeJS.ProcessEnv} [options.env]
 * @returns {string[]}
 */
export function collectWritableRoots({ workspaceRoot, extraRoots = [], env = process.env } = {}) {
  const roots = []
  const push = (value) => {
    if (typeof value !== 'string' || value.trim() === '') return
    const norm = normalizePath(value)
    if (norm === '') return
    if (!roots.some((existing) => normalizePath(existing) === norm)) {
      roots.push(value)
    }
  }
  push(workspaceRoot)
  for (const extra of extraRoots) push(extra)
  push(env.TMPDIR)
  push(env.TEMP)
  push(env.TMP)
  push(os.tmpdir())
  return roots
}
