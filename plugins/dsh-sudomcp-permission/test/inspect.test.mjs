import assert from 'node:assert/strict'
import test from 'node:test'
import { inspectShellCommand } from '../lib/inspect.js'
import { collectWritableRoots, isInsideRoot, normalizePath } from '../lib/paths.js'

const WORKSPACE = 'H:\\Documents\\Work\\ProjectA'
const ROOTS = collectWritableRoots({
  workspaceRoot: WORKSPACE,
  extraRoots: ['D:\\GrantedDir'],
  env: { TEMP: 'C:\\Users\\tester\\AppData\\Local\\Temp' },
})

test('isInsideRoot handles Windows case, slashes, and sibling prefix boundaries', () => {
  assert.equal(isInsideRoot('H:\\Work\\App', 'h:/work/app/src/index.js'), true)
  assert.equal(isInsideRoot('H:\\Work\\App', 'H:\\Work\\App'), true)
  assert.equal(isInsideRoot('H:\\Work\\App', 'H:\\Work\\App2\\file.txt'), false)
  assert.equal(normalizePath('C:/Users/Test/'), 'c:\\users\\test')
})

test('out-of-workspace reads are never routed to SudoMCP', () => {
  const reads = [
    'Get-Content D:\\Outside\\notes.txt',
    'Get-ChildItem C:\\Users\\74756\\.dsh -Recurse',
    'Select-String -Path D:\\Logs\\app.log -Pattern "ERR"',
    'Test-Path E:\\Archive\\data.json',
    'git -C D:\\OtherRepo status',
    'git -C D:\\OtherRepo log -n 5',
    'cat D:\\Outside\\readme.md',
  ]
  for (const command of reads) {
    const res = inspectShellCommand({
      command,
      workdir: undefined,
      workspaceRoot: WORKSPACE,
      writableRoots: ROOTS,
    })
    assert.equal(res.routeToSudoMcp, false, `expected read command not to route: ${command}`)
  }
})

test('in-workspace, extra-root, and temp writes stay in DSH sandbox', () => {
  const localWrites = [
    'Set-Content .\\foo.txt "hello"',
    'echo "ok" > H:\\Documents\\Work\\ProjectA\\out.txt',
    'mkdir sub\\nested',
    'Set-Content D:\\GrantedDir\\ok.txt "granted"',
    'Set-Content C:\\Users\\tester\\AppData\\Local\\Temp\\scratch.txt "tmp"',
    'git commit -m "local commit"',
  ]
  for (const command of localWrites) {
    const res = inspectShellCommand({
      command,
      workdir: undefined,
      workspaceRoot: WORKSPACE,
      writableRoots: ROOTS,
    })
    assert.equal(res.routeToSudoMcp, false, `expected local write not to route: ${command}`)
  }
})

test('confident out-of-workspace writes and deletes proactively route to SudoMCP', () => {
  const outsideWrites = [
    'Set-Content D:\\Outside\\foo.txt "hello"',
    'Add-Content -Path "C:\\ProgramData\\app.log" -Value "line"',
    'echo "hi" > D:\\Outside\\out.txt',
    'echo "hi" >> ..\\..\\Outside\\out.txt',
    'Remove-Item D:\\Outside\\old.txt -Force',
    'Copy-Item .\\a.txt D:\\Outside\\a.txt',
    'New-Item -ItemType Directory D:\\Outside\\NewFolder',
    '[System.IO.File]::WriteAllText("D:\\Outside\\x.txt", "data")',
    'git -C D:\\OtherRepo commit -m "update"',
    'New-Item .\\local.txt; Set-Content D:\\Outside\\second.txt "compound"',
  ]
  for (const command of outsideWrites) {
    const res = inspectShellCommand({
      command,
      workdir: undefined,
      workspaceRoot: WORKSPACE,
      writableRoots: ROOTS,
    })
    assert.equal(res.routeToSudoMcp, true, `expected outside write to route: ${command}`)
  }
})

test('write verb with workdir outside workspace routes to SudoMCP, read verb does not', () => {
  const writeRes = inspectShellCommand({
    command: 'mkdir newdir',
    workdir: 'D:\\Outside',
    workspaceRoot: WORKSPACE,
    writableRoots: ROOTS,
  })
  assert.equal(writeRes.routeToSudoMcp, true)

  const readRes = inspectShellCommand({
    command: 'Get-ChildItem',
    workdir: 'D:\\Outside',
    workspaceRoot: WORKSPACE,
    writableRoots: ROOTS,
  })
  assert.equal(readRes.routeToSudoMcp, false)
})
