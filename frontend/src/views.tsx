import { lazy, Suspense, useState } from 'react'
import { HardDrive, Search } from 'lucide-react'
import { number, scanDate, size, usedBytes, type AppDetails, type Drive, type HistoryPoint } from './data'
import { demoApps, demoDetails, demoEntries, demoHistory } from './demo'
import { AppIcon, Back, Empty, FileTable, Metric, Pager, Panel, ResultCell, ResultsTable } from './ui'

const TreemapChart = lazy(() => import('./charts').then(module => ({ default: module.TreemapChartView })))
const HistoryChart = lazy(() => import('./charts').then(module => ({ default: module.HistoryChart })))
const pageSize = 30
const appColumns = ['Application', 'Discovery', 'Installation', 'Outside installation', 'Total attributed'] as const
const componentColumns = ['Component', 'Attribution confidence', 'Allocated size'] as const
const historyColumns = ['Completed', 'Drive usage', 'Available', 'Indexed allocation'] as const
export function Applications({ drive, appId, onApp }: { drive: Drive; appId: string | null; onApp: (id: string | null) => void }) {
  const [filter, setFilter] = useState('')
  const [page, setPage] = useState(0)
  const offset = page * pageSize
  if (appId) {
    const details = demoDetails(drive.root, appId)
    return <>
      <Back onClick={() => onApp(null)}>All applications</Back>
      {details ? <ApplicationDetail details={details} /> : <Empty title="Application unavailable" detail="Choose a listed application on this drive." />}
    </>
  }

  const query = filter.trim().toLowerCase()
  const apps = demoApps(drive.root).filter(app => `${app.name} ${app.publisher}`.toLowerCase().includes(query))
    .slice(offset, offset + pageSize + 1)

  return <Panel title="Application footprints" subtitle="Installation, data, extensions, and caches found on this drive"
    action={<label className="search"><Search size={16} /><input aria-label="Search applications" placeholder="Search applications" value={filter}
      onChange={event => { setFilter(event.target.value); setPage(0) }} /></label>}>
    {apps.length ? <ResultsTable label="Application footprints" columns={appColumns} numericFrom={2}>
      {apps.slice(0, pageSize).map(app => <tr role="row" key={app.id}>
        <ResultCell><div className="file-cell"><AppIcon app={app} /><div><button className="file-link" onClick={() => onApp(app.id)}>{app.name}</button><small>{app.publisher}</small></div></div></ResultCell>
        <ResultCell label={appColumns[1]}>{app.source}</ResultCell>
        <ResultCell label={appColumns[2]} numeric>{size(app.installationBytes)}</ResultCell>
        <ResultCell label={appColumns[3]} numeric>{size(Math.max(0, app.allocatedBytes - app.installationBytes))}</ResultCell>
        <ResultCell label={appColumns[4]} numeric><b>{size(app.allocatedBytes)}</b></ResultCell>
      </tr>)}
    </ResultsTable> : <Empty title="No matching applications" detail="Try a different search to see more applications." />}
    <Pager page={page} hasNext={apps.length > pageSize} onChange={setPage} />
  </Panel>
}

function ApplicationDetail({ details }: { details: AppDetails }) {
  const { application: app, components, entries } = details
  return <div className="stack">
    <Panel title={app.name} subtitle={[app.publisher, app.source].filter(Boolean).join(' · ')} action={<AppIcon app={app} />}>
      <div className="metrics detail-metrics">
        <Metric icon={<HardDrive size={17} />} title="Total footprint" value={size(app.allocatedBytes)} detail={`${number(app.files)} attributed files`} />
        <Metric icon={<HardDrive size={17} />} title="Installation" value={size(app.installationBytes)} detail="Allocated bytes in install paths" />
        <Metric icon={<HardDrive size={17} />} title="Outside installation" value={size(Math.max(0, app.allocatedBytes - app.installationBytes))} detail="Allocated bytes in other paths" />
      </div>
      {components.length ? <ResultsTable label="Storage by application component" columns={componentColumns} numericFrom={2}>
        {components.map((item, index) => <tr role="row" key={JSON.stringify([item.component, item.confidence, index])}>
          <ResultCell><b>{item.component}</b></ResultCell>
          <ResultCell label={componentColumns[1]}><span className="tag">{item.confidence}</span></ResultCell>
          <ResultCell label={componentColumns[2]} numeric>{size(item.bytes)}</ResultCell>
        </tr>)}
      </ResultsTable> : <Empty title="No storage attributed on this drive" detail="The application was discovered, but its installation or data paths did not contribute indexed files here." />}
    </Panel>
    {entries.length > 0 && <Panel title="Largest attributed files"><FileTable entries={entries} /></Panel>}
  </div>
}

export function Explorer({ drive, type, id, onDirectory, onApp }: {
  drive: Drive; type: 'explorer' | 'treemap'; id: number; onDirectory: (id: number) => void; onApp: (id: string) => void
}) {
  const [page, setPage] = useState(0)
  const offset = page * pageSize
  const items = demoEntries(drive.root)
  const directory = items.find(item => item.id === id) ?? items[0]
  if (!directory) return <Empty title="No indexed folders" detail="Choose a drive with a completed sample scan." />
  const map = items.filter(item => item.parentId === directory.id)
  const folder = { directory, entries: map.slice(offset, offset + pageSize), total: map.length }
  return <div className="stack">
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
  </div>
}

export function History({ drive }: { drive: Drive }) {
  const points = demoHistory(drive)
  return <div className="stack">
      <Panel title="Used space over time" subtitle={historySubtitle(points)}>
        {points.length > 1 ? <Suspense fallback={<div className="loading">Loading chart…</div>}><HistoryChart points={points} /></Suspense> :
          <Empty title="More scans are needed" detail="Complete scans at different times to see how used space changes." />}
      </Panel>
      {points.length > 0 && <Panel title="Scan snapshots"><ResultsTable label="Completed scan snapshots" columns={historyColumns} numericFrom={1}>
        {[...points].reverse().map(point => <tr role="row" key={point.id}>
          <ResultCell><time dateTime={point.finishedAt}>{scanDate(point.finishedAt)}</time></ResultCell>
          <ResultCell label={historyColumns[1]} numeric>{size(usedBytes(point))}</ResultCell>
          <ResultCell label={historyColumns[2]} numeric>{size(point.freeBytes)}</ResultCell>
          <ResultCell label={historyColumns[3]} numeric><b>{size(point.indexedBytes)}</b></ResultCell>
        </tr>)}
      </ResultsTable></Panel>}
  </div>
}

function historySubtitle(points: HistoryPoint[]) {
  if (points.length < 2) return 'Completed scan snapshots'
  const latest = usedBytes(points[points.length - 1])
  const change = latest - usedBytes(points[0])
  const trend = change === 0 ? 'No net change' : `${change > 0 ? 'Up' : 'Down'} ${size(Math.abs(change))}`
  return `${size(latest)} used at the latest scan · ${trend} across ${points.length} scans`
}
