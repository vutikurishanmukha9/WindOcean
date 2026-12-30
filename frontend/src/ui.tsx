import type { CSSProperties, MouseEvent, ReactNode } from 'react'
import {
  ArrowDownRight, ArrowLeft, ArrowRight, ArrowUpRight, Boxes, ChevronDown, ChevronLeft, ChevronRight,
  CodeXml, File, Files, Folder, Globe, HardDrive, ScanLine, ShieldCheck, Terminal, TriangleAlert,
} from 'lucide-react'
import { storageColor } from './chart-colors'
import { number, scanDate, size, storageShare, usedBytes, type AppTotal, type Category, type Drive, type Entry, type Overview, type Scan } from './data'

export function Brand() {
  return <div className="brand"><img className="brand-mark" src="/apple-touch-icon.png?v=2" width={34} height={34} alt="" />
    <strong className="brand-wordmark">Wind<span>ocean</span></strong></div>
}

export function ProductHeader({ area, onHome, onWorkspace, action, menu }: {
  area: 'product' | 'workspace'; onHome?: () => void; onWorkspace: () => void; action: ReactNode; menu?: ReactNode
}) {
  return <header className="product-header">
    <div className="product-header-inner">
      <div className="product-identity">{menu}
        <a className="product-brand" href="#landing" aria-label="Windocean home" onClick={event => followRoute(event, onHome)}><Brand /></a>
      </div>
      <nav className="product-navigation" aria-label="Windocean navigation">
        <a href="#landing" aria-current={area === 'product' ? 'page' : undefined} onClick={event => followRoute(event, onHome)}>Welcome</a>
        <a href="#overview" aria-current={area === 'workspace' ? 'page' : undefined} onClick={event => followRoute(event, onWorkspace)}>Workspace</a>
      </nav>
      <div className="product-action">{action}</div>
    </div>
  </header>
}

export function followRoute(event: MouseEvent<HTMLAnchorElement>, navigate?: () => void) {
  if (!navigate || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return
  event.preventDefault()
  navigate()
}

export function AppIcon({ app }: { app: AppTotal }) {
  if (app.id === 'docker') return <span className="app-icon" aria-hidden="true"><Boxes size={19} /></span>
  if (app.id === 'chrome') return <span className="app-icon" aria-hidden="true"><Globe size={18} /></span>
  if (app.id === 'vscode' || app.id === 'visual-studio') return <span className="app-icon" aria-hidden="true"><CodeXml size={19} /></span>
  if (app.id === 'steam') return <span className="app-icon" aria-hidden="true"><Terminal size={18} /></span>
  return <span className="app-icon" aria-hidden="true">{app.name.slice(0, 2).toUpperCase()}</span>
}

export function DriveSelect({ drives, root, onChange }: { drives: Drive[]; root: string; onChange: (root: string) => void }) {
  const selected = drives.find(drive => drive.root === root)
  const label = selected ? `${selected.label} (${selected.root.slice(0, 2)})` : 'No ready drives'
  return <label className="drive-select">
    <HardDrive size={17} aria-hidden="true" />
    <select aria-label="Select a drive" value={root} onChange={event => onChange(event.target.value)} disabled={!drives.length}>
      {!drives.length && <option value="">No ready drives</option>}
      {drives.map(drive => <option key={drive.root} value={drive.root}>{drive.label} ({drive.root.slice(0, 2)})</option>)}
    </select>
    <span className="drive-value" aria-hidden="true" title={label}>{label}</span>
    <ChevronDown className="select-caret" size={14} aria-hidden="true" />
  </label>
}

export function Panel({ title, subtitle, action, children }: { title: string; subtitle?: string; action?: ReactNode; children: ReactNode }) {
  return <section className="panel"><div className="panel-heading"><div><h2>{title}</h2>{subtitle && <p>{subtitle}</p>}</div>{action}</div>{children}</section>
}

export function Empty({ title, detail, action }: { title: string; detail: string; action?: ReactNode }) {
  return <div className="empty"><span className="empty-icon"><HardDrive size={22} /></span>
    <h3>{title}</h3><p>{detail}</p>{action}</div>
}

export function Metric({ icon, title, value, detail, warning = false }: {
  icon: ReactNode; title: string; value: string; detail: string; warning?: boolean
}) {
  return <article className="metric">
    <span className={warning ? 'metric-icon caution' : 'metric-icon'} aria-hidden="true">{icon}</span>
    <h3 className="metric-caption">{title}</h3>
    <div className="metric-value">{value}</div>
    <p>{detail}</p>
  </article>
}

export function CategoryBars({ categories }: { categories: Category[] }) {
  const ranked = categories.filter(item => Number.isFinite(item.bytes) && item.bytes > 0)
    .sort((a, b) => b.bytes - a.bytes || a.category.localeCompare(b.category))
  const total = ranked.reduce((sum, item) => sum + item.bytes, 0)
  return <ul className="category-bars" role="list" aria-label="Share of indexed storage">
    {ranked.map(({ category, bytes }) => <li key={category} style={{ '--category-color': `var(${storageColor(category)})` } as CSSProperties}>
      <div className="category-row">
        <span className="category-label"><i className="category-swatch" aria-hidden="true" /><span>{category}</span></span>
        <div className="category-values"><strong>{size(bytes)}</strong><span>{storageShare(bytes, total)}</span></div>
      </div>
        <div className="category-track" aria-hidden="true"><div style={{ width: `${Number.isFinite(total) && total > 0 ? bytes / total * 100 : 0}%` }} /></div>
    </li>)}
  </ul>
}

export function DriveCapacity({ drive, scan, preview = false }: {
  drive: Drive; scan?: Scan | null; preview?: boolean
}) {
  const used = usedBytes(drive)
  const percent = Number.isFinite(used) && Number.isFinite(drive.totalBytes) && drive.totalBytes > 0
    ? Math.min(100, Math.max(0, used / drive.totalBytes * 100)) : 0
  return <section className="capacity" aria-label={`${drive.label} (${drive.root.slice(0, 2)}) drive capacity`}>
    <div className="capacity-heading">
      <div className="capacity-drive"><span className="capacity-icon"><HardDrive size={20} aria-hidden="true" /></span>
        <h2>{drive.label} <span>({drive.root.slice(0, 2)})</span></h2></div>
      <span className="drive-format">{drive.format}</span>
    </div>
    <div className="capacity-reading">
      <div className="capacity-amount"><strong>{size(used)}</strong><span>of {size(drive.totalBytes)} used</span></div>
      <div className="capacity-percent"><strong>{percent.toFixed(1)}%</strong><span>utilized</span></div>
    </div>
    <div className="capacity-track" role="meter" aria-label="Drive utilization" aria-valuemin={0} aria-valuemax={100}
      aria-valuenow={Math.round(percent * 10) / 10} aria-valuetext={`${size(used)} of ${size(drive.totalBytes)} used`}>
      <div style={{ width: `${Math.min(100, percent)}%` }} />
    </div>
    <div className="capacity-scan">
      <span><i aria-hidden="true" /> Drive usage</span>
      {preview ? <span>{size(drive.freeBytes)} available</span> : scan?.finishedAt
        ? <span>Last scan <time dateTime={scan.finishedAt}>{scanDate(scan.finishedAt)}</time></span>
        : <span>No completed scan</span>}
    </div>
  </section>
}

export function Dashboard({ drive, overview, onApp, onNavigate, start, scanning }: {
  drive: Drive; overview: Overview | null; onApp: (id: string) => void
  onNavigate: (page: 'applications' | 'treemap') => void; start: () => void; scanning: boolean
}) {
  const availableShare = storageShare(drive.freeBytes, drive.totalBytes)
  const scan = overview?.scan
  const categories = overview?.categories ?? []
  const indexed = scan?.allocatedBytes ?? 0
  const topApps = overview?.applications.filter(item => item.allocatedBytes > 0) ?? []

  return <div className="overview-home">
    <div className="overview-summary">
      <DriveCapacity drive={drive} scan={scan} />
      <div className="drive-metrics" aria-label="Drive and scan statistics">
        <Metric icon={<ArrowDownRight size={17} />} title="Available space" value={size(drive.freeBytes)} detail={`${availableShare} of drive capacity`} />
        <Metric icon={<Files size={17} />} title="Indexed files" value={scan ? number(scan.files) : '—'} detail={scan ? `${number(scan.directories)} directories scanned` : 'Run a scan to index files'} />
        <Metric icon={<ShieldCheck size={17} />} title="Read issues" value={scan ? number(scan.issues) : '—'}
          detail={scan ? `${number(scan.reparsePoints)} linked or offline entries skipped` : 'Available after a scan'} warning={!!scan?.issues} />
      </div>
    </div>
    {!overview ? <div className="loading" role="status">Loading scan results…</div>
      : !scan ? <section className="panel first-scan">
        <span className="empty-icon"><ScanLine size={22} aria-hidden="true" /></span>
        <div><h2>Start with a drive scan</h2><p>Index this drive to see its storage breakdown, largest files, and top applications.</p></div>
        <button className="button primary" disabled={scanning} onClick={start}>{scanning ? 'Scanning…' : 'Scan this drive'}</button>
      </section>
      : <div className="dashboard-grid">
        <Panel title="Indexed storage by category" subtitle={`${size(indexed)} measured in the latest scan`}
          action={<button className="text-button" onClick={() => onNavigate('treemap')}>Treemap <ArrowUpRight size={15} /></button>}>
          {indexed > 0 ? <CategoryBars categories={categories} /> :
            <Empty title="No allocated space was indexed" detail="This scan found no files with measured allocation." />}
        </Panel>
        <Panel title="Top applications" subtitle="Ranked by attributed disk usage"
          action={<button className="text-button" onClick={() => onNavigate('applications')}>View all <ArrowRight size={15} /></button>}>
          {topApps.length > 0 ? <div className="top-apps">
            {topApps.map(app => <button className="top-app" key={app.id} onClick={() => onApp(app.id)}>
              <AppIcon app={app} /><span className="app-name"><strong>{app.name}</strong><small>{app.publisher || app.source}</small></span>
              <b>{size(app.allocatedBytes)}</b><ChevronRight className="row-arrow" size={16} />
            </button>)}
          </div> : <Empty title="No attributed applications yet" detail="Application footprints appear after a scan identifies their storage paths." />}
        </Panel>
      </div>}
    {scan && (scan.issues > 0 || scan.reparsePoints > 0) && <details className="coverage">
      <summary><TriangleAlert size={16} aria-hidden="true" /><strong>Scan coverage</strong><ChevronDown size={16} className="coverage-chevron" aria-hidden="true" />
        <span>{number(scan.issues)} read issues · {number(scan.reparsePoints)} links or offline entries skipped</span></summary>
      <ul>{overview?.issues.map((issue, index) => <li key={index}><b>{issue.path}</b><span>{issue.reason}</span></li>)}</ul>
      {scan.issues > (overview?.issues.length ?? 0) && <p>A sample of reported paths is shown.</p>}
    </details>}
  </div>
}

export function ResultsTable({ label, columns, numericFrom = columns.length, children }: {
  label: string; columns: readonly string[]; numericFrom?: number; children: ReactNode
}) {
  return <div className="table-wrap">
    <table role="table" aria-label={label}>
      <thead role="rowgroup"><tr role="row">{columns.map((title, index) =>
        <th key={title} scope="col" role="columnheader" className={index >= numericFrom ? 'numeric' : undefined}>{title}</th>
      )}</tr></thead>
      <tbody role="rowgroup">{children}</tbody>
    </table>
  </div>
}

export function ResultCell({ label, numeric = false, children }: { label?: string; numeric?: boolean; children: ReactNode }) {
  return <td role="cell" className={numeric ? 'numeric' : undefined}>
    {label && <span className="result-label" aria-hidden="true">{label}</span>}
    <div className="result-value">{children}</div>
  </td>
}

const fileColumns = ['Name', 'Category', 'Logical size', 'Allocated size'] as const

export function FileTable({ entries, onDirectory, onApp, showPath = true }: {
  entries: Entry[]; onDirectory?: (id: number) => void; onApp?: (id: string) => void; showPath?: boolean
}) {
  if (!entries.length) return <Empty title="No entries to display" detail="There are no indexed items in this view." />
  return <ResultsTable label="Indexed files and folders" columns={fileColumns} numericFrom={2}>
    {entries.map(item => <tr role="row" key={item.id}>
      <ResultCell><div className="file-cell"><span className={`file-icon ${item.kind}`}>{item.kind === 'directory' ? <Folder size={18} /> : <File size={18} />}</span>
        <div>{item.kind === 'directory' && onDirectory ? <button className="file-link" onClick={() => onDirectory(item.id)}>{item.name}</button> : <strong>{item.name}</strong>}
          {showPath && <small title={item.path}>{item.path}</small>}</div>{item.hidden && <span className="tag" title="Hidden">Hidden</span>}
      </div></ResultCell>
      <ResultCell label={fileColumns[1]}>{item.applicationId && onApp ? <button className="file-link" onClick={() => onApp(item.applicationId!)}>{item.category}</button> : item.category}</ResultCell>
      <ResultCell label={fileColumns[2]} numeric>{size(item.logicalBytes)}</ResultCell>
      <ResultCell label={fileColumns[3]} numeric><b>{size(item.allocatedBytes)}</b></ResultCell>
    </tr>)}
  </ResultsTable>
}

export function Pager({ page, hasNext, onChange }: { page: number; hasNext: boolean; onChange: (page: number) => void }) {
  return <div className="pager"><span>Page {page + 1}</span><button className="icon-button" aria-label="Previous page" disabled={!page} onClick={() => onChange(page - 1)}><ChevronLeft size={18} /></button>
    <button className="icon-button" aria-label="Next page" disabled={!hasNext} onClick={() => onChange(page + 1)}><ChevronRight size={18} /></button></div>
}

export function Back({ onClick, children }: { onClick: () => void; children: ReactNode }) {
  return <button className="text-button back" onClick={onClick}><ArrowLeft size={16} />{children}</button>
}
