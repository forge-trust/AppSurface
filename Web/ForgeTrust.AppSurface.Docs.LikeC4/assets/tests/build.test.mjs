import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { spawnSync } from 'node:child_process'
import { mkdtemp, mkdir, readFile, rm, symlink, utimes, writeFile } from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import {
  acquireDirectoryLock,
  computeInputHash,
  currentManifestIsValid,
  isToolchainReady,
  listWorkspaceFiles,
  ownerIsStale,
  removeIncompleteToolchain,
  resolveNpmInvocation,
  verifyToolchainVersions,
} from '../scripts/build.mjs'

const deadProcessId = 2_000_000_000
const { dependencies: directDependencies } = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'))

async function temporaryDirectory(t) {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'appsurface-likec4-test-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  return directory
}

async function writeLockOwner(lockDirectory, { host = os.hostname(), pid = deadProcessId } = {}) {
  await mkdir(lockDirectory, { recursive: true })
  const token = `test-${Math.random()}`
  await writeFile(path.join(lockDirectory, 'owner.json'), JSON.stringify({
    token,
    pid,
    host,
    startedUtc: new Date().toISOString(),
  }))
  return token
}

async function writeToolchainFixture(directory, toolchainHash, versionOverrides = {}) {
  await mkdir(directory, { recursive: true })
  await writeFile(path.join(directory, '.appsurface-likec4-ready.json'), JSON.stringify({ toolchainHash }))
  for (const [name, declaredVersion] of Object.entries(directDependencies)) {
    const packageDirectory = path.join(directory, 'node_modules', name)
    await mkdir(packageDirectory, { recursive: true })
    const version = Object.hasOwn(versionOverrides, name) ? versionOverrides[name] : declaredVersion
    await writeFile(path.join(packageDirectory, 'package.json'), JSON.stringify({ version }))
  }
  const cliDirectory = path.join(directory, 'node_modules', 'likec4', 'bin')
  await mkdir(cliDirectory, { recursive: true })
  await writeFile(path.join(cliDirectory, 'likec4.mjs'), '')
}

test('runs the CLI entry point when invoked through a directory alias', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const assetsAlias = path.join(root, 'assets')
  await symlink(new URL('../', import.meta.url), assetsAlias, 'dir')
  const result = spawnSync(process.execPath, [path.join(assetsAlias, 'scripts', 'build.mjs')], { encoding: 'utf8' })

  assert.equal(result.status, 1)
  assert.match(result.stderr, /Expected --request <path>/)
})

test('runs the npm JavaScript entry for a Windows launcher found on PATH', async t => {
  const root = await temporaryDirectory(t)
  const npmDirectory = path.join(root, 'npm tools')
  const cliPath = path.join(npmDirectory, 'node_modules', 'npm', 'bin', 'npm-cli.js')
  await mkdir(path.dirname(cliPath), { recursive: true })
  await writeFile(cliPath, "process.stdout.write('11.16.0')")

  const npm = await resolveNpmInvocation({ npmPath: 'npm', projectDirectory: root }, {
    platform: 'win32',
    searchPath: [path.join(root, 'missing'), `"${npmDirectory}"`].join(path.delimiter),
  })
  const result = spawnSync(npm.executable, [...npm.prefix, '--version'], { encoding: 'utf8' })

  assert.equal(npm.executable, process.execPath)
  assert.deepEqual(npm.prefix, [cliPath])
  assert.equal(result.status, 0)
  assert.equal(result.stdout, '11.16.0')
})

test('resolves a configured Windows npm shim relative to the consuming project', async t => {
  const root = await temporaryDirectory(t)
  const npmDirectory = path.join('npm tools', 'installation')
  const cliPath = path.join(root, npmDirectory, 'node_modules', 'npm', 'bin', 'npm-cli.js')
  await mkdir(path.dirname(cliPath), { recursive: true })
  await writeFile(cliPath, '')

  const npm = await resolveNpmInvocation({
    npmPath: path.join(npmDirectory, 'npm.cmd'),
    projectDirectory: root,
  }, { platform: 'win32', searchPath: '' })

  assert.deepEqual(npm, { executable: process.execPath, prefix: [cliPath] })
})

test('accepts a direct npm JavaScript path or a native npm executable', async t => {
  const root = await temporaryDirectory(t)
  const script = await resolveNpmInvocation({ npmPath: 'npm-cli.js', projectDirectory: root }, { platform: 'win32' })
  const executable = await resolveNpmInvocation({ npmPath: 'npm.exe', projectDirectory: root }, { platform: 'win32' })

  assert.deepEqual(script, { executable: process.execPath, prefix: [path.join(root, 'npm-cli.js')] })
  assert.deepEqual(executable, { executable: 'npm.exe', prefix: [] })
})

test('launches a relative native npm path from the consuming project', async t => {
  const workingDirectory = await temporaryDirectory(t)
  const projectDirectory = path.dirname(process.execPath)
  const npmPath = '.' + path.sep + path.basename(process.execPath)
  const npm = await resolveNpmInvocation({ npmPath, projectDirectory })
  const result = spawnSync(npm.executable, [...npm.prefix, '--version'], {
    cwd: workingDirectory,
    encoding: 'utf8',
  })

  assert.deepEqual(npm, { executable: path.resolve(projectDirectory, npmPath), prefix: [] })
  assert.equal(result.error, undefined)
  assert.equal(result.status, 0, result.stderr)
  assert.equal(result.stdout.trim(), 'v' + process.versions.node)

  const absolute = await resolveNpmInvocation({ npmPath: process.execPath, projectDirectory })
  assert.deepEqual(absolute, { executable: process.execPath, prefix: [] })
})

test('reports how to configure npm when a Windows shim has no JavaScript entry', async t => {
  const root = await temporaryDirectory(t)

  await assert.rejects(resolveNpmInvocation({
    npmPath: path.join(root, 'npm.cmd'),
    projectDirectory: root,
  }, { platform: 'win32' }), /Set AppSurfaceDocsLikeC4NpmPath to npm-cli\.js/)
})

test('reclaims a stale local build lock and allows the next owner to release it', async t => {
  const root = await temporaryDirectory(t)
  const lockDirectory = path.join(root, 'build.lock')
  await writeLockOwner(lockDirectory)

  const release = await acquireDirectoryLock(lockDirectory)
  try {
    const owner = JSON.parse(await readFile(path.join(lockDirectory, 'owner.json'), 'utf8'))
    assert.equal(owner.pid, process.pid)
    assert.equal(await ownerIsStale(lockDirectory), false)
  } finally {
    await release()
  }

  await assert.rejects(readFile(path.join(lockDirectory, 'owner.json'), 'utf8'), { code: 'ENOENT' })
})

test('reclaims a crashed recovery lock before reclaiming the stale build lock', async t => {
  const root = await temporaryDirectory(t)
  const lockDirectory = path.join(root, 'build.lock')
  await writeLockOwner(lockDirectory)
  await writeLockOwner(`${lockDirectory}.recovery`)

  const release = await acquireDirectoryLock(lockDirectory)
  try {
    const owner = JSON.parse(await readFile(path.join(lockDirectory, 'owner.json'), 'utf8'))
    assert.equal(owner.pid, process.pid)
  } finally {
    await release()
  }
})

test('rejects a lock owned by a different host instead of waiting on shared cache state', async t => {
  const root = await temporaryDirectory(t)
  const lockDirectory = path.join(root, 'build.lock')
  await writeLockOwner(lockDirectory, { host: `${os.hostname()}-other` })

  await assert.rejects(acquireDirectoryLock(lockDirectory), /must use host-local storage/)
})

test('reclaims a same-host lock whose heartbeat is stale even when its PID has been reused', async t => {
  const root = await temporaryDirectory(t)
  const lockDirectory = path.join(root, 'build.lock')
  const previousToken = await writeLockOwner(lockDirectory, { pid: process.pid })
  const oldTime = new Date(Date.now() - 15 * 60 * 1000)
  await utimes(path.join(lockDirectory, 'owner.json'), oldTime, oldTime)

  const release = await acquireDirectoryLock(lockDirectory)
  try {
    const owner = JSON.parse(await readFile(path.join(lockDirectory, 'owner.json'), 'utf8'))
    assert.equal(owner.pid, process.pid)
    assert.notEqual(owner.token, previousToken)
  } finally {
    await release()
  }
})

test('propagates toolchain readiness I/O errors instead of displacing an active toolchain', async t => {
  const root = await temporaryDirectory(t)
  const toolchainHash = 'a'.repeat(64)
  const toolchainDirectory = path.join(root, 'toolchain')
  await writeToolchainFixture(toolchainDirectory, toolchainHash)
  const packageManifest = path.join(toolchainDirectory, 'node_modules', 'esbuild', 'package.json')
  await rm(packageManifest)
  await mkdir(packageManifest)

  await assert.rejects(isToolchainReady(toolchainDirectory, toolchainHash, directDependencies), { code: 'EISDIR' })
})

test('preserves a matching immutable toolchain generation when validation fails', async t => {
  const root = await temporaryDirectory(t)
  const toolchainHash = 'b'.repeat(64)
  const toolchainDirectory = path.join(root, 'toolchain')
  await mkdir(toolchainDirectory)
  await writeFile(path.join(toolchainDirectory, '.appsurface-likec4-ready.json'), JSON.stringify({ toolchainHash }))

  await assert.rejects(removeIncompleteToolchain(toolchainDirectory, toolchainHash), /left in place/)
  assert.equal(await readFile(path.join(toolchainDirectory, '.appsurface-likec4-ready.json'), 'utf8').then(Boolean), true)
})

test('accepts a toolchain that matches the package manifest and contains the LikeC4 entry', async t => {
  const root = await temporaryDirectory(t)
  const toolchainHash = 'c'.repeat(64)
  const toolchainDirectory = path.join(root, 'toolchain')
  await writeToolchainFixture(toolchainDirectory, toolchainHash)

  assert.equal(await isToolchainReady(toolchainDirectory, toolchainHash, directDependencies), true)
  assert.equal(await verifyToolchainVersions(toolchainDirectory, directDependencies), true)
})

test('reports exact installed dependency mismatches while rejecting a warm toolchain', async t => {
  const root = await temporaryDirectory(t)
  const toolchainHash = 'd'.repeat(64)
  const toolchainDirectory = path.join(root, 'toolchain')
  await writeToolchainFixture(toolchainDirectory, toolchainHash, { esbuild: '0.0.0' })

  assert.equal(await isToolchainReady(toolchainDirectory, toolchainHash, directDependencies), false)

  const diagnostics = []
  const originalConsoleError = console.error
  console.error = message => diagnostics.push(message)
  try {
    assert.equal(await verifyToolchainVersions(toolchainDirectory, directDependencies), false)
  } finally {
    console.error = originalConsoleError
  }

  assert.deepEqual(diagnostics, [`Expected esbuild@${directDependencies.esbuild}, found 0.0.0.`])
})

test('reports a missing LikeC4 CLI entry while rejecting a warm toolchain', async t => {
  const root = await temporaryDirectory(t)
  const toolchainHash = 'e'.repeat(64)
  const toolchainDirectory = path.join(root, 'toolchain')
  await writeToolchainFixture(toolchainDirectory, toolchainHash)
  const cliEntryPath = path.join(toolchainDirectory, 'node_modules', 'likec4', 'bin', 'likec4.mjs')
  await rm(cliEntryPath)

  assert.equal(await isToolchainReady(toolchainDirectory, toolchainHash, directDependencies), false)

  const diagnostics = []
  const originalConsoleError = console.error
  console.error = message => diagnostics.push(message)
  try {
    assert.equal(await verifyToolchainVersions(toolchainDirectory, directDependencies), false)
  } finally {
    console.error = originalConsoleError
  }

  assert.deepEqual(diagnostics, [`LikeC4 CLI entry is missing at '${cliEntryPath}'.`])
})

test('rejects incomplete cached project metadata for otherwise current inputs', async t => {
  const root = await temporaryDirectory(t)
  const manifestPath = path.join(root, 'manifest.json')
  const generationVersion = 'g-test-generation'
  const assetBytes = Buffer.from('viewer bundle')
  const assetPath = path.join(root, 'generations', generationVersion, 'assets', `${generationVersion}.js`)
  await mkdir(path.dirname(assetPath), { recursive: true })
  await writeFile(assetPath, assetBytes)

  const inputHash = 'a'.repeat(64)
  const toolchainHash = 'b'.repeat(64)
  const request = {
    packageVersion: '1.2.3',
    projects: [{ name: 'first-model' }, { name: 'second-model' }],
  }
  const makeProject = name => ({
    name,
    project: null,
    projectId: name,
    assetId: generationVersion,
    views: [{ id: 'home', title: 'Home', type: 'element', variant: null }],
  })
  const manifest = {
    schemaVersion: 1,
    packageId: 'ForgeTrust.AppSurface.Docs.LikeC4',
    packageVersion: request.packageVersion,
    generationVersion,
    inputHash,
    toolchainHash,
    generationDirectory: `generations/${generationVersion}`,
    projects: request.projects.map(project => makeProject(project.name)),
    files: [{
      assetId: generationVersion,
      path: `assets/${generationVersion}.js`,
      sha256: createHash('sha256').update(assetBytes).digest('hex'),
      size: assetBytes.length,
    }],
  }

  await writeFile(manifestPath, JSON.stringify(manifest))
  assert.equal(await currentManifestIsValid(manifestPath, request, inputHash, toolchainHash), true)

  await writeFile(manifestPath, JSON.stringify({ ...manifest, schemaVersion: 2 }))
  assert.equal(await currentManifestIsValid(manifestPath, request, inputHash, toolchainHash), false)

  const incompleteProjects = [
    { description: 'empty project list', projects: [] },
    { description: 'missing requested project', projects: [manifest.projects[0]] },
    {
      description: 'unexpected project key',
      projects: [manifest.projects[0], { ...manifest.projects[1], name: 'unexpected-model' }],
    },
    {
      description: 'duplicate project key',
      projects: [manifest.projects[0], { ...manifest.projects[0] }],
    },
    {
      description: 'wrong bundled asset',
      projects: [manifest.projects[0], { ...manifest.projects[1], assetId: 'g-other-generation' }],
    },
    {
      description: 'empty view list',
      projects: [manifest.projects[0], { ...manifest.projects[1], views: [] }],
    },
    {
      description: 'unusable view metadata',
      projects: [manifest.projects[0], {
        ...manifest.projects[1],
        views: [{ id: ' ', title: 'Home', type: 'element', variant: null }],
      }],
    },
    {
      description: 'duplicate view key',
      projects: [manifest.projects[0], {
        ...manifest.projects[1],
        views: [...manifest.projects[1].views, { ...manifest.projects[1].views[0] }],
      }],
    },
  ]

  for (const { description, projects } of incompleteProjects) {
    await writeFile(manifestPath, JSON.stringify({ ...manifest, projects }))
    assert.equal(
      await currentManifestIsValid(manifestPath, request, inputHash, toolchainHash),
      false,
      description,
    )
  }
})

test('hashes files reached through symlinked directories and files, including additions and removals', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const linkedDirectory = path.join(root, 'linked-model-parts')
  await mkdir(workspace)
  await mkdir(linkedDirectory)
  const linkedPart = path.join(linkedDirectory, 'part.likec4')
  const linkedFile = path.join(root, 'shared-view.c4')
  await writeFile(linkedPart, 'specification { element service }')
  await writeFile(linkedFile, 'views { view initial { service } }')
  await symlink(linkedDirectory, path.join(workspace, 'parts'), 'dir')
  await symlink(linkedFile, path.join(workspace, 'shared-view.c4'), 'file')

  const request = {
    packageVersion: '1.2.3',
    configuration: 'Release',
    targetFramework: 'net10.0',
    projects: [{ name: 'test-model', path: workspace, project: null }],
  }
  const initialFiles = await listWorkspaceFiles(workspace)
  assert.ok(initialFiles.some(file => file.relativePath === 'parts/part.likec4' && file.type === 'file'))
  assert.ok(initialFiles.some(file => file.relativePath === 'parts' && file.type === 'directory-symlink'))
  const initialHash = await computeInputHash(request, 'toolchain-hash')

  await writeFile(linkedPart, 'specification { element service, database }')
  const changedContentHash = await computeInputHash(request, 'toolchain-hash')
  assert.notEqual(changedContentHash, initialHash)

  const addedPart = path.join(linkedDirectory, 'added.c4')
  await writeFile(addedPart, 'views { view added { database } }')
  const addedFileHash = await computeInputHash(request, 'toolchain-hash')
  assert.notEqual(addedFileHash, changedContentHash)

  await rm(addedPart)
  const removedFileHash = await computeInputHash(request, 'toolchain-hash')
  assert.notEqual(removedFileHash, addedFileHash)

  await writeFile(linkedFile, 'views { view initial { database } }')
  const changedLinkedFileHash = await computeInputHash(request, 'toolchain-hash')
  assert.notEqual(changedLinkedFileHash, removedFileHash)
})

test('rejects a directory symlink cycle instead of hashing only its link text', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  await mkdir(workspace)
  await symlink(workspace, path.join(workspace, 'cycle'), 'dir')

  await assert.rejects(listWorkspaceFiles(workspace), /directory symlink cycle/)
})
