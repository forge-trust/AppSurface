import assert from 'node:assert/strict'
import { createHash, randomUUID } from 'node:crypto'
import { spawn, spawnSync } from 'node:child_process'
import { once } from 'node:events'
import { setTimeout as delay } from 'node:timers/promises'
import { mkdtemp, mkdir, readFile, readdir, rm, stat, symlink, writeFile } from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import {
  assertGeneratedRootsOutsideModelInputs,
  computeInputHash,
  listWorkspaceFiles,
} from '../scripts/build-inputs.mjs'
import { exportProject, publishGeneration, readValidatedManifest, renderViewerEntry } from '../scripts/build.mjs'
import { acquireFileLock, withFileLock } from '../scripts/sqlite-file-lock.mjs'
import { removeAbandonedStaging } from '../scripts/staging.mjs'
import {
  isToolchainReady,
  removeIncompleteToolchain,
  resolveNpmInvocation,
  verifyToolchainVersions,
} from '../scripts/toolchain.mjs'

const { dependencies: directDependencies } = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'))

async function temporaryDirectory(t) {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'appsurface-likec4-test-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  return directory
}

async function waitForFileContents(filePath, timeoutMilliseconds = 5_000) {
  const deadline = Date.now() + timeoutMilliseconds
  while (Date.now() < deadline) {
    try {
      const contents = await readFile(filePath, 'utf8')
      if (contents.length > 0) return contents
    } catch (error) {
      if (error.code !== 'ENOENT') throw error
    }
    await delay(25)
  }

  throw new Error(`Timed out waiting for '${filePath}'.`)
}

async function waitForProcessExit(processId) {
  const deadline = Date.now() + 5_000
  while (Date.now() < deadline) {
    try {
      process.kill(processId, 0)
    } catch (error) {
      if (error.code === 'ESRCH') return
      throw error
    }
    await delay(25)
  }

  throw new Error(`Process ${processId} did not terminate.`)
}

async function terminateProcessAndWait(processId) {
  try {
    process.kill(processId, 'SIGKILL')
  } catch (error) {
    if (error.code === 'ESRCH') return
    throw error
  }
  await waitForProcessExit(processId)
}

async function stopParentProcess(parent) {
  if (parent.exitCode !== null || parent.signalCode !== null) return
  const exited = once(parent, 'exit')
  parent.kill('SIGKILL')
  await exited
}

async function stopDetachedLockHolder(parent, pidPath, knownProcessId, alreadyStopped = false) {
  await stopParentProcess(parent)
  if (alreadyStopped) return

  let processId = knownProcessId
  if (!processId) {
    try {
      processId = Number(await readFile(pidPath, 'utf8'))
    } catch (error) {
      if (error.code === 'ENOENT') return
      throw error
    }
  }
  if (Number.isSafeInteger(processId) && processId > 0) {
    await terminateProcessAndWait(processId)
  }
}

async function startDetachedLockHolder(root, locks) {
  const lockUrl = new URL('../scripts/sqlite-file-lock.mjs', import.meta.url).href
  const pidPath = path.join(root, 'holder.pid')
  const readyPath = path.join(root, 'holder.ready')
  const holderScript = String.raw`
    import { writeFile } from 'node:fs/promises'
    import { acquireFileLock } from ` + JSON.stringify(lockUrl) + `
    const [readyPath, ...locks] = process.argv.slice(1)
    for (const lock of locks) await acquireFileLock(lock)
    await writeFile(readyPath, String(process.pid))
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0)
  `
  const parentScript = String.raw`
    import { spawn } from 'node:child_process'
    import { renameSync, writeFileSync } from 'node:fs'
    const [holderScript, pidPath, readyPath, ...locks] = process.argv.slice(1)
    const holder = spawn(process.execPath, ['--input-type=module', '-e', holderScript, readyPath, ...locks], {
      detached: true,
      stdio: 'ignore',
    })
    writeFileSync(pidPath + '.tmp', String(holder.pid))
    renameSync(pidPath + '.tmp', pidPath)
    holder.unref()
    setInterval(() => {}, 1000)
  `
  const parent = spawn(process.execPath, [
    '--input-type=module', '-e', parentScript, holderScript, pidPath, readyPath, ...locks,
  ], { stdio: 'ignore' })
  return { parent, pidPath, readyPath }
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

test('rejects generated roots inside scanned model inputs while allowing excluded and sibling roots', async t => {
  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const nestedOutput = path.join(workspace, 'generated')
  const nestedCache = path.join(workspace, 'cache')
  await mkdir(workspace)

  await assert.rejects(
    assertGeneratedRootsOutsideModelInputs({
      outputRoot: nestedOutput,
      cacheRoot: path.join(root, 'cache'),
      projects: [{ path: workspace }],
    }),
    error => error.message.includes(nestedOutput) && error.message.includes(workspace),
  )
  await assert.rejects(
    assertGeneratedRootsOutsideModelInputs({
      outputRoot: path.join(root, 'output'),
      cacheRoot: nestedCache,
      projects: [{ path: workspace }],
    }),
    error => error.message.includes(nestedCache) && error.message.includes(workspace),
  )

  await assert.doesNotReject(assertGeneratedRootsOutsideModelInputs({
    outputRoot: path.join(workspace, 'obj', 'appsurface-docs'),
    cacheRoot: path.join(root, 'cache'),
    projects: [{ path: workspace }],
  }))
  await assert.doesNotReject(assertGeneratedRootsOutsideModelInputs({
    outputRoot: path.join(root, 'output'),
    cacheRoot: path.join(workspace, 'node_modules', '.cache'),
    projects: [{ path: workspace }],
  }))
  await assert.doesNotReject(assertGeneratedRootsOutsideModelInputs({
    outputRoot: path.join(root, 'output'),
    cacheRoot: path.join(root, 'cache'),
    projects: [{ path: workspace }],
  }))

  if (process.platform !== 'win32') {
    const workspaceAlias = path.join(root, 'model-alias')
    await symlink(workspace, workspaceAlias, 'dir')
    const aliasedOutput = path.join(root, 'model-alias', 'generated')
    await assert.rejects(
      assertGeneratedRootsOutsideModelInputs({
        outputRoot: aliasedOutput,
        cacheRoot: path.join(root, 'cache'),
        projects: [{ path: workspace }],
      }),
      error => error.message.includes(aliasedOutput) && error.message.includes(workspace),
    )
  }
})

test('reports overlapping output before trying to restore the toolchain', async t => {
  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const outputRoot = path.join(workspace, 'generated')
  const requestPath = path.join(root, 'request.json')
  await mkdir(workspace)
  await writeFile(requestPath, JSON.stringify({
    projectDirectory: root,
    outputRoot,
    cacheRoot: path.join(root, 'cache'),
    packageVersion: 'test',
    configuration: 'Release',
    targetFramework: 'net10.0',
    npmPath: path.join(root, 'missing-npm'),
    projects: [{ name: 'model', path: workspace }],
  }))

  const scriptPath = fileURLToPath(new URL('../scripts/build.mjs', import.meta.url))
  const result = spawnSync(process.execPath, [scriptPath, '--request', requestPath], { encoding: 'utf8' })
  assert.equal(result.status, 1)
  assert.match(result.stderr, /ASLC4B003/)
  assert.ok(result.stderr.includes(outputRoot))
  assert.ok(result.stderr.includes(workspace))
  await assert.rejects(stat(outputRoot), { code: 'ENOENT' })
})

test('recovers only generated staging directories for the held lock', async t => {
  const root = await temporaryDirectory(t)
  const stagingRoot = path.join(root, 'staging')
  const prefix = 'toolchain-current-'
  const abandoned = path.join(stagingRoot, `${prefix}${randomUUID()}`)
  const otherBuild = path.join(stagingRoot, `toolchain-other-${randomUUID()}`)
  const unrelated = path.join(stagingRoot, `${prefix}notes`)
  const matchingFile = path.join(stagingRoot, `${prefix}${randomUUID()}`)
  const published = path.join(root, 'toolchains', 'current')
  for (const directory of [abandoned, otherBuild, unrelated, published]) {
    await mkdir(directory, { recursive: true })
    await writeFile(path.join(directory, 'keep.txt'), 'contents')
  }
  await writeFile(matchingFile, 'file')

  let linkedDirectory
  if (process.platform !== 'win32') {
    linkedDirectory = path.join(stagingRoot, `${prefix}${randomUUID()}`)
    await symlink(published, linkedDirectory, 'dir')
  }

  await withFileLock(path.join(root, 'current.sqlite'), () => removeAbandonedStaging(stagingRoot, prefix))

  await assert.rejects(stat(abandoned), { code: 'ENOENT' })
  for (const directory of [otherBuild, unrelated, published]) {
    assert.equal(await readFile(path.join(directory, 'keep.txt'), 'utf8'), 'contents')
  }
  assert.equal(await readFile(matchingFile, 'utf8'), 'file')
  if (linkedDirectory) assert.equal(await readFile(path.join(linkedDirectory, 'keep.txt'), 'utf8'), 'contents')
})

test('preserves a linked staging root and its contents', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const destination = path.join(root, 'destination')
  const stagingRoot = path.join(root, 'staging')
  const candidate = path.join(destination, `generation-key-${randomUUID()}`)
  await mkdir(candidate, { recursive: true })
  await writeFile(path.join(candidate, 'keep.txt'), 'contents')
  await symlink(destination, stagingRoot, 'dir')

  await withFileLock(path.join(root, 'output.sqlite'), () => removeAbandonedStaging(stagingRoot, 'generation-key-'))
  assert.equal(await readFile(path.join(candidate, 'keep.txt'), 'utf8'), 'contents')
})

test('a paused generator retains both locks after its parent dies and releases them on death', async t => {
  const root = await temporaryDirectory(t)
  const locks = [path.join(root, 'locks', 'toolchain-test.sqlite'), path.join(root, 'output', '.build-lock.sqlite')]
  const { parent, pidPath, readyPath } = await startDetachedLockHolder(root, locks)
  let holderPid
  let holderStopped = false
  let waiters = []
  try {
    holderPid = Number(await waitForFileContents(pidPath))
    assert.ok(Number.isSafeInteger(holderPid) && holderPid > 0)
    await waitForFileContents(readyPath)

    const parentExit = once(parent, 'exit')
    parent.kill('SIGKILL')
    await parentExit

    const acquired = [false, false]
    waiters = locks.map((lock, index) =>
      acquireFileLock(lock, { timeoutMilliseconds: 5_000, pollMilliseconds: 25 }).then(release => {
        acquired[index] = true
        return release
      }))
    await delay(150)
    assert.deepEqual(acquired, [false, false])

    await terminateProcessAndWait(holderPid)
    holderStopped = true
    const releases = await Promise.all(waiters)
    waiters = []
    for (const release of releases) release()
    for (const lock of locks) assert.equal((await stat(lock)).isFile(), true)
  } finally {
    await stopDetachedLockHolder(parent, pidPath, holderPid, holderStopped)
    const releases = await Promise.allSettled(waiters)
    for (const result of releases) {
      if (result.status === 'fulfilled') result.value()
    }
  }
})

test('terminates the detached holder when readiness times out', async t => {
  const root = await temporaryDirectory(t)
  const locks = [path.join(root, 'first.sqlite'), path.join(root, 'second.sqlite')]
  const heldReleases = await Promise.all(locks.map(lock => acquireFileLock(lock)))
  const { parent, pidPath, readyPath } = await startDetachedLockHolder(root, locks)
  let holderPid
  try {
    holderPid = Number(await waitForFileContents(pidPath))
    assert.ok(Number.isSafeInteger(holderPid) && holderPid > 0)
    assert.doesNotThrow(() => process.kill(holderPid, 0))
    await assert.rejects(waitForFileContents(readyPath, 100), /Timed out waiting/)
  } finally {
    await stopDetachedLockHolder(parent, pidPath, holderPid)
    for (const release of heldReleases) release()
  }

  for (const lock of locks) {
    const release = await acquireFileLock(lock, { timeoutMilliseconds: 1_000, pollMilliseconds: 25 })
    release()
  }
})

test('times out on a held lock and permits reuse after release', async t => {
  const root = await temporaryDirectory(t)
  const lock = path.join(root, 'lock.sqlite')
  const release = await acquireFileLock(lock)
  try {
    await assert.rejects(acquireFileLock(lock, { timeoutMilliseconds: 60, pollMilliseconds: 10 }), /Timed out waiting/)
    const otherRelease = await acquireFileLock(path.join(root, 'other.sqlite'))
    otherRelease()
  } finally {
    release()
  }
  const nextRelease = await acquireFileLock(lock)
  nextRelease()
})

test('reports invalid lock databases and inaccessible lock locations', async t => {
  const root = await temporaryDirectory(t)
  const invalid = path.join(root, 'invalid.sqlite')
  await writeFile(invalid, 'not a SQLite database')
  await assert.rejects(acquireFileLock(invalid), /valid SQLite file.*not a database/)
  await assert.rejects(acquireFileLock(root), /Could not open the LikeC4 lock database/)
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

test('publishes only the manifest and declared assets while retaining earlier generations', async t => {
  const root = await temporaryDirectory(t)
  const output = path.join(root, 'output')
  const workspace = path.join(root, 'workspace')
  await mkdir(output)
  await mkdir(path.join(workspace, 'assets'), { recursive: true })
  await writeFile(path.join(workspace, 'project-0.mjs'), 'compiler module')
  await writeFile(path.join(workspace, 'project-0.json'), '{}')
  await writeFile(path.join(workspace, 'viewer-entry.mjs'), 'compiler entry')
  await writeFile(path.join(workspace, 'assets', 'first.js'), 'first viewer')

  const first = { generationDirectory: 'generations/first', files: [{ path: 'assets/first.js' }] }
  await publishGeneration(output, workspace, first)
  const firstRoot = path.join(output, first.generationDirectory)
  const firstContents = await readFile(path.join(firstRoot, 'manifest.json'), 'utf8')
  assert.equal(await readFile(path.join(output, 'manifest.json'), 'utf8'), firstContents)
  assert.deepEqual((await readdir(firstRoot)).sort(), ['assets', 'manifest.json'])
  assert.deepEqual(await readdir(path.join(firstRoot, 'assets')), ['first.js'])

  const nextWorkspace = path.join(root, 'next-workspace')
  await mkdir(path.join(nextWorkspace, 'assets'), { recursive: true })
  await writeFile(path.join(nextWorkspace, 'assets', 'second.js'), 'second viewer')
  const second = { generationDirectory: 'generations/second', files: [{ path: 'assets/second.js' }] }
  await publishGeneration(output, nextWorkspace, second)

  assert.equal(await readFile(path.join(firstRoot, 'assets', 'first.js'), 'utf8'), 'first viewer')
  assert.equal(await readFile(path.join(firstRoot, 'manifest.json'), 'utf8'), firstContents)
  assert.deepEqual(JSON.parse(await readFile(path.join(output, 'manifest.json'), 'utf8')), second)

  const failedWorkspace = path.join(root, 'failed-workspace')
  await mkdir(failedWorkspace)
  await assert.rejects(publishGeneration(output, failedWorkspace, {
    generationDirectory: 'generations/missing', files: [{ path: 'assets/missing.js' }],
  }), { code: 'ENOENT' })
  assert.deepEqual(JSON.parse(await readFile(path.join(output, 'manifest.json'), 'utf8')), second)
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
  assert.deepEqual((await readValidatedManifest(manifestPath, request, inputHash, toolchainHash))?.manifest, manifest)

  await writeFile(manifestPath, JSON.stringify({ ...manifest, schemaVersion: 2 }))
  assert.equal(await readValidatedManifest(manifestPath, request, inputHash, toolchainHash), null)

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
      description: 'unsupported view type',
      projects: [manifest.projects[0], {
        ...manifest.projects[1],
        views: [{ id: 'home', title: 'Home', type: 'unknown', variant: null }],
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
      await readValidatedManifest(manifestPath, request, inputHash, toolchainHash),
      null,
      description,
    )
  }
})

const localToolchain = { toolchainHash: 'toolchain', documentPaths: async () => [] }

test('fingerprints the resolved shared sources and ignores document discovery order', async t => {
  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'Architecture')
  const shared = path.join(root, 'shared')
  await mkdir(workspace)
  await mkdir(shared)
  const project = { name: 'shop', path: workspace, project: 'shop' }
  const request = { packageVersion: '1.0.0', configuration: 'Release', targetFramework: 'net10.0', projects: [project] }
  const local = path.join(workspace, 'model.c4')
  const external = path.join(shared, 'views.likec4')
  await writeFile(local, 'specification { element service }')
  await writeFile(external, 'views { view first { include * } }')
  const documents = [local]
  const toolchain = {
    ...localToolchain,
    async documentPaths(selected) {
      assert.equal(selected, project)
      return documents
    },
  }
  const fingerprint = () => computeInputHash(request, toolchain)
  const original = await fingerprint()
  documents.push(external)
  const included = await fingerprint()
  assert.notEqual(included, original)
  documents.reverse()
  assert.equal(await fingerprint(), included)
  await writeFile(external, 'views { view second { include * } }')
  assert.notEqual(await fingerprint(), included)
  documents.shift()
  assert.equal(await fingerprint(), original)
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
  const initialHash = await computeInputHash(request, localToolchain)

  await writeFile(linkedPart, 'specification { element service, database }')
  const changedContentHash = await computeInputHash(request, localToolchain)
  assert.notEqual(changedContentHash, initialHash)

  const addedPart = path.join(linkedDirectory, 'added.c4')
  await writeFile(addedPart, 'views { view added { database } }')
  const addedFileHash = await computeInputHash(request, localToolchain)
  assert.notEqual(addedFileHash, changedContentHash)

  await rm(addedPart)
  const removedFileHash = await computeInputHash(request, localToolchain)
  assert.notEqual(removedFileHash, addedFileHash)

  await writeFile(linkedFile, 'views { view initial { database } }')
  const changedLinkedFileHash = await computeInputHash(request, localToolchain)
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

test('requires each viewer marker exactly once in the original template', () => {
  const imports = '/* likec4-model-imports */'
  const asset = '__APPSURFACE_LIKEC4_ASSET_ID__'
  const projects = [{ name: 'store', views: [{ id: asset, type: 'element', variant: null }] }]
  for (const source of ['', imports, asset, imports + imports + asset, imports + asset + asset]) {
    assert.throws(() => renderViewerEntry(source, projects, 'generation'), /viewer entry.*marker/i, source)
  }
})

test('expands the real viewer template without reinterpreting model strings', async () => {
  const source = await readFile(new URL('../src/viewer-entry.mjs', import.meta.url), 'utf8')
  const id = 'cost-$&-$$-__APPSURFACE_LIKEC4_ASSET_ID__'
  const projects = [{ name: 'store', views: [{ id, type: 'dynamic', variant: 'sequence' }] }]
  const output = renderViewerEntry(source, projects, 'generation')
  assert.ok(output.includes("import * as project0 from './project-0.mjs'"))
  assert.ok(output.includes("const assetId = 'generation'"))
  assert.ok(output.includes(JSON.stringify(id)))
})

test('validates exported view IDs and types before generating a viewer', async t => {
  const root = await temporaryDirectory(t)
  const project = { name: 'test-model', path: root, project: 'source' }
  let views
  const commands = []
  const toolchain = {
    async runLikeC4(args) {
      commands.push(args[0])
      if (args[0] === 'export') {
        await writeFile(args[args.indexOf('--outfile') + 1], JSON.stringify({ views }))
      }
    },
  }

  views = {
    home: { _type: 'element', title: 'Home' },
    flow: { id: 'sequence', type: 'dynamic', variant: 'sequence' },
    deployment: { id: 'deployment', _type: 'deployment' },
    diagram: { id: null, _type: 'dynamic' },
  }
  const exported = await exportProject(project, 0, toolchain, root)
  assert.deepEqual(commands, ['validate', 'gen', 'export'])
  assert.deepEqual(exported.views, [
    { id: 'home', title: 'Home', type: 'element', variant: null },
    { id: 'sequence', title: 'sequence', type: 'dynamic', variant: 'sequence' },
    { id: 'deployment', title: 'deployment', type: 'deployment', variant: null },
    { id: 'diagram', title: 'diagram', type: 'dynamic', variant: 'diagram' },
  ])

  const invalidExports = [
    { views: { home: { id: '  ', type: 'element' } }, error: /nonblank strings/ },
    { views: { home: { id: 12, type: 'element' } }, error: /nonblank strings/ },
    {
      views: { home: { type: 'element' }, other: { id: 'home', type: 'deployment' } },
      error: /duplicate view ID "home"/,
    },
    { views: { home: { type: 'unknown' } }, error: /unsupported type/ },
    { views: { home: null }, error: /unsupported type/ },
  ]
  for (const invalid of invalidExports) {
    views = invalid.views
    await assert.rejects(exportProject(project, 0, toolchain, root), error => {
      assert.match(error.message, /test-model.*Check the view IDs and types/)
      assert.match(error.message, invalid.error)
      return true
    })
  }
})

test('rejects traversed links into generated directories before mutation and during hashing', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const outputRoot = path.join(workspace, 'obj', 'generated')
  await mkdir(path.dirname(outputRoot), { recursive: true })
  await symlink(outputRoot, path.join(workspace, 'visible'), 'dir')
  const request = {
    outputRoot,
    cacheRoot: path.join(root, 'cache'),
    packageVersion: '1.2.3',
    configuration: 'Release',
    targetFramework: 'net10.0',
    projects: [{ name: 'model', path: workspace }],
  }
  const requestPath = path.join(root, 'request.json')
  await writeFile(requestPath, JSON.stringify({
    ...request,
    projectDirectory: root,
    npmPath: path.join(root, 'missing-npm'),
  }))
  const scriptPath = fileURLToPath(new URL('../scripts/build.mjs', import.meta.url))

  const checkOverlap = async () => {
    await assert.rejects(assertGeneratedRootsOutsideModelInputs(request), /AppSurfaceDocsLikeC4OutputRoot.*visible/)
    await assert.rejects(computeInputHash(request, localToolchain), /AppSurfaceDocsLikeC4OutputRoot.*visible/)
  }
  await checkOverlap()
  const result = spawnSync(process.execPath, [scriptPath, '--request', requestPath], { encoding: 'utf8' })
  assert.equal(result.status, 1)
  assert.match(result.stderr, /ASLC4B003:.*AppSurfaceDocsLikeC4OutputRoot.*visible/)
  await assert.rejects(stat(outputRoot), { code: 'ENOENT' })
  await assert.rejects(stat(request.cacheRoot), { code: 'ENOENT' })

  await mkdir(outputRoot)
  await writeFile(path.join(outputRoot, 'generated.c4'), 'generated')
  await checkOverlap()
})

test('rejects nested file links and directory aliases to a generated cache parent', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const external = path.join(root, 'external')
  const parts = path.join(external, 'parts')
  const cacheRoot = path.join(external, 'cache')
  await mkdir(workspace)
  await mkdir(parts, { recursive: true })
  await symlink(parts, path.join(workspace, 'parts'), 'dir')
  const nestedLink = path.join(parts, 'nested.c4')
  await symlink(path.join(cacheRoot, 'model.c4'), nestedLink, 'file')
  const request = {
    outputRoot: path.join(root, 'output'),
    cacheRoot,
    packageVersion: '1.2.3',
    configuration: 'Release',
    targetFramework: 'net10.0',
    projects: [{ name: 'model', path: workspace }],
  }

  await assert.rejects(assertGeneratedRootsOutsideModelInputs(request), /ToolchainCacheRoot.*parts\/nested\.c4/)
  await mkdir(cacheRoot)
  await writeFile(path.join(cacheRoot, 'model.c4'), 'generated')
  await assert.rejects(computeInputHash(request, localToolchain), /ToolchainCacheRoot.*parts\/nested\.c4/)

  await rm(nestedLink)
  await symlink(external, path.join(workspace, 'parent'), 'dir')
  await assert.rejects(assertGeneratedRootsOutsideModelInputs(request), /ToolchainCacheRoot.*parent/)
  await assert.rejects(computeInputHash(request, localToolchain), /ToolchainCacheRoot.*parent/)
})

test('keeps excluded-name symlinks excluded and preserves unrelated links', async t => {
  if (process.platform === 'win32') return t.skip('The test runner may not have permission to create Windows symlinks.')

  const root = await temporaryDirectory(t)
  const workspace = path.join(root, 'model')
  const external = path.join(root, 'external')
  const unrelated = path.join(root, 'unrelated')
  const outputRoot = path.join(external, 'generated')
  await mkdir(workspace)
  await mkdir(external)
  await mkdir(unrelated)
  await writeFile(path.join(unrelated, 'part.c4'), 'model input')
  await symlink(external, path.join(workspace, 'obj'), 'dir')
  await symlink(outputRoot, path.join(workspace, 'node_modules'), 'dir')
  await symlink(unrelated, path.join(workspace, 'visible'), 'dir')
  const request = {
    outputRoot,
    cacheRoot: path.join(root, 'cache'),
    packageVersion: '1.2.3',
    configuration: 'Release',
    targetFramework: 'net10.0',
    projects: [{ name: 'model', path: workspace }],
  }

  await assertGeneratedRootsOutsideModelInputs(request)
  const initialHash = await computeInputHash(request, localToolchain)
  await mkdir(outputRoot)
  await writeFile(path.join(outputRoot, 'generated.c4'), 'generated')
  await assertGeneratedRootsOutsideModelInputs(request)
  assert.equal(await computeInputHash(request, localToolchain), initialHash)

  await rm(path.join(workspace, 'visible'))
  await symlink(path.join(workspace, 'obj', 'generated'), path.join(workspace, 'visible'), 'dir')
  await assert.rejects(assertGeneratedRootsOutsideModelInputs(request), /OutputRoot.*visible/)
  await assert.rejects(computeInputHash(request, localToolchain), /OutputRoot.*visible/)
})
