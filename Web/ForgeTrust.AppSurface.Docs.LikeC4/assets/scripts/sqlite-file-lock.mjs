import { mkdir } from 'node:fs/promises'
import path from 'node:path'

const lockWaitMilliseconds = 30 * 60 * 1000
const lockPollMilliseconds = 500

// The database file is permanent. SQLite releases the transaction's OS lock when
// this Node process exits, including when it is killed. A suspended process retains the lock.
export async function acquireFileLock(lockPath, {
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
  throw new Error(`Timed out waiting for the LikeC4 lock database '${lockPath}'. Check for another active build. The lock file must remain in place.`)
}

export async function withFileLock(lockPath, operation) {
  const release = await acquireFileLock(lockPath)
  try {
    return await operation()
  } finally {
    release()
  }
}
