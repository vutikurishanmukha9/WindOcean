export type Drive = { root: string; label: string; format: string; totalBytes: number; freeBytes: number }
export type Scan = {
  id: string; root: string; status: string; startedAt: string; finishedAt: string | null
  files: number; directories: number; allocatedBytes: number; issues: number; reparsePoints: number; message: string | null
}
export type AppTotal = {
  id: string; name: string; publisher: string; source: string; allocatedBytes: number; installationBytes: number; files: number
}
export type Category = { category: string; bytes: number }
export type Entry = {
  id: number; parentId: number; name: string; path: string; kind: 'directory' | 'file'
  logicalBytes: number; allocatedBytes: number; hidden: boolean; category: string
  applicationId: string | null; component: string | null; confidence: string | null
}
export type DirectoryContents = { directory: Entry; entries: Entry[]; total: number }
export type AppDetails = {
  application: AppTotal; components: { component: string; confidence: string; bytes: number }[]; entries: Entry[]
}
export type HistoryPoint = { id: string; finishedAt: string; totalBytes: number; freeBytes: number; indexedBytes: number }
export type Overview = {
  scan: Scan | null; activeScan: Scan | null; categories: Category[]; applications: AppTotal[]
  issues: { path: string; reason: string }[]
}

export const byteUnits = ['B', 'KB', 'MB', 'GB', 'TB', 'PB']

export function byteScale(bytes: number) {
  return bytes >= 1000 ? Math.min(Math.floor(Math.log(bytes) / Math.log(1000)), byteUnits.length - 1) : 0
}

export function size(bytes: number, digits = 1) {
  const power = byteScale(bytes)
  return `${(bytes / 1000 ** power).toLocaleString(undefined, { maximumFractionDigits: power ? digits : 0 })} ${byteUnits[power]}`
}

const percentage = new Intl.NumberFormat(undefined, { style: 'percent', maximumFractionDigits: 1 })

export function storageShare(bytes: number, total: number) {
  const ratio = total > 0 ? bytes / total : 0
  if (ratio > 0 && ratio < 0.001) return `<${percentage.format(0.001)}`
  if (ratio < 1 && ratio > 0.999) return `>${percentage.format(0.999)}`
  return percentage.format(ratio)
}

export const usedBytes = (point: { totalBytes: number; freeBytes: number }) => Math.max(0, point.totalBytes - point.freeBytes)

export function scanDate(value: string | null | undefined) {
  return value ? new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(new Date(value)) : 'No scans yet'
}

export const number = (value: number) => value.toLocaleString()
export const ongoing = (scan: Scan | null) => scan?.status === 'queued' || scan?.status === 'running'
let token: string | undefined
export async function connect() {
  const response = await fetch('/api/session', { headers: { 'X-Windocean-Client': 'local-ui' }, cache: 'no-store' })
  if (!response.ok || !response.headers.get('content-type')?.includes('application/json')) {
    throw new Error('The local scanning agent is unavailable.')
  }
  token = (await response.json() as { token: string }).token
}

export async function api<T>(path: string, options: RequestInit = {}): Promise<T> {
  const headers = new Headers(options.headers)
  headers.set('X-Windocean-Session', token ?? '')
  if (options.body) headers.set('Content-Type', 'application/json')
  const response = await fetch(`/api${path}`, { ...options, headers, cache: 'no-store' })
  if (!response.ok) {
    const body = await response.json().catch(() => null)
    throw new Error(body?.message ?? body?.detail ?? `The local request failed (${response.status}).`)
  }
  if (response.status === 204 || !response.headers.get('content-type')?.includes('application/json')) {
    return undefined as T
  }
  return response.json()
}

export async function events(id: string, signal: AbortSignal, update: (scan: Scan) => void) {
  const response = await fetch(`/api/scans/${id}/events`, { headers: { 'X-Windocean-Session': token ?? '' }, signal })
  if (!response.ok || !response.body) throw new Error('Live scan progress is unavailable.')
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader()
  let buffer = ''
  try {
    while (true) {
      const { done, value } = await reader.read()
      if (done) return
      buffer += value
      const messages = buffer.split('\n\n')
      buffer = messages.pop() ?? ''
      for (const message of messages) {
        if (message.startsWith('data: ')) update(JSON.parse(message.slice(6)) as Scan)
      }
    }
  } finally {
    reader.releaseLock()
  }
}
