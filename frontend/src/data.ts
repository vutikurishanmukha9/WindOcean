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

export function groupTreemapEntries(entries: Entry[], allocatedBytes: number, pixelArea: number) {
  const positive = entries.filter(entry => Number.isFinite(entry.allocatedBytes) && entry.allocatedBytes > 0)
  const reported = Number.isFinite(allocatedBytes) ? allocatedBytes : 0
  const total = Math.max(reported, positive.reduce((sum, entry) => sum + entry.allocatedBytes, 0))
  // A tile smaller than the chart's four-pixel gaps cannot display useful detail.
  const minimumBytes = pixelArea > 0 ? total * 16 / pixelArea : 0
  const visible = positive.filter(entry => entry.allocatedBytes >= minimumBytes)
  const remainder = Math.max(0, total - visible.reduce((sum, entry) => sum + entry.allocatedBytes, 0))
  return { visible, total, remainder }
}

export function byteScale(bytes: number) {
  bytes = Math.abs(bytes)
  if (!Number.isFinite(bytes)) return 0
  return bytes >= 1000 ? Math.min(Math.floor(Math.log(bytes) / Math.log(1000)), byteUnits.length - 1) : 0
}

export function size(bytes: number, digits = 1) {
  if (!Number.isFinite(bytes)) return '—'
  const power = byteScale(bytes)
  return `${(bytes / 1000 ** power).toLocaleString(undefined, { maximumFractionDigits: power ? digits : 0 })} ${byteUnits[power]}`
}

const percentage = new Intl.NumberFormat(undefined, { style: 'percent', maximumFractionDigits: 1 })

export function storageShare(bytes: number, total: number) {
  if (!Number.isFinite(bytes) || !Number.isFinite(total)) return '-'
  const ratio = total > 0 ? Math.min(1, Math.max(0, bytes / total)) : 0
  if (ratio > 0 && ratio < 0.001) return `<${percentage.format(0.001)}`
  if (ratio < 1 && ratio > 0.999) return `>${percentage.format(0.999)}`
  return percentage.format(ratio)
}

export const usedBytes = (point: { totalBytes: number; freeBytes: number }) => Math.max(0, point.totalBytes - point.freeBytes)

export function scanDate(value: string | null | undefined) {
  if (!value) return 'No scans yet'
  const date = new Date(value)
  return Number.isFinite(date.getTime())
    ? new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(date)
    : 'Scan date unavailable'
}

export const number = (value: number) => value.toLocaleString()
