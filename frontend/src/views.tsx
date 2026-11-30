import { lazy, Suspense, useEffect, useState, type ReactNode } from 'react'
import { HardDrive, Search } from 'lucide-react'
import { api, number, scanDate, size, usedBytes, type AppDetails, type AppTotal, type DirectoryContents, type Drive, type Entry, type HistoryPoint } from './data'
import { demoApps, demoDetails, demoEntries, demoHistory } from './demo'
import { AppIcon, Back, Empty, FileTable, Metric, Pager, Panel, ResultCell, ResultsTable } from './ui'

const TreemapChart = lazy(() => import('./charts').then(module => ({ default: module.TreemapChartView })))
const HistoryChart = lazy(() => import('./charts').then(module => ({ default: module.HistoryChart })))
const pageSize = 30
const appColumns = ['Application', 'Discovery', 'Installation', 'Outside installation', 'Total attributed'] as const
const componentColumns = ['Component', 'Attribution confidence', 'Allocated size'] as const
const historyColumns = ['Completed', 'Drive usage', 'Available', 'Indexed allocation'] as const
type ViewContext = { drive: Drive; scanId: string; demo: boolean }

function Resource<T>({ resource, load, children }: { resource: string; load: () => Promise<T>; children: (data: T) => ReactNode }) {
  const [result, setResult] = useState<{ key: string; data?: T; error?: string }>()
  const [attempt, retry] = useState(0)
  useEffect(() => {
    let alive = true
    load().then(data => alive && setResult({ key: resource, data }),
      error => alive && setResult({ key: resource, error: error instanceof Error ? error.message : String(error) }))
    return () => { alive = false }
    // The identifier includes all inputs used by load.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [resource, attempt])
  if (result?.key !== resource) return <div className="loading" role="status">Loading results…</div>
  if (result.error) return <Empty title="Couldn’t load these results" detail={result.error}
    action={<button className="button secondary compact" onClick={() => { setResult(undefined); retry(attempt + 1) }}>Retry</button>} />
  return children(result.data as T)
}

export function Applications({ context, appId, onApp }: { context: ViewContext; appId: string | null; onApp: (id: string | null) => void }) {
  const [filter, setFilter] = useState('')
  const [page, setPage] = useState(0)
  const { demo, scanId, drive } = context
  const scope = encodeURIComponent(scanId)
  const offset = page * pageSize
  if (appId) return <>
    <Back onClick={() => onApp(null)}>All applications</Back>
    <Resource<AppDetails | undefined> resource={`${scope}/${appId}`} load={async () => demo ? demoDetails(drive.root, appId) : api<AppDetails>(`/applications/${encodeURIComponent(appId)}?scanId=${scope}`)}>
      {details => details ? <ApplicationDetail details={details} /> : <Empty title="Application unavailable" detail="Choose a listed application on this drive." />}
    </Resource>
  </>

  return <Panel title="Application footprints" subtitle="Installation, data, extensions, and caches found on this drive"
    action={<label className="search"><Search size={16} /><input aria-label="Search applications" placeholder="Search applications" value={filter}
      onChange={event => { setFilter(event.target.value); setPage(0) }} /></label>}>
    <Resource<AppTotal[]> resource={`${scope}/${filter}/${page}`} load={async () => demo ?
      demoApps(drive.root).filter(app => `${app.name} ${app.publisher}`.toLowerCase().includes(filter.toLowerCase().trim())).slice(offset, offset + pageSize + 1) :
      api<AppTotal[]>(`/applications?scanId=${scope}&q=${encodeURIComponent(filter)}&offset=${offset}&limit=${pageSize + 1}`)}>
      {apps => <>
        {apps.length ? <ResultsTable columns={appColumns} numericFrom={2}>
          {apps.slice(0, pageSize).map(app => <tr role="row" key={app.id}>
            <ResultCell><div className="file-cell"><AppIcon app={app} /><div><button className="file-link" onClick={() => onApp(app.id)}>{app.name}</button><small>{app.publisher}</small></div></div></ResultCell>
            <ResultCell label={appColumns[1]}>{app.source}</ResultCell>
            <ResultCell label={appColumns[2]} numeric>{size(app.installationBytes)}</ResultCell>
            <ResultCell label={appColumns[3]} numeric>{size(app.allocatedBytes - app.installationBytes)}</ResultCell>
            <ResultCell label={appColumns[4]} numeric><b>{size(app.allocatedBytes)}</b></ResultCell>
          </tr>)}
        </ResultsTable> : <Empty title="No matching applications" detail="Try a different search to see more applications." />}
        <Pager page={page} hasNext={apps.length > pageSize} onChange={setPage} />
      </>}
    </Resource>
  </Panel>
}

function ApplicationDetail({ details }: { details: AppDetails }) {
  const { application: app, components, entries } = details
  return <div className="stack">
    <Panel title={app.name} subtitle={[app.publisher, app.source].filter(Boolean).join(' · ')} action={<AppIcon app={app} />}>
      <div className="metrics detail-metrics">
        <Metric icon={<HardDrive size={17} />} title="Total footprint" value={size(app.allocatedBytes)} detail={`${number(app.files)} attributed files`} />
        <Metric icon={<HardDrive size={17} />} title="Installation" value={size(app.installationBytes)} detail="Allocated bytes in install paths" />
        <Metric icon={<HardDrive size={17} />} title="Outside installation" value={size(app.allocatedBytes - app.installationBytes)} detail="Allocated bytes in other paths" />
      </div>
      {components.length ? <ResultsTable columns={componentColumns} numericFrom={2}>
        {components.map(item => <tr role="row" key={item.component + item.confidence}>
          <ResultCell><b>{item.component}</b></ResultCell>
          <ResultCell label={componentColumns[1]}><span className="tag">{item.confidence}</span></ResultCell>
          <ResultCell label={componentColumns[2]} numeric>{size(item.bytes)}</ResultCell>
        </tr>)}
      </ResultsTable> : <Empty title="No storage attributed on this drive" detail="The application was discovered, but its installation or data paths did not contribute indexed files here." />}
    </Panel>
    {entries.length > 0 && <Panel title="Largest attributed files"><FileTable entries={entries} /></Panel>}
  </div>
}

export function Explorer({ context, type, id, onDirectory, onApp }: {
  context: ViewContext; type: 'explorer' | 'treemap'; id: number; onDirectory: (id: number) => void; onApp: (id: string) => void
}) {
  const [page, setPage] = useState(0)
  const scope = encodeURIComponent(context.scanId)
  const offset = page * pageSize
  return <Resource<{ folder: DirectoryContents; map: Entry[] }> resource={`${scope}/${type}/${id}/${page}`}
    load={async () => {
      if (context.demo) {
        const items = demoEntries(context.drive.root)
        const directory = items.find(item => item.id === id) ?? items[0]
        const entries = items.filter(item => item.parentId === directory.id)
        return { folder: { directory, entries: entries.slice(offset, offset + pageSize), total: entries.length }, map: entries }
      }
      const [folder, map] = await Promise.all([
        api<DirectoryContents>(`/directories/${id}?scanId=${scope}&offset=${offset}&limit=${pageSize}`),
        type === 'treemap' ? api<Entry[]>(`/storage/treemap?scanId=${scope}&directory=${id}`) : Promise.resolve([]),
      ])
      return { folder, map }
    }}>
    {({ folder, map }) => <div className="stack">
      {folder.directory.parentId > 0 && <Back onClick={() => onDirectory(folder.directory.parentId)}>Parent directory</Back>}
      {type === 'treemap' && <Panel title="Allocated storage"
        subtitle={`${folder.directory.path} · Tile area shows allocated space.${map.some(item => item.kind === 'directory') ? ' Select a folder to open it.' : ''}`}>
        {map.length ? <Suspense fallback={<div className="loading">Loading treemap…</div>}>
          <TreemapChart entries={map} allocatedBytes={folder.directory.allocatedBytes} onDirectory={onDirectory} />
        </Suspense> :
          <Empty title="Nothing to map here" detail="This directory has no entries with measured allocation." />}
      </Panel>}
      <Panel title={folder.directory.path} subtitle={`${number(folder.total)} items · ${size(folder.directory.allocatedBytes)} allocated`}>
        <FileTable entries={folder.entries} onDirectory={onDirectory} onApp={onApp} showPath={false} />
        <Pager page={page} hasNext={(page + 1) * pageSize < folder.total} onChange={setPage} />
      </Panel>
    </div>}
  </Resource>
}

export function FileList({ context, mode, onDirectory, onApp }: {
  context: ViewContext; mode: 'large' | 'hidden' | 'developer' | 'cache'; onDirectory: (id: number) => void; onApp: (id: string) => void
}) {
  const [page, setPage] = useState(0)
  const { demo, scanId, drive } = context
  const offset = page * pageSize
  const scope = encodeURIComponent(scanId)
  const labels = { large: 'Largest indexed files', hidden: 'Hidden files and folders', developer: 'Development dependencies and data', cache: 'Caches and temporary files' }
  return <Panel title={labels[mode]} subtitle="Sorted by allocated size">
    <Resource<Entry[]> resource={`${scope}/${mode}/${page}`} load={async () => {
      if (!demo) return api<Entry[]>(`/files/${mode}?scanId=${scope}&offset=${offset}&limit=${pageSize + 1}`)
      return demoEntries(drive.root).slice(1).filter(item => mode === 'hidden' ? item.hidden : item.kind === 'file'
        && (mode === 'large' || item.category === (mode === 'developer' ? 'Developer storage' : 'Caches & temporary')))
        .sort((a, b) => b.allocatedBytes - a.allocatedBytes).slice(offset, offset + pageSize + 1)
    }}>
      {entries => <><FileTable entries={entries.slice(0, pageSize)} onDirectory={onDirectory} onApp={onApp} />
        <Pager page={page} hasNext={entries.length > pageSize} onChange={setPage} /></>}
    </Resource>
  </Panel>
}

export function History({ drive, demo, revision }: { drive: Drive; demo: boolean; revision: string }) {
  return <Resource<HistoryPoint[]> resource={`${drive.root}/${revision}`} load={async () => demo ? demoHistory(drive) :
    api<HistoryPoint[]>(`/storage/history?root=${encodeURIComponent(drive.root)}`)}>
    {points => <div className="stack">
      <Panel title="Used space over time" subtitle={historySubtitle(points)}>
        {points.length > 1 ? <Suspense fallback={<div className="loading">Loading chart…</div>}><HistoryChart points={points} /></Suspense> :
          <Empty title="More scans are needed" detail="Complete scans at different times to see how used space changes." />}
      </Panel>
      {points.length > 0 && <Panel title="Scan snapshots"><ResultsTable columns={historyColumns} numericFrom={1}>
        {[...points].reverse().map(point => <tr role="row" key={point.id}>
          <ResultCell><time dateTime={point.finishedAt}>{scanDate(point.finishedAt)}</time></ResultCell>
          <ResultCell label={historyColumns[1]} numeric>{size(usedBytes(point))}</ResultCell>
          <ResultCell label={historyColumns[2]} numeric>{size(point.freeBytes)}</ResultCell>
          <ResultCell label={historyColumns[3]} numeric><b>{size(point.indexedBytes)}</b></ResultCell>
        </tr>)}
      </ResultsTable></Panel>}
    </div>}
  </Resource>
}

function historySubtitle(points: HistoryPoint[]) {
  if (points.length < 2) return 'Completed scan snapshots'
  const latest = usedBytes(points[points.length - 1])
  const change = latest - usedBytes(points[0])
  const trend = change === 0 ? 'No net change' : `${change > 0 ? 'Up' : 'Down'} ${size(Math.abs(change))}`
  return `${size(latest)} used at the latest scan · ${trend} across ${points.length} scans`
}
