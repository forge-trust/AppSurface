import { spawn } from 'node:child_process'
import { createHash, randomUUID } from 'node:crypto'
import { access, mkdir, readFile, rename, rm, writeFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import path from 'node:path'
import { pathToFileURL } from 'node:url'
import { withFileLock } from './sqlite-file-lock.mjs'
import { removeAbandonedStaging } from './staging.mjs'

const toolchainMarkerName = '.appsurface-likec4-ready.json'

function fail(message) {
  throw new Error(message)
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
  const minimum = '22.24.0'
  if (compareVersions(parseVersion(process.versions.node), parseVersion(minimum)) < 0) {
    fail(`Node.js ${minimum} or newer is required. Current version is ${process.versions.node}.`)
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

function getLikeC4CliPath(toolchainDirectory) {
  return path.join(toolchainDirectory, 'node_modules', 'likec4', 'bin', 'likec4.mjs')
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

  const likeC4EntryPath = getLikeC4CliPath(toolchainDirectory)
  if (!await fileExists(likeC4EntryPath)) {
    return { kind: 'likec4-entry', entryPath: likeC4EntryPath }
  }

  return null
}

async function isToolchainReady(toolchainDirectory, toolchainHash, directDependencies) {
  const marker = await readCacheJson(path.join(toolchainDirectory, toolchainMarkerName))
  if (marker?.toolchainHash !== toolchainHash) return false
  const issue = await findToolchainValidationIssue(toolchainDirectory, directDependencies, readCacheJson)
  return issue === null
}

// A matching marker identifies an immutable toolchain that another build may be using.
async function assertToolchainIsReplaceable(toolchainDirectory, toolchainHash) {
  const marker = await readCacheJson(path.join(toolchainDirectory, toolchainMarkerName))
  if (marker?.toolchainHash === toolchainHash) {
    fail(`The LikeC4 toolchain at '${toolchainDirectory}' has a matching immutable marker but failed validation. It was left in place to protect active builds.`)
  }
}

async function removeIncompleteToolchain(toolchainDirectory, toolchainHash) {
  if (!await fileExists(toolchainDirectory)) return

  await assertToolchainIsReplaceable(toolchainDirectory, toolchainHash)
  await rm(toolchainDirectory, { recursive: true, force: true })
}

/**
 * Resolves the pinned toolchain, restoring it under its cache lock when needed.
 * The returned command runner uses the same installation for all model operations.
 */
export async function acquireToolchain(request, assetsDirectory) {
  const packageManifestPath = path.join(assetsDirectory, 'package.json')
  const packageLockPath = path.join(assetsDirectory, 'package-lock.json')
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
  const toolchainHash = createHash('sha256').update([
    packageBytes,
    lockBytes,
    process.versions.node,
    npmVersion,
    platformIdentity,
  ].join('\0')).digest('hex')
  const toolchainDirectory = path.join(request.cacheRoot, 'toolchains', toolchainHash)
  const toolchain = {
    toolchainDirectory,
    toolchainHash,
    // Use the same pinned parser as the CLI so JSON5 and executable configs resolve includes identically.
    async documentPaths(project) {
      const resolve = createRequire(path.join(toolchainDirectory, 'package.json')).resolve
      const { LikeC4 } = await import(pathToFileURL(resolve('likec4')).href)
      const workspace = await LikeC4.fromWorkspace(project.path, {
        logger: false,
        includeProjects: project.project ?? undefined,
      })
      try {
        return workspace.documentPaths()
      } finally {
        await workspace.dispose()
      }
    },
    runLikeC4(argumentsList) {
      return runProcess(process.execPath, [getLikeC4CliPath(toolchainDirectory), ...argumentsList], { cwd: toolchainDirectory })
    },
  }

  return withFileLock(path.join(request.cacheRoot, 'locks', `toolchain-${toolchainHash}.sqlite`), async () => {
    await removeAbandonedStaging(path.join(request.cacheRoot, 'staging'), `toolchain-${toolchainHash}-`)
    if (await isToolchainReady(toolchainDirectory, toolchainHash, directDependencies)) {
      console.log(`Using prewarmed LikeC4 toolchain ${toolchainHash}.`)
      return toolchain
    }
    if (await fileExists(toolchainDirectory)) {
      await assertToolchainIsReplaceable(toolchainDirectory, toolchainHash)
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
        path.join(stagingDirectory, toolchainMarkerName),
        JSON.stringify({ toolchainHash, nodeVersion: process.versions.node, npmVersion, platformIdentity }, null, 2),
      )
      await mkdir(path.dirname(toolchainDirectory), { recursive: true })
      await removeIncompleteToolchain(toolchainDirectory, toolchainHash)
      await rename(stagingDirectory, toolchainDirectory)
      return toolchain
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

export {
  isToolchainReady,
  removeIncompleteToolchain,
  resolveNpmInvocation,
  verifyToolchainVersions,
}
