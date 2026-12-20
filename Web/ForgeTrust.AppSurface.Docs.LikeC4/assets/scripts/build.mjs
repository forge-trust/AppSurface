import { createHash, randomBytes, randomUUID } from 'node:crypto'
import {
  mkdir,
  readFile,
  realpath,
  rename,
  rm,
  writeFile,
} from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import {
  assertGeneratedRootsOutsideModelInputs,
  assetsDirectory,
  computeInputHash,
  viewerEntryPath,
} from './build-inputs.mjs'
import { bundleViewer } from './bundle-viewer.mjs'
import { withFileLock } from './sqlite-file-lock.mjs'
import { removeAbandonedStaging } from './staging.mjs'
import { acquireToolchain } from './toolchain.mjs'

const generatedManifestName = 'manifest.json'
const integrationPackageId = 'ForgeTrust.AppSurface.Docs.LikeC4'
const manifestSchemaVersion = 1
const supportedViewTypes = new Set(['dynamic', 'element', 'deployment'])

function fail(message) {
  throw new Error(message)
}

function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex')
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
  await assertGeneratedRootsOutsideModelInputs(request)
  return request
}

function isHash(value) {
  return typeof value === 'string' && /^[0-9a-f]{64}$/.test(value)
}

function viewValidationError(views) {
  if (!Array.isArray(views) || views.length === 0) return 'expected at least one view'

  const ids = new Set()
  for (const view of views) {
    if (!view || typeof view.id !== 'string' || view.id.trim() === '') {
      return 'view IDs must be nonblank strings'
    }
    if (!supportedViewTypes.has(view.type)) {
      return `view ID ${JSON.stringify(view.id)} has an unsupported type`
    }
    if (ids.has(view.id)) return `duplicate view ID ${JSON.stringify(view.id)}`
    ids.add(view.id)
  }
  return null
}

// The writer and the cached manifest reader use the same generation-relative layout.
function generationPaths(generationVersion) {
  return {
    generationDirectory: `generations/${generationVersion}`,
    assetPath: `assets/${generationVersion}.js`,
  }
}

async function readValidatedManifest(manifestPath, request, inputHash, toolchainHash) {
  try {
    const contents = await readFile(manifestPath)
    const manifest = JSON.parse(contents.toString('utf8'))
    if (manifest.schemaVersion !== manifestSchemaVersion
      || manifest.packageId !== integrationPackageId
      || manifest.packageVersion !== request.packageVersion
      || !isHash(manifest.inputHash)
      || manifest.inputHash !== inputHash
      || manifest.toolchainHash !== toolchainHash
      || typeof manifest.generationVersion !== 'string'
      || !/^[A-Za-z0-9_-]{1,64}$/.test(manifest.generationVersion)
      || !Array.isArray(manifest.projects)
      || manifest.projects.length !== request.projects.length
      || !Array.isArray(manifest.files)
      || manifest.files.length !== 1) {
      return null
    }

    const { generationDirectory, assetPath } = generationPaths(manifest.generationVersion)
    const file = manifest.files[0]
    if (manifest.generationDirectory !== generationDirectory
      || file.assetId !== manifest.generationVersion
      || file.path !== assetPath
      || !isHash(file.sha256)
      || !Number.isSafeInteger(file.size)
      || file.size < 1) {
      return null
    }

    const requestedProjectNames = new Set(request.projects.map(project => project.name))
    for (const project of manifest.projects) {
      if (!project || !requestedProjectNames.delete(project.name)
        || project.assetId !== file.assetId
        || viewValidationError(project.views)) {
        return null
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

async function exportProject(project, index, toolchain, stagingDirectory) {
  const modulePath = path.join(stagingDirectory, `project-${index}.mjs`)
  const jsonPath = path.join(stagingDirectory, `project-${index}.json`)
  const selectProject = project.project ? ['--project', project.project] : []

  await toolchain.runLikeC4([
    'validate',
    project.path,
    ...selectProject,
  ])
  await toolchain.runLikeC4([
    'gen',
    'react',
    project.path,
    '--output',
    modulePath,
    ...selectProject,
  ])
  await toolchain.runLikeC4([
    'export',
    'json',
    project.path,
    '--pretty',
    '--outfile',
    jsonPath,
    ...selectProject,
  ])

  const exported = JSON.parse(await readFile(jsonPath, 'utf8'))
  const viewEntries = Object.entries(exported?.views ?? {})
  if (viewEntries.length === 0) {
    fail(`LikeC4 project '${project.name}' exported no views.`)
  }

  const views = viewEntries.map(([key, view]) => {
    const id = view?.id ?? key
    const type = view?._type ?? view?.type
    const variant = type === 'dynamic' ? (view?.variant === 'sequence' ? 'sequence' : 'diagram') : null
    return { id, title: typeof view?.title === 'string' ? view.title : id, type, variant }
  })
  const validationError = viewValidationError(views)
  if (validationError) {
    fail(`LikeC4 project '${project.name}' exported invalid views (${validationError}). Check the view IDs and types in the model.`)
  }

  return {
    name: project.name,
    project: project.project,
    projectId: exported.projectId ?? exported.project?.id ?? project.project ?? 'default',
    views,
  }
}

function renderViewerEntry(source, projects, generationVersion) {
  const importsMarker = '/* likec4-model-imports */'
  const assetMarker = '__APPSURFACE_LIKEC4_ASSET_ID__'
  for (const marker of [importsMarker, assetMarker]) {
    const index = source.indexOf(marker)
    if (index < 0 || index !== source.lastIndexOf(marker)) {
      fail('The LikeC4 viewer entry must contain exactly one of each generator marker. Check ' + marker)
    }
  }

  const imports = projects.map((project, index) => `import * as project${index} from './project-${index}.mjs'`).join('\n')
  const models = projects.map((project, index) => {
    const views = project.views.map(view => [
      JSON.stringify(view.id),
      `{ type: ${JSON.stringify(view.type)}, variant: ${JSON.stringify(view.variant)} }`,
    ].join(', ')).map(entry => `[${entry}]`).join(', ')
    return `  [${JSON.stringify(project.name)}, { ReactLikeC4: project${index}.ReactLikeC4, views: new Map([${views}]) }],`
  }).join('\n')
  // Insert model strings last and literally, even if a view ID contains a marker or $&.
  return source
    .replace(assetMarker, () => generationVersion)
    .replace(importsMarker, () => `${imports}\n\nconst models = new Map([\n${models}\n])`)
}

async function writeViewerEntry(stagingDirectory, projects, generationVersion) {
  const source = await readFile(viewerEntryPath, 'utf8')
  const completedSource = renderViewerEntry(source, projects, generationVersion)
  const entryPath = path.join(stagingDirectory, 'viewer-entry.mjs')
  await writeFile(entryPath, completedSource)
  return entryPath
}

// Compare the snapshot with the same manifest bytes that were validated.
async function hasMatchingManifestSnapshot(outputRoot, { manifest, contents }) {
  const snapshotPath = path.join(outputRoot, manifest.generationDirectory, generatedManifestName)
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
  await writeFile(path.join(publication, generatedManifestName), contents)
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
  const outputKey = sha256(await realpath(request.outputRoot)).slice(0, 16)

  return withFileLock(path.join(request.outputRoot, '.build-lock.sqlite'), async () => {
    await removeAbandonedStaging(path.join(request.outputRoot, '.staging'), `generation-${outputKey}-`)
    const inputHash = await computeInputHash(request, toolchain.toolchainHash)
    const current = await readValidatedManifest(manifestPath, request, inputHash, toolchain.toolchainHash)
    if (current && await hasMatchingManifestSnapshot(request.outputRoot, current)) {
      console.log('LikeC4 inputs and generated assets are unchanged.')
      return current.manifest
    }

    const generationVersion = `g-${inputHash.slice(0, 32)}-${randomBytes(12).toString('hex')}`
    const stagingDirectory = path.join(request.outputRoot, '.staging', `generation-${outputKey}-${randomUUID()}`)
    const { generationDirectory, assetPath } = generationPaths(generationVersion)
    const assetId = generationVersion
    await mkdir(stagingDirectory, { recursive: true })

    try {
      const projects = []
      for (let index = 0; index < request.projects.length; index += 1) {
        projects.push(await exportProject(request.projects[index], index, toolchain, stagingDirectory))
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
        packageId: integrationPackageId,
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
  const toolchain = await acquireToolchain(request, assetsDirectory)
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

export { assertGeneratedRootsOutsideModelInputs, computeInputHash, listWorkspaceFiles } from './build-inputs.mjs'
export { exportProject, publishGeneration, readValidatedManifest, renderViewerEntry }
