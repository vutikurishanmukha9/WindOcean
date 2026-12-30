import { useEffect, useRef, useState } from 'react'
import {
  ArrowDown, ArrowLeft, ArrowRight, ArrowUp, Boxes, ChevronDown, CircleCheck,
  Copy, Cpu, Download, FileArchive, Files, History, LayoutDashboard, LayoutGrid, Monitor,
  Package, Play, ScanLine, ShieldCheck,
} from 'lucide-react'
import { version } from '../package.json'
import { demoDrives, demoEntries, demoOverview } from './demo'
import { size } from './data'
import { downloadName, loadWindowsRelease, type PackageKind, type WindowsPackage, type WindowsRelease } from './release'
import { Brand, Dashboard, DriveSelect, FileTable, Panel, followRoute } from './ui'
import { Applications, Explorer, History as HistoryView } from './views'
import './landing.css'

const systemDrive = demoDrives[0]
const configuredInstallerUrl: string | undefined = import.meta.env.VITE_WINDOWS_INSTALLER_URL?.trim()
const installerUrl = configuredInstallerUrl && /^(?:https:\/\/|\/(?!\/))/i.test(configuredInstallerUrl) &&
  !/[\u0000-\u001f\u007f\\]/.test(configuredInstallerUrl) ? configuredInstallerUrl : undefined

const navigation = [
  { id: 'download', label: 'Downloads' },
  { id: 'requirements', label: 'Requirements' },
  { id: 'how-it-works', label: 'Setup' },
  { id: 'release-notes', label: 'Release' },
  { id: 'faq', label: 'Help' },
]

const sampleViews = [
  { id: 'overview', label: 'Overview', icon: LayoutDashboard },
  { id: 'applications', label: 'Applications', icon: Boxes },
  { id: 'large', label: 'Large files', icon: Files },
  { id: 'treemap', label: 'Treemap', icon: LayoutGrid },
  { id: 'history', label: 'History', icon: History },
] as const
type SampleView = (typeof sampleViews)[number]['id']
type DemoLocation = { root: string; view: SampleView; appId: string | null; directory: number }
const initialDemoLocation: DemoLocation = { root: systemDrive.root, view: 'overview', appId: null, directory: 1 }
function demoLocation(): DemoLocation | undefined {
  const location = window.history.state?.windoceanDemo as Partial<DemoLocation> | null | undefined
  if (!location || typeof location.root !== 'string' || !demoDrives.some(drive => drive.root === location.root) ||
      !sampleViews.some(view => view.id === location.view) || typeof location.directory !== 'number' ||
      !Number.isSafeInteger(location.directory) || location.directory < 1 ||
      (location.appId !== null && typeof location.appId !== 'string')) return undefined
  return location as DemoLocation
}

const packageDetails = {
  installer: { title: 'Windows installer', extension: '.exe', icon: Package, description: 'Install for the current Windows user and launch from the Start menu.' },
  portable: { title: 'Portable archive', extension: '.zip', icon: FileArchive, description: 'Extract the folder and run Windocean.exe directly.' },
} as const

const releaseHighlights = [
  'Explore allocation in a treemap and see which paths were skipped or unreadable.',
  'Inspect application storage, including installations, caches, and developer data.',
  'Compare snapshots of the same drive or folder and export a JSON or CSV report.',
]

const questions = [
  ['Which package should I use?', 'Use the Windows installer for a Start menu shortcut and a per-user installation, or extract the portable archive to run the app from a folder. Both packages are built for Windows x64.'],
  ['How do I verify a download?', 'Open SHA-256 checksum beside the package. In PowerShell, run Get-FileHash with the path to the downloaded file and -Algorithm SHA256. Compare the result with the value on this page.'],
  ['Can I scan offline?', 'Yes. The Windows desktop app scans drives and folders and keeps results on your PC.'],
  ['Why can the scan total differ from Windows?', 'Windows reports the full drive, including filesystem metadata and protected locations. WindOcean measures accessible files. The demo uses decimal GB (1,000 MB), while the desktop app uses binary GiB (1,024 MiB).'],
]

function PackageDownload({ file, primary = false }: { file: WindowsPackage; primary?: boolean }) {
  const [copyStatus, setCopyStatus] = useState('')
  const { title, extension, icon: Icon, description } = packageDetails[file.kind]

  async function copyChecksum() {
    if (!file.sha256) return
    try {
      await navigator.clipboard.writeText(file.sha256)
      setCopyStatus('Checksum copied.')
    } catch {
      setCopyStatus('Select the checksum to copy it.')
    }
  }

  return <article className="package-item">
    <div className="package-row">
      <span className="download-icon"><Icon size={21} aria-hidden="true" /></span>
      <div className="package-description">
        <h3>{title} <code>{extension}</code></h3>
        <p>{description}</p>
      </div>
      <div className="package-size">{file.bytes !== undefined ? size(file.bytes) : 'Windows x64'}</div>
      <a className={`button ${primary ? 'primary' : 'secondary'} package-action`} href={file.href} download={downloadName(file)}
        aria-label={`Download ${title}`}><Download size={16} aria-hidden="true" /> Download</a>
    </div>
    {file.sha256 && <details className="package-checksum">
      <summary>SHA-256 checksum <ChevronDown size={15} aria-hidden="true" /></summary>
      <div className="checksum-value"><code>{file.sha256}</code>
        <button className="button secondary compact" type="button" onClick={() => void copyChecksum()}>
          <Copy size={14} aria-hidden="true" /> Copy checksum
        </button>
      </div>
      <p className="checksum-status" role="status">{copyStatus}</p>
    </details>}
  </article>
}

function InteractiveDemo() {
  const [location, setLocation] = useState(() => demoLocation() ?? initialDemoLocation)
  const { root, view, appId, directory } = location
  const drive = demoDrives.find(item => item.root === root) ?? systemDrive
  const [progress, setProgress] = useState<number | null>(null)
  const scanning = progress !== null && progress < 100
  const sample = demoOverview(drive.root)
  const sampleFiles = demoEntries(drive.root).filter(entry => entry.kind === 'file')
    .sort((first, second) => second.allocatedBytes - first.allocatedBytes).slice(0, 5)

  useEffect(() => {
    if (!scanning) return
    const timer = window.setInterval(() => setProgress(value => value === null ? null : Math.min(100, value + 10)), 180)
    return () => window.clearInterval(timer)
  }, [scanning])

  useEffect(() => {
    function restore() {
      setLocation(demoLocation() ?? initialDemoLocation)
      setProgress(null)
    }
    window.addEventListener('popstate', restore)
    return () => window.removeEventListener('popstate', restore)
  }, [])

  function navigate(next: DemoLocation) {
    if (next.root === root && next.view === view && next.appId === appId && next.directory === directory) return
    window.history.pushState({ ...window.history.state, windoceanDemo: next }, '')
    setLocation(next)
  }

  function selectView(next: SampleView) {
    navigate({ root, view: next, appId: null, directory: 1 })
  }

  function selectApp(id: string | null) {
    navigate({ root, view: 'applications', appId: id, directory: 1 })
  }

  function startScan() {
    selectView('overview')
    setProgress(0)
  }

  return <div className="showcase-stage" id="product-showcase">
    <div className="showcase-window">
      <header className="showcase-bar">
        <h3><Monitor size={17} aria-hidden="true" /> Windocean Clean</h3>
        <span className="mode-badge demo">Sample data</span>
      </header>
      <div className="showcase-grid">
        <div className="showcase-nav" role="group" aria-label="Sample scan view">
          {sampleViews.map(({ id, label, icon: Icon }) => <button key={id} type="button" aria-pressed={id === view}
            aria-controls="sample-results" className="showcase-nav-link" onClick={() => selectView(id)}>
            <Icon size={16} aria-hidden="true" />{label}
          </button>)}
        </div>
        <div className="showcase-body">
          <div className="demo-toolbar">
            <DriveSelect drives={demoDrives} root={drive.root} onChange={root => {
              navigate({ root, view, appId: null, directory: 1 })
              setProgress(null)
            }} />
            <button className="button primary" type="button" onClick={startScan} disabled={scanning}>
              <ScanLine size={16} aria-hidden="true" />{scanning ? 'Simulating…' : 'Run sample scan'}
            </button>
          </div>
          <div className="demo-scan" role="status">
            {scanning ? 'Simulating a scan of the sample drive.' : progress === 100 ? 'Sample scan complete.' : null}
          </div>
          {scanning && <progress className="demo-progress" aria-label="Sample scan progress" value={progress ?? 0} max={100} />}
          <div id="sample-results">
            {view === 'overview' && <Dashboard drive={drive} overview={sample} onApp={selectApp} onNavigate={selectView}
              start={startScan} scanning={scanning} />}
            {view === 'applications' && <Applications key={drive.root} drive={drive} appId={appId} onApp={selectApp} />}
            {view === 'large' && <Panel title="Largest indexed files"><FileTable entries={sampleFiles} onApp={selectApp} /></Panel>}
            {view === 'treemap' && <Explorer key={`${drive.root}/${directory}`} drive={drive} type="treemap"
              id={directory} onDirectory={directory => navigate({ ...location, directory })} onApp={selectApp} />}
            {view === 'history' && <HistoryView drive={drive} />}
          </div>
        </div>
      </div>
    </div>
  </div>
}

export function Landing({ local = false, onReturn }: { local?: boolean; onReturn?: () => void }) {
  const header = useRef<HTMLElement>(null)
  const main = useRef<HTMLElement>(null)
  const [activeSection, setActiveSection] = useState<string | null>(null)
  const [release, setRelease] = useState<WindowsRelease | null>(null)
  const [releaseReady, setReleaseReady] = useState(local)
  const [selectedSetup, setSelectedSetup] = useState<PackageKind>()
  const [demoOpen, setDemoOpen] = useState(() => demoLocation() !== undefined || window.location.hash === '#sample-scan')
  const releaseVersion = release?.version ?? version
  const packages = release?.packages ?? []
  const installerChecksum = import.meta.env.VITE_WINDOWS_INSTALLER_SHA256?.trim()
  const installer: WindowsPackage | undefined = packages.find(file => file.kind === 'installer') ??
    (installerUrl && installerChecksum && /^[\da-f]{64}$/i.test(installerChecksum) && !local
      ? { kind: 'installer', name: 'WindoceanClean-Setup.exe', href: installerUrl, sha256: installerChecksum } : undefined)
  const portable = packages.find(file => file.kind === 'portable')
  const availablePackages = [installer, portable].filter(file => file !== undefined)
  const primary = availablePackages[0]
  const setup = selectedSetup ?? primary?.kind ?? 'installer'

  useEffect(() => {
    function restoreDemo() {
      if (demoLocation() || window.location.hash === '#sample-scan') setDemoOpen(true)
    }
    window.addEventListener('popstate', restoreDemo)
    window.addEventListener('hashchange', restoreDemo)
    return () => {
      window.removeEventListener('popstate', restoreDemo)
      window.removeEventListener('hashchange', restoreDemo)
    }
  }, [])

  useEffect(() => {
    if (local) return
    const controller = new AbortController()
    loadWindowsRelease(controller.signal).then(data => {
      if (!controller.signal.aborted) setRelease(data)
    }).catch(() => null).finally(() => {
      if (!controller.signal.aborted) setReleaseReady(true)
    })
    return () => controller.abort()
  }, [local])

  useEffect(() => {
    const target = document.getElementById(window.location.hash.slice(1))
    target?.scrollIntoView({ behavior: 'instant' })
    const sections = navigation.map(({ id }) => document.getElementById(id)).filter(section => section !== null).reverse()
    let frame = 0

    function trackSection() {
      frame = 0
      const headerBottom = header.current?.getBoundingClientRect().bottom ?? 0
      const anchorOffset = main.current ? Number.parseFloat(getComputedStyle(main.current).scrollMarginTop) : 0
      const readingLine = Math.max(headerBottom + 24, anchorOffset + 2)
      const atBottom = window.scrollY > 0 && window.scrollY + window.innerHeight >= document.documentElement.scrollHeight - 1
      const current = atBottom ? sections[0] : sections.find(section => section.getBoundingClientRect().top <= readingLine)
      setActiveSection(current?.id ?? null)
    }

    function scheduleTracking() {
      if (!frame) frame = window.requestAnimationFrame(trackSection)
    }

    const observer = new ResizeObserver(scheduleTracking)
    if (main.current) observer.observe(main.current)
    if (header.current) observer.observe(header.current)
    window.addEventListener('scroll', scheduleTracking, { passive: true })
    window.addEventListener('resize', scheduleTracking)
    window.addEventListener('hashchange', scheduleTracking)
    trackSection()
    return () => {
      observer.disconnect()
      window.cancelAnimationFrame(frame)
      window.removeEventListener('scroll', scheduleTracking)
      window.removeEventListener('resize', scheduleTracking)
      window.removeEventListener('hashchange', scheduleTracking)
    }
  }, [])

  return <div className="landing" id="landing">
    <a className="landing-skip" href="#landing-content">Skip to content</a>
    <header className="landing-header" ref={header}>
      <div className="landing-shell landing-header-inner">
        <a className="product-brand" href="#landing" aria-label="Windocean Clean home"><Brand /></a>
        <nav className="landing-nav" aria-label="Download page navigation">
          {navigation.map(({ id, label }) => <a key={id} href={`#${id}`} aria-current={activeSection === id ? 'location' : undefined}>{label}</a>)}
        </nav>
        {onReturn ? <a className="header-action" href="#overview" onClick={event => followRoute(event, onReturn)}>
          <ArrowLeft size={15} aria-hidden="true" /> Back to scan
        </a> : <a className="header-action" href="#windows-packages"><Download size={15} aria-hidden="true" /> Get Windocean</a>}
      </div>
    </header>

    <main id="landing-content" tabIndex={-1} ref={main}>
      <section className="download-hero" id="download" aria-labelledby="download-title">
        <div className="landing-shell download-hero-grid">
          <div className="download-intro">
            <p className="landing-eyebrow"><Monitor size={16} aria-hidden="true" /> Windows desktop application</p>
            <h1 id="download-title">
              {!local && <><span className="download-title-lead">Download</span>{' '}</>}
              <span className="download-title-brand">Windocean</span>{' '}
              <span className="download-title-clean">Clean</span>{local && ' for Windows'}
            </h1>
            <p>See what’s taking up space on your Windows PC. Scan a drive or folder, inspect app storage, and compare snapshots. Scan results stay on your PC.</p>
            <div className="landing-actions">
              {primary && !local ? <a className="button primary landing-action" href={primary.href} download={downloadName(primary)}>
                <Download size={18} aria-hidden="true" /> {primary.kind === 'installer' ? 'Download for Windows' : 'Download portable ZIP'}
              </a> : <a className="button primary landing-action" href={local ? '#sample-scan' : '#windows-packages'} onClick={local ? () => setDemoOpen(true) : undefined}>
                {local ? <Play size={17} aria-hidden="true" /> : <ArrowDown size={17} aria-hidden="true" />}
                {local ? 'Try the demo' : 'View download options'}
              </a>}
              {!local && <a className="landing-text-link" href="#sample-scan" onClick={() => setDemoOpen(true)}>Try the demo <ArrowRight size={16} aria-hidden="true" /></a>}
            </div>
            <p className="download-meta">Windows 11 <i aria-hidden="true" /> x64 {primary?.bytes !== undefined && <><i aria-hidden="true" /> {size(primary.bytes)}</>}</p>
          </div>
          <aside className="platform-card" aria-label="Windows release details">
            <div className="platform-top"><span className="platform-icon"><Monitor size={27} aria-hidden="true" /></span>
              <span className="platform-version">v{releaseVersion}</span></div>
            <h2>Windows x64</h2>
            <dl className="platform-specs">
              <div><dt>Operating system</dt><dd>Windows 11</dd></div>
              <div><dt>Scan mode</dt><dd>Read-only and offline</dd></div>
              <div><dt>Desktop runtime</dt><dd>Included</dd></div>
            </dl>
          </aside>
        </div>
      </section>

      <section className="landing-band packages-section" id="windows-packages" aria-labelledby="packages-title">
        <div className="landing-shell">
          <div className="landing-heading"><h2 id="packages-title">Windows downloads</h2><p>Choose a package for your PC.</p></div>
          {availablePackages.length > 0 ? <div className="package-list">
            {availablePackages.map((file, index) => <PackageDownload key={file.href} file={file} primary={index === 0} />)}
          </div> : <div className="package-list download-status" role="status">
            <p>{local ? 'Windocean Clean is already installed on this PC.' : releaseReady ? 'Windows packages are pending for this site build.' : 'Loading Windows packages…'}</p>
            <a className="landing-text-link" href={local ? '#requirements' : '#sample-scan'} onClick={local ? undefined : () => setDemoOpen(true)}>
              {local ? 'See requirements' : 'Try the sample demo'} <ArrowRight size={16} aria-hidden="true" />
            </a>
          </div>}
        </div>
      </section>

      <section className="landing-band landing-tinted" id="requirements" aria-labelledby="requirements-title">
        <div className="landing-shell">
          <div className="landing-heading"><h2 id="requirements-title">System requirements</h2></div>
          <div className="requirement-grid">
            <article><Cpu size={22} aria-hidden="true" /><h3>Windows 11</h3><p>Use a 64-bit Windows PC with an x64 processor.</p></article>
            <article><Monitor size={22} aria-hidden="true" /><h3>Native desktop app</h3><p>The download includes the desktop runtime. The sample demo runs in your browser.</p></article>
            <article><ShieldCheck size={22} aria-hidden="true" /><h3>Standard user account</h3><p>Installation and scanning run with your Windows user permissions. Scans leave your files in place.</p></article>
          </div>
        </div>
      </section>

      <section className="landing-band" id="how-it-works" aria-labelledby="workflow-title">
        <div className="landing-shell install-grid">
          <div className="landing-heading">
            <h2 id="workflow-title">Install and run</h2>
            {(availablePackages.length > 1 || local) && <div className="setup-switch" role="group" aria-label="Setup method">
              <button type="button" aria-pressed={setup === 'installer'} onClick={() => setSelectedSetup('installer')}>Installer</button>
              <button type="button" aria-pressed={setup === 'portable'} onClick={() => setSelectedSetup('portable')}>Portable ZIP</button>
            </div>}
          </div>
          <ol className="install-steps" role="list">
            <li><span className="step-number" aria-hidden="true">1</span><div><h3>{setup === 'installer' ? 'Download the installer' : 'Download the portable archive'}</h3>
              <p>Save the Windows x64 package to your PC.</p></div></li>
            <li><span className="step-number" aria-hidden="true">2</span><div><h3>{setup === 'installer' ? 'Run setup' : 'Extract the ZIP'}</h3>
              <p>{setup === 'installer' ? <>Open <code>{installer?.name ?? 'WindoceanClean-Setup.exe'}</code> and follow the setup wizard.</> :
                <>Extract the full archive to a folder, then double-click <code>Windocean.exe</code>.</>}</p></div></li>
            <li><span className="step-number" aria-hidden="true">3</span><div><h3>Scan a drive or folder</h3>
              <p>{setup === 'installer' ? 'Open Windocean Clean from the Start menu. ' : ''}Choose where to look, select <strong>Scan</strong>, and review the results in Overview.</p></div></li>
          </ol>
        </div>
      </section>

      <section className="landing-band landing-tinted" id="release-notes" aria-labelledby="release-title">
        <div className="landing-shell">
          <div className="landing-heading"><h2 id="release-title">Release information</h2></div>
          <div className="release-card">
            <div><p className="release-version">Version {releaseVersion}</p><p className="release-platform">Windows x64</p></div>
            <div><h3>What’s included</h3><ul role="list">
              {releaseHighlights.map(highlight => <li key={highlight}><CircleCheck size={17} aria-hidden="true" />{highlight}</li>)}
            </ul></div>
          </div>
        </div>
      </section>

      <section className="landing-band demo-section" id="sample-scan" aria-labelledby="demo-title">
        <div className="landing-shell">
          <div className="landing-heading"><h2 id="demo-title">Try the desktop demo</h2><p>Choose a sample drive, simulate a scan, and explore the results.</p></div>
          <details className="demo-disclosure" open={demoOpen} onToggle={event => setDemoOpen(event.currentTarget.open)}>
            <summary><Play size={17} aria-hidden="true" /> Interactive demo <ChevronDown size={18} aria-hidden="true" /></summary>
            {demoOpen && <InteractiveDemo />}
          </details>
        </div>
      </section>

      <section className="landing-band landing-tinted" id="faq" aria-labelledby="faq-title">
        <div className="landing-shell help-grid">
          <div className="landing-heading"><h2 id="faq-title">Download and setup help</h2></div>
          <div className="faq-list">
            {questions.map(([question, answer]) => <details key={question}>
              <summary>{question}<ChevronDown size={18} aria-hidden="true" /></summary><p>{answer}</p>
            </details>)}
          </div>
        </div>
      </section>
    </main>

    <footer className="landing-footer">
      <div className="landing-shell footer-grid">
        <a className="product-brand" href="#landing" aria-label="Windocean Clean home"><Brand /></a>
        <details className="footer-licenses">
          <summary>Font licenses</summary>
          <a href="/licenses/geist-OFL.txt" download>Geist</a>
          <a href="/licenses/bricolage-grotesque-OFL.txt" download>Bricolage Grotesque</a>
        </details>
        <a className="footer-top" href="#landing">Back to top <ArrowUp size={14} aria-hidden="true" /></a>
      </div>
    </footer>
  </div>
}
