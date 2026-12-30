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

export async function loadWindowsRelease(signal: AbortSignal): Promise<WindowsRelease | null> {
  const directory = import.meta.env.DEV ? '/dist/downloads/' : '/downloads/'
  const response = await fetch(`${directory}release.json`, { signal })
  if (!response.ok) return null
  const manifest = await response.json()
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
    packages.push({ kind: file.kind, name: file.fileName, href: `${directory}${encodeURIComponent(file.fileName)}`, bytes: file.bytes, sha256: file.sha256 })
    seen.add(file.kind)
  }

  return packages.length ? { version: manifest.version, packages } : null
}
