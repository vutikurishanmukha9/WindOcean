import type { AppDetails, AppTotal, Drive, Entry, HistoryPoint, Overview } from './data'

const gb = 1_000_000_000
export const demoDrives: Drive[] = [
  { root: 'C:\\', label: 'Windows', format: 'NTFS', totalBytes: 512 * gb, freeBytes: 84 * gb },
  { root: 'D:\\', label: 'Data', format: 'NTFS', totalBytes: 1000 * gb, freeBytes: 655 * gb },
]

const allApps: AppTotal[] = [
  { id: 'docker', name: 'Docker Desktop', publisher: 'Docker', allocatedBytes: 54.2 * gb, installationBytes: 2.1 * gb, source: 'Known paths', files: 32_414 },
  { id: 'visual-studio', name: 'Visual Studio', publisher: 'Microsoft', allocatedBytes: 32.5 * gb, installationBytes: 18.7 * gb, source: 'Windows Registry', files: 82_050 },
  { id: 'chrome', name: 'Google Chrome', publisher: 'Google', allocatedBytes: 18.7 * gb, installationBytes: 0.6 * gb, source: 'Windows Registry', files: 16_115 },
  { id: 'vscode', name: 'Visual Studio Code', publisher: 'Microsoft', allocatedBytes: 14.3 * gb, installationBytes: 0.6 * gb, source: 'Known paths', files: 48_073 },
  { id: 'steam', name: 'Steam', publisher: 'Valve', allocatedBytes: 9.8 * gb, installationBytes: 1.2 * gb, source: 'Windows Registry', files: 5_094 },
]

export const demoApps = (root: string) => root === 'C:\\' ? allApps : allApps.filter(app => app.id === 'steam')

export function demoOverview(root: string): Overview {
  const drive = demoDrives.find(item => item.root === root) ?? demoDrives[0]
  const primary = drive.root === 'C:\\'
  const values = primary ? [164, 96, 86, 52, 20, 10] : [10, 251, 0, 2, 72, 10]
  const categories = ['Applications', 'Personal files', 'Windows & system', 'Caches & temporary', 'Developer storage', 'Other']
    .map((category, index) => ({ category, bytes: values[index] * gb })).filter(item => item.bytes > 0)
  return {
    scan: {
      id: 'sample', root, status: 'completed', startedAt: new Date(Date.now() - 3_600_000).toISOString(),
      finishedAt: new Date(Date.now() - 3_570_000).toISOString(), files: primary ? 284_619 : 38_341,
      directories: primary ? 32_146 : 7_204, allocatedBytes: drive.totalBytes - drive.freeBytes,
      issues: primary ? 3 : 0, reparsePoints: primary ? 22 : 0, message: null,
    }, activeScan: null, categories, applications: demoApps(root),
    issues: primary ? [{ path: 'C:\\System Volume Information', reason: 'Access denied.' }] : [],
  }
}

function entry(id: number, parentId: number, path: string, amount: number, kind: Entry['kind'], category: string, hidden = false, app: string | null = null): Entry {
  return {
    id, parentId, name: path.split('\\').filter(Boolean).at(-1) ?? path, path, kind, allocatedBytes: amount * gb,
    logicalBytes: amount * gb, hidden, category, applicationId: app, component: null, confidence: app ? 'High' : null,
  }
}

export function demoEntries(root: string) {
  const primary = root === 'C:\\'
  const rows = [
    entry(1, 0, root, primary ? 428 : 345, 'directory', 'Other'),
    entry(2, 1, root + 'Users', 197, 'directory', 'Personal files'),
    entry(3, 1, root + 'Windows', 86, 'directory', 'Windows & system'),
    entry(4, 1, root + 'Program Files', 74, 'directory', 'Applications'),
    entry(5, 1, root + 'ProgramData', 49, 'directory', 'App data', true),
    entry(6, 1, root + 'Projects', primary ? 22 : 72, 'directory', 'Developer storage'),
    entry(7, 2, root + 'Users\\Developer', 197, 'directory', 'Personal files'),
    entry(8, 7, root + 'Users\\Developer\\AppData', 92, 'directory', 'App data', true),
    entry(9, 8, root + 'Users\\Developer\\AppData\\Local\\Docker\\wsl\\docker_data.vhdx', 48.6, 'file', 'Developer storage', true, 'docker'),
    entry(10, 8, root + 'Users\\Developer\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Cache\\data_3', 4.2, 'file', 'Caches & temporary', true, 'chrome'),
    entry(11, 7, root + 'Users\\Developer\\Documents\\archive.zip', 12.7, 'file', 'Personal files'),
    entry(12, 6, root + 'Projects\\sandbox.vhdx', 9.4, 'file', 'Developer storage'),
    entry(13, 7, root + 'Users\\Developer\\.vscode\\extensions', 4.5, 'directory', 'Developer storage', true, 'vscode'),
    entry(14, 4, root + 'Program Files\\Docker\\Docker\\Docker Desktop.exe', 2.1, 'file', 'Applications', false, 'docker'),
    entry(15, 6, root + 'Projects\\assets-backup.zip', 5.1, 'file', 'Developer storage'),
    entry(16, 1, root + 'SteamLibrary', 9.8, 'directory', 'Applications'),
    entry(17, 16, root + 'SteamLibrary\\steam.exe', 1.2, 'file', 'Applications', false, 'steam'),
    entry(18, 16, root + 'SteamLibrary\\depotcache.blob', 8.6, 'file', 'Caches & temporary', false, 'steam'),
  ]
  return primary ? rows : rows.filter(row => [1, 6, 12, 15, 16, 17, 18].includes(row.id))
}

export function demoDetails(root: string, id: string): AppDetails | undefined {
  const application = demoApps(root).find(app => app.id === id)
  if (!application) return
  const rest = Math.max(0, application.allocatedBytes - application.installationBytes)
  const breakdown: [string, number][] = id === 'vscode'
    ? [['Extensions', 4.5 * gb], ['Workspace storage', 3.8 * gb], ['Cache', 4.7 * gb], ['Logs', 0.7 * gb]]
    : [['Application data', rest * 0.8], ['Cache', rest * 0.2]]
  return {
    application,
    components: [['Installation', application.installationBytes] as [string, number], ...breakdown]
      .map(([component, bytes]) => ({ component, bytes, confidence: 'High' })),
    entries: demoEntries(root).filter(item => item.applicationId === id && item.kind === 'file'),
  }
}

export function demoHistory(drive: Drive): HistoryPoint[] {
  return [28, 23, 25, 12, 9, 3, 0].map((delta, index, values) => ({
    id: `demo-${index}`, finishedAt: new Date(Date.now() - (values.length - index - 1) * 86_400_000).toISOString(),
    totalBytes: drive.totalBytes, freeBytes: drive.freeBytes + delta * gb, indexedBytes: drive.totalBytes - drive.freeBytes - delta * gb,
  }))
}
