export type PackageKind = 'installer' | 'portable'

export type WindowsPackage = {
  kind: PackageKind
  name: string
  href: string
  bytes?: number
  sha256?: string
}

export type WindowsRelease = {
  version: string
  packages: WindowsPackage[]
}

export function downloadName(file: WindowsPackage) {
  return new URL(file.href, window.location.href).origin === window.location.origin ? file.name : undefined
}

export async function loadWindowsRelease(signal: AbortSignal): Promise<WindowsRelease | null> {
  const base = new URL(import.meta.env.BASE_URL, window.location.href)
  const configured = import.meta.env.DEV ? import.meta.env.VITE_DOWNLOADS_BASE : undefined
  const directory = new URL(configured ? `${configured.replace(/\/+$/, '')}/` : 'downloads/', base)
  if (directory.protocol !== 'https:' && directory.protocol !== 'http:') return null
  const response = await fetch(new URL('release.json', directory), { signal })
  const contentType = response.headers.get('Content-Type')?.split(';', 1)[0]?.trim().toLowerCase()
  if (!response.ok || (contentType !== 'application/json' && !contentType?.endsWith('+json'))) return null
  let manifest
  try { manifest = await response.json() } catch (error) {
    if (signal.aborted) throw error
    return null
  }
  if (typeof manifest?.version !== 'string' || !/^\d+\.\d+\.\d+$/.test(manifest.version) ||
      !Array.isArray(manifest.packages)) return null

  const packages: WindowsPackage[] = []
  const seen = new Set<PackageKind>()
  for (const file of manifest.packages) {
    if (!file || (file.kind !== 'installer' && file.kind !== 'portable')) continue
    if (seen.has(file.kind)) continue
    const extension = file.kind === 'installer' ? '.exe' : '.zip'
    if (typeof file.fileName !== 'string' || !/^[\w-][\w.-]*$/.test(file.fileName) ||
        file.fileName.includes('..') || !file.fileName.endsWith(extension)) continue
    if (!Number.isSafeInteger(file.bytes) || file.bytes <= 0 || typeof file.sha256 !== 'string' || !/^[\da-f]{64}$/i.test(file.sha256)) continue
    packages.push({ kind: file.kind, name: file.fileName, href: new URL(encodeURIComponent(file.fileName), directory).href, bytes: file.bytes, sha256: file.sha256 })
    seen.add(file.kind)
  }

  return packages.length ? { version: manifest.version, packages } : null
}
