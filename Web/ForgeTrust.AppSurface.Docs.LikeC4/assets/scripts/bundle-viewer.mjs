import { readFile, writeFile } from 'node:fs/promises'
import path from 'node:path'
import { pathToFileURL } from 'node:url'
import { collectBrowserNotices } from './browser-notices.mjs'

function archiveStylesPlugin(assetsDirectory, nodeModulesDirectory) {
  return {
    name: 'appsurface-likec4-archive-styles',
    setup(builder) {
      const shimNamespace = 'appsurface-likec4-archive-styles'
      const reactRuntime = path.join(nodeModulesDirectory, 'react', 'jsx-runtime.js')
      const adapterPath = path.join(assetsDirectory, 'src', 'archive-style.mjs')

      builder.onResolve({ filter: /^react\/jsx-runtime$/ }, ({ importer }) => {
        const normalizedImporter = importer.replaceAll(path.sep, '/')
        const isLikeC4StyleModule = normalizedImporter.includes('/node_modules/likec4/react/')
        const isMantineStyleModule = normalizedImporter.includes('/node_modules/@mantine/')
        if (!isLikeC4StyleModule && !isMantineStyleModule) return undefined
        return { path: 'jsx-runtime', namespace: shimNamespace }
      })

      builder.onLoad({ filter: /.*/, namespace: shimNamespace }, () => ({
        loader: 'js',
        resolveDir: nodeModulesDirectory,
        contents: [
          `import { jsx as rawJsx, jsxs as rawJsxs, Fragment } from ${JSON.stringify(reactRuntime)}`,
          `import { ArchiveStyle } from ${JSON.stringify(adapterPath)}`,
          'export { Fragment }',
          'export const jsx = (type, props, key) => rawJsx(type === "style" ? ArchiveStyle : type, props, key)',
          'export const jsxs = (type, props, key) => rawJsxs(type === "style" ? ArchiveStyle : type, props, key)',
        ].join('\n'),
      }))
    },
  }
}

/** Bundles the generated viewer with archive-compatible styles and appends its dependency notices. */
export async function bundleViewer({ assetsDirectory, toolchainDirectory, stagingDirectory, viewerEntry, assetFilePath }) {
  const nodeModulesDirectory = path.join(toolchainDirectory, 'node_modules')
  const { build } = await import(pathToFileURL(path.join(nodeModulesDirectory, 'esbuild', 'lib', 'main.js')).href)
  const buildResult = await build({
    absWorkingDir: stagingDirectory,
    entryPoints: [viewerEntry],
    outfile: assetFilePath,
    bundle: true,
    format: 'esm',
    platform: 'browser',
    target: ['es2022'],
    minify: true,
    legalComments: 'inline',
    metafile: true,
    // The generated entry lives alongside the models in staging, outside the module's source folder.
    alias: { '@appsurface/likec4': path.join(assetsDirectory, 'src') },
    nodePaths: [nodeModulesDirectory],
    define: {
      'import.meta.env.DEV': 'false',
      'import.meta.env.MODE': '"production"',
      'process.env.NODE_ENV': '"production"',
    },
    plugins: [archiveStylesPlugin(assetsDirectory, nodeModulesDirectory)],
    loader: {
      '.gif': 'dataurl',
      '.jpeg': 'dataurl',
      '.jpg': 'dataurl',
      '.png': 'dataurl',
      '.svg': 'dataurl',
      '.webp': 'dataurl',
      '.woff': 'dataurl',
      '.woff2': 'binary',
    },
  })
  const browserNotices = await collectBrowserNotices([buildResult.metafile], stagingDirectory)
  await writeFile(assetFilePath, `${await readFile(assetFilePath, 'utf8')}${browserNotices}`)
}
