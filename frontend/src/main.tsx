import { createRoot } from 'react-dom/client'
import { useEffect, useRef, useState } from 'react'
import '@fontsource-variable/geist'
import {
  Activity, Boxes, ChartNoAxesCombined, ChevronRight, CodeXml, EyeOff, Files,
  FolderOpen, HardDrive, LayoutDashboard, LayoutGrid, Menu, ScanLine, ShieldCheck,
  TriangleAlert, X,
} from 'lucide-react'
import { api, connect, events, number, ongoing, size, type Drive, type Overview, type Scan } from './data'
import { Landing } from './landing'
import { Dashboard, DriveSelect, Empty, ProductHeader } from './ui'
import { Applications, Explorer, FileList, History } from './views'
import './style.css'

const groups = [
  { label: 'WORKSPACE', pages: [
    { id: 'overview', title: 'Overview', icon: LayoutDashboard, detail: 'See where your disk space goes, down to the file.' },
    { id: 'applications', title: 'Applications', icon: Boxes, detail: 'See how much space each application uses inside and outside its installation folder.' },
    { id: 'explorer', title: 'File explorer', icon: FolderOpen, detail: 'Browse indexed directories and compare logical and allocated sizes.' },
    { id: 'treemap', title: 'Storage treemap', icon: LayoutGrid, detail: 'Find the largest folders and files by their allocated disk space.' },
  ] },
  { label: 'INSIGHTS', pages: [
    { id: 'large', title: 'Large files', icon: Files, detail: 'Find the individual files that occupy the most space.' },
    { id: 'hidden', title: 'Hidden storage', icon: EyeOff, detail: 'Explore entries marked hidden and the files inside hidden folders.' },
    { id: 'developer', title: 'Developer storage', icon: CodeXml, detail: 'Find recognized dependencies, extensions, environments, and virtual disks.' },
    { id: 'cache', title: 'Caches & temporary', icon: Activity, detail: 'Inspect recognized cache and temporary storage on this drive.' },
    { id: 'history', title: 'Scan history', icon: ChartNoAxesCombined, detail: 'Compare how drive usage changed between completed scans.' },
  ] },
] as const
type Page = 'landing' | (typeof groups)[number]['pages'][number]['id']
const pages = groups.flatMap(group => [...group.pages])
const pageFromHash = (): Page => pages.find(item => item.id === window.location.hash.slice(1))?.id ?? 'landing'

function App() {
  const [page, setPage] = useState<Page>(pageFromHash)
  const [menu, setMenu] = useState(false)
  const [mode, setMode] = useState<'loading' | 'local' | 'error'>('loading')
  const [drives, setDrives] = useState<Drive[]>([])
  const [root, setRoot] = useState('')
  const [snapshot, setSnapshot] = useState<{ root: string; data: Overview }>()
  const [scan, setScan] = useState<Scan | null>(null)
  const [appId, setAppId] = useState<string | null>(null)
  const [directory, setDirectory] = useState(1)
  const [revision, setRevision] = useState(0)
  const [attempt, setAttempt] = useState(0)
  const [starting, setStarting] = useState(false)
  const [cancelling, setCancelling] = useState(false)
  const [error, setError] = useState('')
  const busy = ongoing(scan)
  const scanId = busy ? scan?.id : undefined
  const drive = drives.find(item => item.root === root)
  const overview = snapshot?.root === root ? snapshot.data : null
  const pageInfo = pages.find(item => item.id === page)
  const workspaceTitle = useRef<HTMLHeadingElement>(null)
  const menuToggle = useRef<HTMLButtonElement>(null)
  const finishedId = scan && !busy ? scan.id : ''

  useEffect(() => {
    function changePage() {
      setPage(pageFromHash())
      setAppId(null)
      setDirectory(1)
    }
    window.addEventListener('hashchange', changePage)
    return () => window.removeEventListener('hashchange', changePage)
  }, [])

  useEffect(() => {
    document.title = pageInfo ? `${pageInfo.title} · Windocean Clean` : 'Windocean Clean for Windows'
    workspaceTitle.current?.focus({ preventScroll: true })
  }, [pageInfo])

  useEffect(() => {
    if (!menu) return
    function closeOnEscape(event: KeyboardEvent) {
      if (event.key !== 'Escape') return
      setMenu(false)
      menuToggle.current?.focus()
    }
    window.addEventListener('keydown', closeOnEscape)
    return () => window.removeEventListener('keydown', closeOnEscape)
  }, [menu])

  useEffect(() => {
    let current = true
    const initialize = async () => {
      try {
        await connect()
        const drives = await api<Drive[]>('/drives')
        if (!current) return
        setDrives(drives)
        setRoot(drives.find(item => item.root.toUpperCase() === 'C:\\')?.root ?? drives[0]?.root ?? '')
        setMode('local')
      } catch {
        if (current) setMode('error')
      }
    }
    void initialize()
    return () => { current = false }
  }, [attempt])

  useEffect(() => {
    if (!root || mode !== 'local') return
    let current = true
    const refresh = async () => {
      try {
        const data = await api<Overview>(`/storage/overview?root=${encodeURIComponent(root)}`)
        if (!current) return
        setSnapshot({ root, data })
        if (data.activeScan) setScan(previous => ongoing(previous) && previous?.id === data.activeScan?.id ? previous : data.activeScan)
        const updated = await api<Drive[]>('/drives')
        if (current) setDrives(items => items.map(item => updated.find(drive => drive.root === item.root) ?? item))
      } catch (err) {
        if (current) setError(err instanceof Error ? err.message : 'Couldn’t load the drive.')
      }
    }
    void refresh()
    return () => { current = false }
  }, [root, mode, finishedId, revision])

  useEffect(() => {
    if (mode !== 'local' || !scanId) return
    const controller = new AbortController()
    const handle = (next: Scan) => {
      if (!controller.signal.aborted) {
        setScan(next)
        if (!ongoing(next)) setCancelling(false)
      }
    }
    // Check status after a dropped stream, then reconnect while the job is active.
    const watch = async () => {
      while (!controller.signal.aborted) {
        try {
          await events(scanId, controller.signal, handle)
          if (controller.signal.aborted) return
          const current = await api<Scan>(`/scans/${scanId}`, { signal: controller.signal })
          handle(current)
          if (!ongoing(current)) return
        } catch {
          if (controller.signal.aborted) return
        }
        await new Promise(resolve => window.setTimeout(resolve, 1200))
      }
    }
    void watch()
    return () => controller.abort()
  }, [mode, scanId])

  function navigate(next: Page, nextApp: string | null = null, nextFolder = 1) {
    window.history.pushState(null, '', `#${next}`)
    setPage(next)
    setAppId(nextApp)
    setDirectory(nextFolder)
    setMenu(false)
    window.scrollTo({ top: 0, behavior: 'instant' })
  }

  const openApp = (id: string) => navigate('applications', id)
  const openDirectory = (id: number) => navigate(page === 'treemap' ? 'treemap' : 'explorer', null, id)

  async function start() {
    if (!drive || busy || starting) return
    setStarting(true)
    setError('')
    try {
      const next = await api<Scan>('/scans', { method: 'POST', body: JSON.stringify({ root }) })
      setScan(next)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Couldn’t start the scan.')
      setRevision(value => value + 1)
    } finally {
      setStarting(false)
    }
  }

  async function cancel() {
    if (!scan || cancelling) return
    setError('')
    setCancelling(true)
    try { await api<void>(`/scans/${scan.id}/cancel`, { method: 'POST' }) }
    catch (err) {
      setCancelling(false)
      setError(err instanceof Error ? err.message : 'Couldn’t cancel this scan.')
    }
  }

  function changeDrive(next: string) {
    setRoot(next)
    setDirectory(1)
    setAppId(null)
    setError('')
  }

  const context = drive && overview?.scan ? { drive, scanId: overview.scan.id, demo: false } : null
  const viewKey = `${page}/${root}/${context?.scanId}`

  if (page === 'landing' || !pageInfo) return <Landing local onReturn={() => navigate('overview')} />

  return <>
    <ProductHeader area="workspace" onHome={() => navigate('landing')} onWorkspace={() => navigate('overview')}
      menu={<button ref={menuToggle} className="icon-button mobile-menu" aria-label={menu ? 'Close navigation' : 'Open navigation'}
        aria-expanded={menu} aria-controls="workspace-navigation" onClick={() => setMenu(!menu)}>
        {menu ? <X size={19} aria-hidden="true" /> : <Menu size={19} aria-hidden="true" />}
      </button>}
      action={<div className={`mode-badge ${mode}`}><i aria-hidden="true" />
        {mode === 'local' ? 'Local scanner ready' : mode === 'error' ? 'Scanner unavailable' : 'Connecting'}
      </div>} />
    <div className="shell">
      {menu && <button className="scrim" aria-hidden="true" tabIndex={-1} onClick={() => setMenu(false)} />}
      <aside id="workspace-navigation" className={`sidebar ${menu ? 'menu-open' : ''}`}>
        <nav aria-label="Main navigation">{groups.map(group => <div className="nav-group" key={group.label}>
          <div className="nav-label">{group.label}</div>
          {group.pages.map(item => <a key={item.id} href={`#${item.id}`} aria-current={page === item.id ? 'page' : undefined}
            className={`nav-link ${page === item.id ? 'active' : ''}`}
            onClick={event => { event.preventDefault(); navigate(item.id) }}>
            <item.icon size={18} strokeWidth={1.7} aria-hidden="true" />{item.title}
          </a>)}</div>)}</nav>
        <div className="sidebar-bottom"><div className="local-card"><div className="local-icon"><ShieldCheck size={19} /></div>
          <div><strong>Local & read-only</strong><small>Scan data stays on this PC</small></div></div>
        </div>
      </aside>
      <div className="workspace">
        <main className="main">
          <div className="breadcrumbs"><HardDrive size={15} className="crumb-icon" aria-hidden="true" /><span>Storage workspace</span>
            <ChevronRight size={14} aria-hidden="true" /><strong>{pageInfo.title}</strong>
          </div>
          <div className="page-header"><div><h1 tabIndex={-1} ref={workspaceTitle}>{page === 'overview' ? 'Storage overview' : pageInfo.title}</h1><p>{pageInfo.detail}</p></div>
            <div className="page-actions">
              <DriveSelect drives={drives} root={root} onChange={changeDrive} />
              <button className="button primary" onClick={() => void start()} disabled={!drive || busy || starting}><ScanLine size={18} />
                {starting ? 'Starting…' : busy ? 'Scanning…' : 'Scan drive'}</button>
            </div>
          </div>
          {scan && busy && <div className="notice scan-notice" role="status"><Activity size={18} /><div><b>Scanning {scan.root.slice(0, 2)}</b>
            <p>{number(scan.files)} files · {number(scan.directories)} folders · {size(scan.allocatedBytes)} indexed</p></div>
            <button className="button secondary compact" onClick={() => void cancel()} disabled={cancelling}>{cancelling ? 'Cancelling…' : 'Cancel scan'}</button></div>}
          {scan && !busy && ['failed', 'interrupted', 'cancelled'].includes(scan.status) && <div className="notice warning" role="status">
            <TriangleAlert size={17} /><span>{scan.message ?? (scan.status === 'cancelled' ? 'Scan cancelled.' : 'The last scan was interrupted.')}</span>
            <button className="icon-button" aria-label="Dismiss scan notice" onClick={() => setScan(null)}><X size={17} /></button></div>}
          {error && <div className="notice warning" role="alert"><TriangleAlert size={17} /><span>{error}</span>
            <button className="icon-button" aria-label="Dismiss error" onClick={() => setError('')}><X size={17} /></button></div>}
          {mode === 'loading' ? <div className="loading" role="status">Connecting to the local scanner…</div> :
            mode === 'error' ? <Empty title="The local scanner is unavailable" detail="Try reconnecting or reopen Windocean Clean."
              action={<button className="button secondary" onClick={() => { setMode('loading'); setAttempt(attempt + 1) }}>Reconnect</button>} /> :
            !drive ? <Empty title="No ready drives" detail="Connect a local drive and reconnect to the scanner."
              action={<button className="button secondary" onClick={() => { setMode('loading'); setAttempt(attempt + 1) }}>Reconnect</button>} /> :
            page === 'overview' && error && !overview ? <Empty title="Scan results are unavailable" detail="Try loading the selected drive again."
              action={<button className="button secondary" onClick={() => { setError(''); setRevision(value => value + 1) }}>Retry</button>} /> :
            page === 'overview' ? <Dashboard drive={drive} overview={overview} onApp={openApp} onNavigate={navigate}
              start={() => void start()} scanning={busy || starting} /> :
            page === 'history' ? <History drive={drive} demo={false} revision={finishedId} /> :
            !context ? <Empty title="Scan this drive first" detail="Results become available when a scan completes."
              action={<button className="button primary" onClick={() => void start()} disabled={busy || starting}><ScanLine size={17} />Scan drive</button>} /> :
            page === 'applications' ? <Applications key={viewKey} context={context} appId={appId} onApp={setAppId} /> :
            page === 'explorer' || page === 'treemap' ? <Explorer key={`${viewKey}/${directory}`} context={context} type={page} id={directory} onDirectory={openDirectory} onApp={openApp} /> :
            <FileList key={viewKey} context={context} mode={page} onDirectory={openDirectory} onApp={openApp} />}
        </main>
      </div>
    </div>
  </>
}

const desktopEntry = !import.meta.env.DEV && window.location.hostname === '127.0.0.1' && window.location.pathname === '/desktop'
createRoot(document.getElementById('root')!).render(desktopEntry ? <App /> : <Landing />)
