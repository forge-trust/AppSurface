import { createHash } from 'node:crypto'
import { access, lstat, readFile, readdir, readlink, realpath, stat } from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

export const assetsDirectory = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const packageManifestPath = path.join(assetsDirectory, 'package.json')
const packageLockPath = path.join(assetsDirectory, 'package-lock.json')
export const viewerEntryPath = path.join(assetsDirectory, 'src', 'viewer-entry.mjs')
const excludedModelDirectories = new Set(['.git', 'bin', 'node_modules', 'obj'])

function hashRecord(hash, name, value) {
  hash.update(name)
  hash.update('\0')
  hash.update(value)
  hash.update('\0')
}

async function resolvePathWithMissingSegments(filePath) {
  let currentPath = path.resolve(filePath)
  const missingSegments = []
  const followedLinks = new Set()

  while (true) {
    try {
      return path.resolve(await realpath(currentPath), ...missingSegments.reverse())
    } catch (error) {
      if (error.code !== 'ENOENT' && error.code !== 'ENOTDIR') throw error
    }

    let entry
    try {
      entry = await lstat(currentPath)
    } catch (error) {
      if (error.code !== 'ENOENT' && error.code !== 'ENOTDIR') throw error
    }

    // A dangling link can become live when a generated root is created.
    if (entry?.isSymbolicLink()) {
      if (followedLinks.has(currentPath)) {
        const error = new Error(`Symbolic link cycle at '${currentPath}'.`)
        error.code = 'ELOOP'
        throw error
      }
      followedLinks.add(currentPath)
      currentPath = path.resolve(path.dirname(currentPath), await readlink(currentPath))
      continue
    }

    const parentPath = path.dirname(currentPath)
    if (parentPath === currentPath) throw new Error(`Could not resolve '${filePath}'.`)
    missingSegments.push(path.basename(currentPath))
    currentPath = parentPath
  }
}

function isSameOrNestedPath(root, candidate) {
  const relativePath = path.relative(root, candidate)
  return relativePath === ''
    || (relativePath !== '..'
      && !relativePath.startsWith(`..${path.sep}`)
      && !path.isAbsolute(relativePath))
}

async function resolveGeneratedRoots(request) {
  const roots = [
    ['AppSurfaceDocsLikeC4OutputRoot', request.outputRoot],
    ['AppSurfaceDocsLikeC4ToolchainCacheRoot', request.cacheRoot],
  ]
  return Promise.all(roots.filter(([, root]) => typeof root === 'string' && root !== '').map(async ([propertyName, root]) => ({
    propertyName,
    root,
    resolvedRoot: await resolvePathWithMissingSegments(root),
  })))
}

function assertPathOutsideGeneratedRoots(resolvedPath, workspaceRoot, relativePath, generatedRoots) {
  for (const generatedRoot of generatedRoots) {
    let overlaps = isSameOrNestedPath(generatedRoot.resolvedRoot, resolvedPath)
    if (!overlaps && isSameOrNestedPath(resolvedPath, generatedRoot.resolvedRoot)) {
      const relativePathToRoot = path.relative(resolvedPath, generatedRoot.resolvedRoot)
      const entersExcludedDirectory = relativePathToRoot.split(path.sep).some(segment => excludedModelDirectories.has(segment))
      overlaps = !entersExcludedDirectory
    }
    if (overlaps) {
      throw new Error(`${generatedRoot.propertyName} '${generatedRoot.root}' overlaps LikeC4 model workspace '${workspaceRoot}' through '${relativePath || '.'}' in a path that contributes to its input fingerprint.`)
    }
  }
}

/**
 * Rejects generated roots reachable through model inputs, including symlinks.
 * Check before acquiring the toolchain and repeat the check while hashing.
 */
export async function assertGeneratedRootsOutsideModelInputs(request) {
  const generatedRoots = await resolveGeneratedRoots(request)
  for (const project of request.projects) {
    const resolvedWorkspace = await resolvePathWithMissingSegments(project.path)
    assertPathOutsideGeneratedRoots(resolvedWorkspace, project.path, '', generatedRoots)
    try {
      await access(project.path)
    } catch (error) {
      if (error.code === 'ENOENT') continue
      throw error
    }
    await walkWorkspace(project.path, generatedRoots, false)
  }
}

async function walkWorkspace(workspaceRoot, generatedRoots, collectFiles) {
  try {
    await access(workspaceRoot)
  } catch (error) {
    if (error.code === 'ENOENT') {
      throw new Error(`LikeC4 model workspace does not exist: ${workspaceRoot}`)
    }
    throw error
  }

  const results = []
  async function visit(directory, relativeDirectory, ancestorDirectories = new Set()) {
    const resolvedDirectory = await realpath(directory)
    if (ancestorDirectories.has(resolvedDirectory)) {
      throw new Error(`LikeC4 model workspace contains a directory symlink cycle at '${relativeDirectory || '.'}'.`)
    }
    assertPathOutsideGeneratedRoots(resolvedDirectory, workspaceRoot, relativeDirectory, generatedRoots)
    const nextAncestorDirectories = new Set(ancestorDirectories)
    nextAncestorDirectories.add(resolvedDirectory)
    const entries = await readdir(directory, { withFileTypes: true })
    entries.sort((left, right) => left.name.localeCompare(right.name))
    for (const entry of entries) {
      if (excludedModelDirectories.has(entry.name)) continue
      const absolutePath = path.join(directory, entry.name)
      const relativePath = path.posix.join(relativeDirectory, entry.name)

      // A traversed alias can reach a generated tree outside the workspace.
      if (entry.isSymbolicLink() && generatedRoots.length > 0) {
        let resolvedTarget
        try {
          resolvedTarget = await resolvePathWithMissingSegments(absolutePath)
        } catch (error) {
          if (error.code !== 'ELOOP') throw error
        }
        if (resolvedTarget) {
          assertPathOutsideGeneratedRoots(resolvedTarget, workspaceRoot, relativePath, generatedRoots)
        }
      }
      if (entry.isDirectory()) {
        await visit(absolutePath, relativePath, nextAncestorDirectories)
      } else if (entry.isFile()) {
        if (collectFiles) results.push({ absolutePath, relativePath, type: 'file' })
      } else if (entry.isSymbolicLink()) {
        const linkTarget = await readlink(absolutePath)
        let targetStats
        try {
          targetStats = await stat(absolutePath)
        } catch (error) {
          if (error.code !== 'ENOENT' && error.code !== 'ELOOP') throw error
          if (collectFiles) results.push({ relativePath, type: 'unresolved-symlink', linkTarget })
          continue
        }

        if (targetStats.isDirectory()) {
          if (collectFiles) results.push({ relativePath, type: 'directory-symlink', linkTarget })
          await visit(absolutePath, relativePath, nextAncestorDirectories)
        } else if (targetStats.isFile()) {
          if (collectFiles) results.push({ absolutePath, relativePath, type: 'file', linkTarget })
        } else if (collectFiles) {
          results.push({ relativePath, type: 'special-symlink', linkTarget })
        }
      }
    }
  }

  await visit(workspaceRoot, '')
  return results
}

export async function listWorkspaceFiles(workspaceRoot) {
  return walkWorkspace(workspaceRoot, [], true)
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

/** Fingerprint local assets and all model documents resolved by the pinned compiler, including shared sources. */
export async function computeInputHash(request, toolchain) {
  const hash = createHash('sha256')
  hashRecord(hash, 'package-version', request.packageVersion)
  hashRecord(hash, 'configuration', request.configuration)
  hashRecord(hash, 'target-framework', request.targetFramework)
  hashRecord(hash, 'toolchain-hash', toolchain.toolchainHash)

  for (const inputPath of [packageManifestPath, packageLockPath, viewerEntryPath]) {
    hashRecord(hash, path.basename(inputPath), await readFile(inputPath))
  }
  await hashWorkspaceFiles(hash, 'generator', await listWorkspaceFiles(path.join(assetsDirectory, 'scripts')))
  await hashWorkspaceFiles(hash, 'viewer', await listWorkspaceFiles(path.join(assetsDirectory, 'src')))

  const generatedRoots = await resolveGeneratedRoots(request)
  for (const project of request.projects) {
    hashRecord(hash, `project:${project.name}`, project.path)
    hashRecord(hash, `project-upstream:${project.name}`, project.project ?? '')
    const files = await walkWorkspace(project.path, generatedRoots, true)
    await hashWorkspaceFiles(hash, project.name, files)

    // Record membership as well as bytes. An include can change which files participate in the model.
    const localPaths = new Set(files.map(file => file.absolutePath))
    for (const document of (await toolchain.documentPaths(project)).toSorted()) {
      hashRecord(hash, `document:${project.name}`, document)
      if (localPaths.has(document)) continue
      assertPathOutsideGeneratedRoots(await realpath(document), project.path, document, generatedRoots)
      hashRecord(hash, `included:${project.name}:${document}`, await readFile(document))
    }
  }

  return hash.digest('hex')
}
