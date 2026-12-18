import { createHash, randomBytes, randomUUID } from 'node:crypto'
import {
  access,
  mkdir,
  readFile,
  readdir,
  readlink,
  realpath,
  rename,
  rm,
  stat,
  writeFile,
} from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawn } from 'node:child_process'
import { bundleViewer } from './bundle-viewer.mjs'

const assetsDirectory = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const packageManifestPath = path.join(assetsDirectory, 'package.json')
const packageLockPath = path.join(assetsDirectory, 'package-lock.json')
const viewerEntryPath = path.join(assetsDirectory, 'src', 'viewer-entry.mjs')
const generatedManifestName = 'manifest.json'
const manifestSchemaVersion = 1
const excludedModelDirectories = new Set(['.git', 'bin', 'node_modules', 'obj'])
const supportedViewTypes = new Set(['dynamic', 'element', 'deployment'])
const lockWaitMilliseconds = 30 * 60 * 1000
const lockPollMilliseconds = 500

function fail(message) {
  throw new Error(message)
}

function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex')
}

function hashRecord(hash, name, value) {
  hash.update(name)
  hash.update('\0')
  hash.update(value)
  hash.update('\0')
}

function parseRequestPath(argumentsList) {
  const requestIndex = argumentsList.indexOf('--request')
  if (requestIndex < 0 || !argumentsList[requestIndex + 1]) {
    fail('Expected --request <path> from BuildAppSurfaceDocsLikeC4Task.')
  }

  return path.resolve(argumentsList[requestIndex + 1])
}

async function readRequest(requestPath) {
  const request = JSON.parse(await readFile(requestPath, 'utf8'))
  for (const key of ['projectDirectory', 'outputRoot', 'cacheRoot', 'packageVersion', 'configuration', 'targetFramework', 'npmPath']) {
    if (typeof request[key] !== 'string' || request[key].trim() === '') {
      fail(`Build request is missing required string '${key}'.`)
    }
  }

  if (!Array.isArray(request.projects) || request.projects.length === 0) {
    fail('Configure at least one AppSurfaceDocsLikeC4Project before generating LikeC4 assets.')
  }

  const names = new Set()
  request.projects = request.projects.map((project, index) => {
    if (!project || typeof project.path !== 'string' || project.path.trim() === '') {
      fail(`Configured LikeC4 project ${index + 1} has no model workspace path.`)
    }
    if (typeof project.name !== 'string' || !/^[A-Za-z0-9_-]{1,64}$/.test(project.name)) {
      fail(`Configured LikeC4 project ${index + 1} must have a route-safe Name using letters, digits, '-' or '_'.`)
    }
    if (names.has(project.name)) {
      fail(`The LikeC4 project key '${project.name}' is configured more than once.`)
    }
    names.add(project.name)
    return {
      path: path.resolve(request.projectDirectory, project.path),
      name: project.name,
      project: typeof project.project === 'string' && project.project.trim() !== '' ? project.project.trim() : null,
    }
  })

  request.projectDirectory = path.resolve(request.projectDirectory)
  request.outputRoot = path.resolve(request.projectDirectory, request.outputRoot)
  request.cacheRoot = path.resolve(request.cacheRoot)
  return request
}

async function resolveNpmInvocation({ npmPath, projectDirectory }, {
  platform = process.platform,
  nodeExecutable = process.execPath,
  searchPath = process.env.PATH ?? '',
} = {}) {
  if (/\.(?:js|cjs|mjs)$/i.test(npmPath)) {
    return { executable: nodeExecutable, prefix: [path.resolve(projectDirectory, npmPath)] }
  }

  const launcher = platform === 'win32' ? path.win32.basename(npmPath) : path.basename(npmPath)
  const windowsShim = platform === 'win32' && (launcher.toLowerCase() === 'npm' || /\.(?:cmd|bat)$/i.test(launcher))
  if (!windowsShim) {
    const isPath = path.isAbsolute(npmPath)
      || npmPath.includes('/')
      || (platform === 'win32' && (npmPath.includes('\\') || /^[A-Za-z]:/.test(npmPath)))
    const executable = isPath ? path.resolve(projectDirectory, npmPath) : npmPath
    return { executable, prefix: [] }
  }

  // The standard Windows npm launcher sits beside the npm package. Invoke its JavaScript entry directly.
  const directories = npmPath === launcher
    ? [...searchPath.split(path.delimiter)
      .map(directory => directory.trim().replace(/^"(.*)"$/, '$1'))
      .filter(path.isAbsolute), path.dirname(nodeExecutable)]
    : [path.dirname(path.resolve(projectDirectory, npmPath))]
  for (const directory of directories) {
    const cli = path.join(directory, 'node_modules', 'npm', 'bin', 'npm-cli.js')
    if (await fileExists(cli)) return { executable: nodeExecutable, prefix: [cli] }
  }

  fail('The Windows npm JavaScript entry point could not be found. Set AppSurfaceDocsLikeC4NpmPath to npm-cli.js or a native npm executable.')
}

function runProcess(executable, argumentsList, { cwd } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, argumentsList, {
      cwd,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    })
    let standardOutput = ''
    let standardError = ''

    child.stdout.setEncoding('utf8')
    child.stderr.setEncoding('utf8')
    child.stdout.on('data', chunk => { standardOutput += chunk })
    child.stderr.on('data', chunk => { standardError += chunk })
    child.once('error', reject)
    child.once('close', (exitCode, signal) => {
      if (exitCode === 0) {
        resolve({ standardOutput, standardError })
        return
      }

      const detail = (standardError || standardOutput).trim().slice(-5000)
      reject(new Error(
        `${path.basename(executable)} exited with ${signal ? `signal ${signal}` : `code ${exitCode}`}.${detail ? `\n${detail}` : ''}`,
      ))
    })
  })
}

function parseVersion(value) {
  const match = /^(\d+)\.(\d+)\.(\d+)/.exec(value.trim())
  if (!match) fail(`Could not parse semantic version '${value}'.`)
  return match.slice(1).map(Number)
}

function compareVersions(left, right) {
  for (let index = 0; index < 3; index += 1) {
    if (left[index] !== right[index]) return left[index] - right[index]
  }
  return 0
}

function assertSupportedNodeVersion() {
  if (compareVersions(parseVersion(process.versions.node), [22, 23, 3]) < 0) {
    fail(`Node.js 22.23.3 or newer is required. Current version is ${process.versions.node}.`)
  }
}

// The database file is permanent. SQLite releases the transaction's OS lock when
// this Node process exits, including when it is killed. A suspended process retains the lock.
async function acquireFileLock(lockPath, {
  timeoutMilliseconds = lockWaitMilliseconds,
  pollMilliseconds = lockPollMilliseconds,
} = {}) {
  let database
  try {
    const { DatabaseSync } = await import('node:sqlite')
    await mkdir(path.dirname(lockPath), { recursive: true })
    database = new DatabaseSync(lockPath)
    database.exec('PRAGMA busy_timeout = 0')
  } catch (error) {
    database?.close()
    throw new Error(`Could not open the LikeC4 lock database '${lockPath}'. Check the directory permissions and use host-local storage. ${error.message}`, { cause: error })
  }

  const startedAt = performance.now()
  while (performance.now() - startedAt < timeoutMilliseconds) {
    try {
      database.exec('BEGIN IMMEDIATE')
      return () => {
        try {
          database.exec('ROLLBACK')
        } finally {
          database.close()
        }
      }
    } catch (error) {
      if (error.errcode !== 5 && error.errcode !== 6) {
        database.close()
        throw new Error(`Could not acquire the LikeC4 lock database '${lockPath}'. Check that it is a valid SQLite file on host-local storage and is writable. ${error.message}`, { cause: error })
      }
    }
    await new Promise(resolve => setTimeout(resolve, pollMilliseconds))
  }

  database.close()
  fail(`Timed out waiting for the LikeC4 lock database '${lockPath}'. Check for another active build. The lock file must remain in place.`)
}

async function withFileLock(lockPath, operation) {
  const release = await acquireFileLock(lockPath)
  try {
    return await operation()
  } finally {
    release()
  }
}

async function fileExists(filePath) {
  try {
    await access(filePath)
    return true
  } catch (error) {
    if (error.code === 'ENOENT') return false
    throw error
  }
}

async function readCacheJson(filePath) {
  try {
    return JSON.parse(await readFile(filePath, 'utf8'))
  } catch (error) {
    if (error.code === 'ENOENT' || error instanceof SyntaxError) return null
    throw error
  }
}

async function findToolchainValidationIssue(toolchainDirectory, directDependencies, readPackageInfo) {
  for (const [packageName, expectedVersion] of Object.entries(directDependencies)) {
    const packagePath = path.join(toolchainDirectory, 'node_modules', packageName, 'package.json')
    const packageInfo = await readPackageInfo(packagePath)
    if (packageInfo?.version !== expectedVersion) {
      return {
        kind: 'package-version',
        packageName,
        expectedVersion,
        actualVersion: packageInfo?.version,
      }
    }
  }

  const likeC4EntryPath = path.join(toolchainDirectory, 'node_modules', 'likec4', 'bin', 'likec4.mjs')
  if (!await fileExists(likeC4EntryPath)) {
    return { kind: 'likec4-entry', entryPath: likeC4EntryPath }
  }

  return null
}

async function isToolchainReady(toolchainDirectory, toolchainHash, directDependencies) {
  const marker = await readCacheJson(path.join(toolchainDirectory, '.appsurface-likec4-ready.json'))
  if (marker?.toolchainHash !== toolchainHash) return false
  const issue = await findToolchainValidationIssue(toolchainDirectory, directDependencies, readCacheJson)
  return issue === null
}

async function removeIncompleteToolchain(toolchainDirectory, toolchainHash) {
  if (!await fileExists(toolchainDirectory)) return

  const marker = await readCacheJson(path.join(toolchainDirectory, '.appsurface-likec4-ready.json'))
  if (marker?.toolchainHash === toolchainHash) {
    fail(`The LikeC4 toolchain at '${toolchainDirectory}' has a matching immutable marker but failed validation. It was left in place to protect active builds.`)
  }

  await rm(toolchainDirectory, { recursive: true, force: true })
}

async function acquireToolchain(request) {
  assertSupportedNodeVersion()
  const npm = await resolveNpmInvocation(request)
  const npmVersionResult = await runProcess(npm.executable, [...npm.prefix, '--version'], { cwd: assetsDirectory })
  const npmVersion = npmVersionResult.standardOutput.trim()
  const lockBytes = await readFile(packageLockPath)
  const packageBytes = await readFile(packageManifestPath)
  const directDependencies = JSON.parse(packageBytes.toString('utf8')).dependencies
  if (typeof directDependencies?.likec4 !== 'string') {
    fail(`The LikeC4 assets package manifest must declare a direct LikeC4 dependency at '${packageManifestPath}'.`)
  }
  const platformIdentity = [
    process.platform,
    process.arch,
    process.report?.getReport?.().header?.glibcVersionRuntime ?? 'no-glibc',
  ].join('-')
  const toolchainHash = sha256([
    packageBytes,
    lockBytes,
    process.versions.node,
    npmVersion,
    platformIdentity,
  ].join('\0'))
  const toolchainDirectory = path.join(request.cacheRoot, 'toolchains', toolchainHash)

  return withFileLock(path.join(request.cacheRoot, 'locks', `toolchain-${toolchainHash}.sqlite`), async () => {
    if (await isToolchainReady(toolchainDirectory, toolchainHash, directDependencies)) {
      console.log(`Using prewarmed LikeC4 toolchain ${toolchainHash}.`)
      return { toolchainDirectory, toolchainHash }
    }
    if (await fileExists(toolchainDirectory)) {
      const existingMarker = await readCacheJson(path.join(toolchainDirectory, '.appsurface-likec4-ready.json'))
      if (existingMarker?.toolchainHash === toolchainHash) {
        fail(`The LikeC4 toolchain at '${toolchainDirectory}' has a matching immutable marker but failed validation. It was left in place to protect active builds.`)
      }
    }

    const stagingDirectory = path.join(request.cacheRoot, 'staging', `toolchain-${toolchainHash}-${randomUUID()}`)
    await mkdir(stagingDirectory, { recursive: true })
    try {
      await writeFile(path.join(stagingDirectory, 'package.json'), packageBytes)
      await writeFile(path.join(stagingDirectory, 'package-lock.json'), lockBytes)
      console.log(`Restoring pinned LikeC4 toolchain ${directDependencies.likec4}.`)
      await runProcess(npm.executable, [...npm.prefix, 'ci', '--ignore-scripts', '--no-audit', '--no-fund'], { cwd: stagingDirectory })

      if (!await verifyToolchainVersions(stagingDirectory, directDependencies)) {
        fail('npm ci completed, but the installed LikeC4 toolchain does not match its pinned package versions.')
      }

      await writeFile(
        path.join(stagingDirectory, '.appsurface-likec4-ready.json'),
        JSON.stringify({ toolchainHash, nodeVersion: process.versions.node, npmVersion, platformIdentity }, null, 2),
      )
      await mkdir(path.dirname(toolchainDirectory), { recursive: true })
      await removeIncompleteToolchain(toolchainDirectory, toolchainHash)
      await rename(stagingDirectory, toolchainDirectory)
      return { toolchainDirectory, toolchainHash }
    } catch (error) {
      await rm(stagingDirectory, { recursive: true, force: true })
      throw error
    }
  })
}

async function verifyToolchainVersions(toolchainDirectory, directDependencies) {
  const issue = await findToolchainValidationIssue(toolchainDirectory, directDependencies, async packagePath =>
    JSON.parse(await readFile(packagePath, 'utf8')))
  if (!issue) return true

  if (issue.kind === 'package-version') {
    console.error(`Expected ${issue.packageName}@${issue.expectedVersion}, found ${issue.actualVersion ?? 'missing version'}.`)
  } else {
    console.error(`LikeC4 CLI entry is missing at '${issue.entryPath}'.`)
  }
  return false
}

async function listWorkspaceFiles(workspaceRoot) {
  if (!await fileExists(workspaceRoot)) {
    fail(`LikeC4 model workspace does not exist: ${workspaceRoot}`)
  }

  const results = []
  async function visit(directory, relativeDirectory, ancestorDirectories = new Set()) {
    const resolvedDirectory = await realpath(directory)
    if (ancestorDirectories.has(resolvedDirectory)) {
      fail(`LikeC4 model workspace contains a directory symlink cycle at '${relativeDirectory || '.'}'.`)
    }
    const nextAncestorDirectories = new Set(ancestorDirectories)
    nextAncestorDirectories.add(resolvedDirectory)
    const entries = await readdir(directory, { withFileTypes: true })
    entries.sort((left, right) => left.name.localeCompare(right.name))
    for (const entry of entries) {
      if (excludedModelDirectories.has(entry.name)) continue
      const absolutePath = path.join(directory, entry.name)
      const relativePath = path.posix.join(relativeDirectory, entry.name)
      if (entry.isDirectory()) {
        await visit(absolutePath, relativePath, nextAncestorDirectories)
      } else if (entry.isFile()) {
        results.push({ absolutePath, relativePath, type: 'file' })
      } else if (entry.isSymbolicLink()) {
        const linkTarget = await readlink(absolutePath)
        let targetStats
        try {
          targetStats = await stat(absolutePath)
        } catch (error) {
          if (error.code !== 'ENOENT' && error.code !== 'ELOOP') throw error
          results.push({ relativePath, type: 'unresolved-symlink', linkTarget })
          continue
        }

        if (targetStats.isDirectory()) {
          results.push({ relativePath, type: 'directory-symlink', linkTarget })
          await visit(absolutePath, relativePath, nextAncestorDirectories)
        } else if (targetStats.isFile()) {
          results.push({ absolutePath, relativePath, type: 'file', linkTarget })
        } else {
          results.push({ relativePath, type: 'special-symlink', linkTarget })
        }
      }
    }
  }

  await visit(workspaceRoot, '')
  return results
}

async function hashWorkspaceFiles(hash, prefix, files) {
  for (const file of files) {
    const recordName = `${prefix}:${file.relativePath}`
    hashRecord(hash, `${recordName}:type`, file.type)
    if (file.linkTarget !== undefined) {
      hashRecord(hash, `${recordName}:link-target`, file.linkTarget)
    }
    if (file.absolutePath) {
      hashRecord(hash, recordName, await readFile(file.absolutePath))
    }
  }
}

async function computeInputHash(request, toolchainHash) {
  const hash = createHash('sha256')
  hashRecord(hash, 'package-version', request.packageVersion)
  hashRecord(hash, 'configuration', request.configuration)
  hashRecord(hash, 'target-framework', request.targetFramework)
  hashRecord(hash, 'toolchain-hash', toolchainHash)

  for (const inputPath of [packageManifestPath, packageLockPath, viewerEntryPath]) {
    hashRecord(hash, path.basename(inputPath), await readFile(inputPath))
  }
  await hashWorkspaceFiles(hash, 'generator', await listWorkspaceFiles(path.join(assetsDirectory, 'scripts')))
  await hashWorkspaceFiles(hash, 'viewer', await listWorkspaceFiles(path.join(assetsDirectory, 'src')))

  for (const project of request.projects) {
    hashRecord(hash, `project:${project.name}`, project.path)
    hashRecord(hash, `project-upstream:${project.name}`, project.project ?? '')
    await hashWorkspaceFiles(hash, project.name, await listWorkspaceFiles(project.path))
  }

  return hash.digest('hex')
}

function isHash(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/.test(value)
}

async function readValidatedManifest(manifestPath, request, inputHash, toolchainHash) {
  try {
    const contents = await readFile(manifestPath)
    const manifest = JSON.parse(contents.toString('utf8'))
    if (manifest.schemaVersion !== manifestSchemaVersion
      || manifest.packageId !== 'ForgeTrust.AppSurface.Docs.LikeC4'
      || manifest.packageVersion !== request.packageVersion
      || !isHash(manifest.inputHash)
      || manifest.inputHash !== inputHash
      || manifest.toolchainHash !== toolchainHash
      || typeof manifest.generationVersion !== 'string'
      || !/^[A-Za-z0-9_-]{1,64}$/.test(manifest.generationVersion)
      || manifest.generationDirectory !== `generations/${manifest.generationVersion}`
      || !Array.isArray(manifest.projects)
      || manifest.projects.length !== request.projects.length
      || !Array.isArray(manifest.files)
      || manifest.files.length !== 1) {
      return null
    }

    const file = manifest.files[0]
    if (file.assetId !== manifest.generationVersion
      || file.path !== `assets/${file.assetId}.js`
      || !isHash(file.sha256)
      || !Number.isSafeInteger(file.size)
      || file.size < 1) {
      return null
    }

    const requestedProjectNames = new Set(request.projects.map(project => project.name))
    for (const project of manifest.projects) {
      if (!project || !requestedProjectNames.delete(project.name)
        || project.assetId !== file.assetId
        || !Array.isArray(project.views)
        || project.views.length === 0) {
        return null
      }

      const viewIds = new Set()
      for (const view of project.views) {
        if (!view || typeof view.id !== 'string' || view.id.trim() === ''
          || !supportedViewTypes.has(view.type)
          || viewIds.has(view.id)) {
          return null
        }
        viewIds.add(view.id)
      }
    }

    const generationRoot = path.join(path.dirname(manifestPath), manifest.generationDirectory)
    const assetBytes = await readFile(path.resolve(generationRoot, file.path))
    if (assetBytes.length !== file.size || sha256(assetBytes) !== file.sha256) return null
    return { manifest, contents }
  } catch {
    return null
  }
}

async function exportProject(project, index, toolchainDirectory, stagingDirectory) {
  const cliPath = path.join(toolchainDirectory, 'node_modules', 'likec4', 'bin', 'likec4.mjs')
  const modulePath = path.join(stagingDirectory, `project-${index}.mjs`)
  const jsonPath = path.join(stagingDirectory, `project-${index}.json`)
  const selectProject = project.project ? ['--project', project.project] : []

  await runProcess(process.execPath, [
    cliPath,
    'validate',
    project.path,
    ...selectProject,
  ], { cwd: toolchainDirectory })
  await runProcess(process.execPath, [
    cliPath,
    'gen',
    'react',
    project.path,
    '--output',
    modulePath,
    ...selectProject,
  ], { cwd: toolchainDirectory })
  await runProcess(process.execPath, [
    cliPath,
    'export',
    'json',
    project.path,
    '--pretty',
    '--outfile',
    jsonPath,
    ...selectProject,
  ], { cwd: toolchainDirectory })

  const exported = JSON.parse(await readFile(jsonPath, 'utf8'))
  const viewEntries = Object.entries(exported.views ?? {})
  if (viewEntries.length === 0) {
    fail(`LikeC4 project '${project.name}' exported no views.`)
  }

  const views = viewEntries.map(([key, view]) => {
    const id = view.id ?? key
    const type = view._type ?? view.type
    if (typeof id !== 'string' || !supportedViewTypes.has(type)) {
      fail(`LikeC4 project '${project.name}' contains an unsupported or malformed view record '${key}'.`)
    }
    const variant = type === 'dynamic' ? (view.variant === 'sequence' ? 'sequence' : 'diagram') : null
    return { id, title: typeof view.title === 'string' ? view.title : id, type, variant }
  })

  return {
    name: project.name,
    project: project.project,
    projectId: exported.projectId ?? exported.project?.id ?? project.project ?? 'default',
    views,
    modulePath,
  }
}

async function writeViewerEntry(stagingDirectory, projects, generationVersion) {
  const imports = projects.map((project, index) => `import * as project${index} from './project-${index}.mjs'`).join('\n')
  const models = projects.map((project, index) => {
    const views = project.views.map(view => [
      JSON.stringify(view.id),
      `{ type: ${JSON.stringify(view.type)}, variant: ${JSON.stringify(view.variant)} }`,
    ].join(', ')).map(entry => `[${entry}]`).join(', ')
    return `  [${JSON.stringify(project.name)}, { ReactLikeC4: project${index}.ReactLikeC4, views: new Map([${views}]) }],`
  }).join('\n')
  const source = await readFile(viewerEntryPath, 'utf8')
  const completedSource = source
    .replace('/* likec4-model-imports */', `${imports}\n\nconst models = new Map([\n${models}\n])`)
    .replace('__APPSURFACE_LIKEC4_ASSET_ID__', generationVersion)

  if (completedSource === source) {
    fail('The LikeC4 viewer entry is missing a generator replacement marker.')
  }
  const entryPath = path.join(stagingDirectory, 'viewer-entry.mjs')
  await writeFile(entryPath, completedSource)
  return entryPath
}

// Compare the snapshot with the same manifest bytes that were validated.
async function hasMatchingManifestSnapshot(outputRoot, { manifest, contents }) {
  const snapshotPath = path.join(outputRoot, manifest.generationDirectory, 'manifest.json')
  try {
    return (await readFile(snapshotPath)).equals(contents)
  } catch (error) {
    if (error.code === 'ENOENT') return false
    throw error
  }
}

// Promote only the declared assets and manifest. Compiler inputs stay in the workspace.
async function publishGeneration(outputRoot, workspace, manifest) {
  const publication = path.join(workspace, '.publication')
  await mkdir(publication)
  for (const file of manifest.files) {
    const destination = path.join(publication, file.path)
    await mkdir(path.dirname(destination), { recursive: true })
    await rename(path.join(workspace, file.path), destination)
  }

  const contents = `${JSON.stringify(manifest, null, 2)}\n`
  await writeFile(path.join(publication, 'manifest.json'), contents)
  const generationRoot = path.join(outputRoot, manifest.generationDirectory)
  await mkdir(path.dirname(generationRoot), { recursive: true })
  await rename(publication, generationRoot)

  const temporaryManifestPath = path.join(outputRoot, `.manifest-${randomUUID()}.json`)
  try {
    await writeFile(temporaryManifestPath, contents)
    await rename(temporaryManifestPath, path.join(outputRoot, generatedManifestName))
  } finally {
    await rm(temporaryManifestPath, { force: true })
  }
}

async function generate(request, toolchain) {
  await mkdir(request.outputRoot, { recursive: true })
  const manifestPath = path.join(request.outputRoot, generatedManifestName)

  return withFileLock(path.join(request.outputRoot, '.build-lock.sqlite'), async () => {
    const inputHash = await computeInputHash(request, toolchain.toolchainHash)
    const current = await readValidatedManifest(manifestPath, request, inputHash, toolchain.toolchainHash)
    if (current && await hasMatchingManifestSnapshot(request.outputRoot, current)) {
      console.log('LikeC4 inputs and generated assets are unchanged.')
      return current.manifest
    }

    const generationVersion = `g-${inputHash.slice(0, 32)}-${randomBytes(12).toString('hex')}`
    const stagingDirectory = path.join(request.outputRoot, '.staging', randomUUID())
    const generationDirectory = `generations/${generationVersion}`
    const assetId = generationVersion
    const assetPath = `assets/${assetId}.js`
    await mkdir(stagingDirectory, { recursive: true })

    try {
      const projects = []
      for (let index = 0; index < request.projects.length; index += 1) {
        projects.push(await exportProject(request.projects[index], index, toolchain.toolchainDirectory, stagingDirectory))
      }

      const viewerEntry = await writeViewerEntry(stagingDirectory, projects, generationVersion)
      const assetFilePath = path.join(stagingDirectory, assetPath)
      await mkdir(path.dirname(assetFilePath), { recursive: true })
      await bundleViewer({
        assetsDirectory,
        toolchainDirectory: toolchain.toolchainDirectory,
        stagingDirectory,
        viewerEntry,
        assetFilePath,
      })

      const currentInputHash = await computeInputHash(request, toolchain.toolchainHash)
      if (currentInputHash !== inputHash) {
        fail('A LikeC4 model or generator input changed during compilation. Retry the build after edits stop.')
      }

      const assetBytes = await readFile(assetFilePath)
      const manifest = {
        schemaVersion: manifestSchemaVersion,
        packageId: 'ForgeTrust.AppSurface.Docs.LikeC4',
        packageVersion: request.packageVersion,
        generationVersion,
        inputHash,
        toolchainHash: toolchain.toolchainHash,
        generationDirectory,
        projects: projects.map(project => ({
          name: project.name,
          project: project.project,
          projectId: project.projectId,
          assetId,
          views: project.views,
        })),
        files: [{
          assetId,
          path: assetPath,
          contentType: 'text/javascript; charset=utf-8',
          sha256: sha256(assetBytes),
          size: assetBytes.length,
        }],
        generatedUtc: new Date().toISOString(),
      }

      await publishGeneration(request.outputRoot, stagingDirectory, manifest)

      console.log(`Generated LikeC4 viewer ${generationVersion} for ${projects.length} project(s).`)
      return manifest
    } finally {
      await rm(stagingDirectory, { recursive: true, force: true })
    }
  })
}

async function main() {
  const requestPath = parseRequestPath(process.argv.slice(2))
  const request = await readRequest(requestPath)
  const toolchain = await acquireToolchain(request)
  const manifest = await generate(request, toolchain)
  if (request.resultPath) {
    await writeFile(request.resultPath, JSON.stringify({ generationDirectory: manifest.generationDirectory }))
  }
}

// Node loads the module through its physical path, while argv can retain a directory alias such as /var.
const invokedFile = process.argv[1] && await realpath(process.argv[1]).catch(() => null)
if (invokedFile && invokedFile === await realpath(fileURLToPath(import.meta.url))) {
  main().catch(error => {
    console.error(`ASLC4B003: ${error.message}`)
    process.exitCode = 1
  })
}

export {
  acquireFileLock,
  computeInputHash,
  readValidatedManifest,
  isToolchainReady,
  listWorkspaceFiles,
  publishGeneration,
  removeIncompleteToolchain,
  resolveNpmInvocation,
  verifyToolchainVersions,
}
