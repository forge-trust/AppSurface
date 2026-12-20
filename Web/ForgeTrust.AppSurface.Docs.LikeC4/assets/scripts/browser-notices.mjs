import { readFile, readdir } from 'node:fs/promises'
import path from 'node:path'

function packageDirectory(input, workingDirectory) {
  const segments = path.resolve(workingDirectory, input).split(path.sep)
  const modules = segments.lastIndexOf('node_modules')
  if (modules < 0 || modules + 1 >= segments.length) {
    return null
  }

  const name = segments[modules + 1]
  const length = name.startsWith('@') ? 2 : 1
  return segments.slice(0, modules + 1 + length).join(path.sep)
}

export async function collectBrowserNotices(metafiles, workingDirectory) {
  const packages = new Set()
  for (const metafile of metafiles) {
    for (const output of Object.values(metafile.outputs)) {
      for (const [input, contribution] of Object.entries(output.inputs)) {
        if (contribution.bytesInOutput === 0) {
          continue
        }

        const directory = packageDirectory(input, workingDirectory)
        if (directory) {
          packages.add(directory)
        }
      }
    }
  }

  const notices = await Promise.all([...packages].sort().map(async directory => {
    const manifest = JSON.parse(await readFile(path.join(directory, 'package.json'), 'utf8'))
    const filenames = (await readdir(directory, { withFileTypes: true }))
      .filter(entry => entry.isFile() && /^(licen[cs]e|notice|copying|ofl)([-_.]|$)/i.test(entry.name))
      .map(entry => entry.name)
      .sort()
    const licenseTexts = await Promise.all(filenames.map(filename => readFile(path.join(directory, filename), 'utf8')))
    return [`${manifest.name}@${manifest.version} (${manifest.license ?? 'see upstream notice'})`,
      ...licenseTexts.map((text, index) => `${filenames[index]}\n${text.trim()}`)].join('\n\n')
  }))

  const text = ['Third-party licenses for this generated LikeC4 viewer', ...notices].join('\n\n')
  return `\n/*!\n${text.replaceAll('*/', '* /')}\n*/\n`
}
