/**
 * Centralized string keys, protocol vocabularies, and defaults for the
 * DeepSeek Harness SudoMCP permission plugin.
 *
 * @module @sudomcp/dsh-sudomcp-permission/lib/constants
 */

export const PluginMeta = Object.freeze({
  NAME: 'sudomcp-permission',
  VERSION: '0.1.0',
  CLIENT_NAME: 'dsh-sudomcp-permission',
  PROTOCOL_VERSION: '2025-06-18',
})

export const PresetNames = Object.freeze({
  SUDOMCP_WORKSPACE: 'sudomcp-workspace',
})

export const SandboxModes = Object.freeze({
  READ_ONLY: 'read-only',
  WORKSPACE_WRITE: 'workspace-write',
  DANGER_FULL_ACCESS: 'danger-full-access',
})

export const ToolNames = Object.freeze({
  PWSH: 'pwsh',
  BASH: 'bash',
  SHELL: 'shell',
  WRITE: 'write',
  EDIT: 'edit',
  RUN_CODE: 'run_code',
})

export const ShellToolSet = new Set([
  ToolNames.PWSH,
  ToolNames.BASH,
  ToolNames.SHELL,
])

export const FsMutationToolSet = new Set([
  ToolNames.WRITE,
  ToolNames.EDIT,
])

export const Events = Object.freeze({
  TOOLS_EXECUTE: 'tools/execute',
  FS_WRITE_INTENT: 'fs/write-intent',
  FS_EDIT_INTENT: 'fs/edit-intent',
  FS_OBSERVED: 'fs/observed',
})

export const ErrorCodes = Object.freeze({
  FS_SANDBOX_DENIED: 'FS_SANDBOX_DENIED',
  FS_ALREADY_EXISTS: 'FS_ALREADY_EXISTS',
  FS_NOT_OBSERVED: 'FS_NOT_OBSERVED',
  FS_EDIT_NOT_FOUND: 'FS_EDIT_NOT_FOUND',
  FS_EDIT_AMBIGUOUS: 'FS_EDIT_AMBIGUOUS',
  TOOL_ABORTED: 'ABORTED',
  SUDOMCP_REJECTED: 'SUDOMCP_REJECTED',
  SUDOMCP_UNAVAILABLE: 'SUDOMCP_UNAVAILABLE',
})

export const McpMethods = Object.freeze({
  INITIALIZE: 'initialize',
  TOOLS_LIST: 'tools/list',
  TOOLS_CALL: 'tools/call',
  PING: 'ping',
})

export const SudoMcpTools = Object.freeze({
  RUN: 'run',
  STATUS: 'status',
  OUTPUT: 'output',
  CANCEL: 'cancel',
  GRANTS: 'grants',
})

export const SudoMcpPrivileges = Object.freeze({
  NORMAL: 'normal',
  ELEVATED: 'elevated',
})

export const SudoMcpStates = Object.freeze({
  NEEDS_APPROVAL: 'needsApproval',
  NEEDS_SESSION: 'needsSession',
  QUEUED: 'queued',
  RUNNING: 'running',
  SUCCEEDED: 'succeeded',
  FAILED: 'failed',
  CANCELLED: 'cancelled',
  REJECTED: 'rejected',
  EXPIRED: 'expired',
  OUTCOME_UNKNOWN: 'outcomeUnknown',
})

export const TerminalSudoMcpStates = new Set([
  SudoMcpStates.SUCCEEDED,
  SudoMcpStates.FAILED,
  SudoMcpStates.CANCELLED,
  SudoMcpStates.REJECTED,
  SudoMcpStates.EXPIRED,
  SudoMcpStates.OUTCOME_UNKNOWN,
])

export const ShellEnvOverrides = Object.freeze({
  NO_COLOR: '1',
  PAGER: 'cat',
  GIT_PAGER: 'cat',
})

export const Defaults = Object.freeze({
  PRESET: PresetNames.SUDOMCP_WORKSPACE,
  COMMAND: 'C:/Program Files/SudoMCP/SudoMcp.Host.exe',
  CLIENT: 'dsh',
  DISPLAY_NAME: 'DeepSeek Harness',
  POLL_INTERVAL_MS: 200,
  RPC_TIMEOUT_MS: 30_000,
  COMMAND_TIMEOUT_MS: 120_000,
  MAX_COMMAND_TIMEOUT_MS: 600_000,
  MAX_DESCRIPTION_CHARS: 1000,
  MAX_TASK_NAME_CHARS: 200,
})

export const ResultKinds = Object.freeze({
  FOREGROUND: 'foreground',
  BACKGROUND: 'background',
})

export const FsOperations = Object.freeze({
  CREATE: 'create',
  UPDATE: 'update',
})

export const WriteIntents = Object.freeze({
  CREATE_IF_ABSENT: 'createIfAbsent',
})
