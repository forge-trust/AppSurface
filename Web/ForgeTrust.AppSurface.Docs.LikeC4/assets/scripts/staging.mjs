import { lstat, readdir, rm } from 'node:fs/promises'
import path from 'node:path'

const generatedDirectoryNamePattern = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/

/**
 * Removes interrupted staging directories with the given prefix and a generated UUID.
 * The caller must hold the lock for that prefix. Linked roots and entries are preserved.
 */
export async function removeAbandonedStaging(stagingRoot, prefix) {
  let stagingRootStats
  try {
    stagingRootStats = await lstat(stagingRoot)
  } catch (error) {
    if (error.code === 'ENOENT') return
    throw error
  }
  if (!stagingRootStats.isDirectory() || stagingRootStats.isSymbolicLink()) return

  const entries = await readdir(stagingRoot, { withFileTypes: true })
  for (const entry of entries) {
    if (!entry.isDirectory() || entry.isSymbolicLink() || !entry.name.startsWith(prefix)) continue
    if (!generatedDirectoryNamePattern.test(entry.name.slice(prefix.length))) continue

    await rm(path.join(stagingRoot, entry.name), { recursive: true, force: true })
  }
}
