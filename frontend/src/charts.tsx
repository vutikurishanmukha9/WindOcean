import { useEffect, useEffectEvent, useMemo, useRef, useState } from 'react'
import { init, use } from 'echarts/core'
import { LineChart, TreemapChart } from 'echarts/charts'
import { GridComponent, TooltipComponent, VisualMapPiecewiseComponent } from 'echarts/components'
import { CanvasRenderer } from 'echarts/renderers'
import { storageColor } from './chart-colors'
import { byteScale, byteUnits, groupTreemapEntries, size, storageShare, usedBytes, type Entry, type HistoryPoint } from './data'

use([TreemapChart, LineChart, GridComponent, TooltipComponent, VisualMapPiecewiseComponent, CanvasRenderer])

const remainderColor = '--chart-remainder'
type Tile = { id: string; kind: Entry['kind'] | 'remainder'; category: string | null; name: string; value: number }

const historyTrends = {
  up: { label: 'Usage increased', color: '--chart-applications' },
  down: { label: 'Usage decreased', color: '--chart-personal' },
  steady: { label: 'No change', color: '--chart-other' },
}

function historyTrend(change: number) {
  if (change > 0) return historyTrends.up
  if (change < 0) return historyTrends.down
  return historyTrends.steady
}

function chartTheme(element: HTMLElement) {
  const styles = getComputedStyle(element)
  const color = (token: string) => styles.getPropertyValue(token).trim()
  const { fontFamily } = styles
  return {
    color,
    options: { animation: false, textStyle: { color: color('--muted'), fontFamily } },
    tooltip: {
      renderMode: 'richText' as const, confine: true, shadowBlur: 0,
      backgroundColor: color('--surface'), borderColor: color('--control-line'),
      textStyle: { color: color('--ink'), fontFamily },
    },
  }
}

export function TreemapChartView({ entries, allocatedBytes, onDirectory }: {
  entries: Entry[]; allocatedBytes: number; onDirectory: (id: number) => void
}) {
  const host = useRef<HTMLDivElement>(null)
  const chartRef = useRef<ReturnType<typeof init> | null>(null)
  const openDirectory = useEffectEvent(onDirectory)
  const [pixelArea, setPixelArea] = useState(0)
  const folders = entries.filter(entry => entry.kind === 'directory')
  const { visible, remainder, total } = useMemo(
    () => groupTreemapEntries(entries, allocatedBytes, pixelArea), [entries, allocatedBytes, pixelArea])
  const categories = [...new Set(visible.map(entry => entry.category))].sort((a, b) => a.localeCompare(b))
  useEffect(() => {
    const element = host.current
    if (!element) return
    const chart = init(element)
    chartRef.current = chart
    chart.on('click', point => {
      const tile = point.data as Tile | undefined
      if (tile?.kind === 'directory') openDirectory(Number(tile.id))
    })
    const observer = new ResizeObserver(([measurement]) => {
      chart.resize()
      if (measurement) setPixelArea(measurement.contentRect.width * measurement.contentRect.height)
    })
    observer.observe(element)
    return () => {
      observer.disconnect()
      chartRef.current = null
      chart.dispose()
    }
  }, [])

  useEffect(() => {
    const element = host.current
    const chart = chartRef.current
    if (!element || !chart) return
    const tiles: Tile[] = visible.map(item => ({
      id: String(item.id), kind: item.kind, category: item.category, name: item.name, value: item.allocatedBytes,
    }))
    if (remainder > 0) tiles.push({ id: 'other', kind: 'remainder', category: null, name: 'Smaller entries', value: remainder })
    const theme = chartTheme(element)
    chart.setOption({
      ...theme.options,
      tooltip: {
        ...theme.tooltip,
        formatter: ({ data }: { data?: Tile }) => {
          if (!data) return ''
          const detail = data.category === null ? '' : `\n${data.kind === 'directory' ? 'Folder' : 'File'} · ${data.category}`
          return `${data.name}${detail}\n${size(data.value)} allocated · ${storageShare(data.value, total)} of this folder`
        },
      },
      series: [{
        type: 'treemap', roam: false, nodeClick: false, breadcrumb: { show: false },
        left: 0, right: 0, top: 0, bottom: 0, visibleMin: 0,
        label: {
          show: true, overflow: 'truncate', fontSize: 13, lineHeight: 18,
          formatter: (point: { name: string; value: number }) => `${point.name}\n${size(point.value)}`,
        },
        itemStyle: { gapWidth: 4, borderColor: theme.color('--surface'), borderRadius: 4 },
        data: tiles.map(tile => {
          const token = tile.category === null ? remainderColor : storageColor(tile.category)
          const tileColor = theme.color(token)
          const textColor = theme.color(token === remainderColor || token === '--chart-app-data' ? '--ink' : '--inverse-ink')
          return {
            ...tile,
            itemStyle: { color: tileColor },
            label: { color: textColor },
            emphasis: { focus: tile.kind === 'directory' ? 'self' as const : 'none' as const, itemStyle: { color: tileColor } },
          }
        }),
      }],
    }, { notMerge: true })
  }, [visible, remainder, total])
  return <><figure className="treemap-figure">
    <div className="chart treemap-chart" ref={host} role="img"
      aria-label={folders.length > 0 ? "Treemap by allocated size. Use Browse folders in this treemap for keyboard navigation." :
        "Treemap showing files by allocated size and storage category"} />
    <figcaption className="chart-key">
      {categories.map(category => <span key={category}><i aria-hidden="true" style={{ background: `var(${storageColor(category)})` }} />{category}</span>)}
      {remainder > 0 && <span><i aria-hidden="true" style={{ background: `var(${remainderColor})` }} />Smaller entries combined</span>}
    </figcaption>
  </figure>
    {folders.length > 0 && <details>
      <summary>Browse folders in this treemap</summary>
      <ul>{folders.map(folder => <li key={folder.id}>
        <button className="file-link" onClick={() => onDirectory(folder.id)}>{folder.name}</button> · {size(folder.allocatedBytes)}
      </li>)}</ul>
    </details>}
  </>
}

export function HistoryChart({ points }: { points: HistoryPoint[] }) {
  const host = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const element = host.current
    if (!element) return
    const readings = new Map<number, number>()
    for (const point of points) {
      const timestamp = Date.parse(point.finishedAt)
      const bytes = usedBytes(point)
      if (Number.isFinite(timestamp) && Number.isFinite(bytes)) readings.set(timestamp, bytes)
    }
    const data = [...readings].sort(([a], [b]) => a - b)
    if (data.length === 0) return
    let low = data[0][1]
    let high = low
    for (const [, bytes] of data) {
      low = Math.min(low, bytes)
      high = Math.max(high, bytes)
    }
    const span = high - low || Math.max(high / 100, 4)
    const power = byteScale(high)
    const unit = 1000 ** power
    const digits = power ? Math.min(10, Math.max(0, Math.ceil(Math.log10(5 * unit / span)))) : 0
    const axisNumber = new Intl.NumberFormat(undefined, { maximumFractionDigits: digits })
    const duration = data[data.length - 1][0] - data[0][0]
    const day = 86_400_000
    const axisDate = new Intl.DateTimeFormat(undefined, duration >= day
      ? { month: 'short', day: 'numeric', year: duration >= 365 * day ? 'numeric' : undefined }
      : { hour: 'numeric', minute: '2-digit', second: duration < 10 * 60_000 ? '2-digit' : undefined })
    const tooltipDate = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'medium' })
    const theme = chartTheme(element)
    const seriesColor = theme.color(historyTrends.steady.color)
    const pieces = data.slice(1).flatMap(([timestamp, bytes], index) => {
      const [previousTime, previousBytes] = data[index]
      return timestamp > previousTime ? [{ gt: previousTime, lte: timestamp, color: theme.color(historyTrend(bytes - previousBytes).color) }] : []
    })
    const chart = init(element)
    chart.setOption({
      ...theme.options,
      visualMap: pieces.length > 0 ? {
        type: 'piecewise', dimension: 0, seriesIndex: 0, show: false, pieces,
        outOfRange: { color: seriesColor },
      } : undefined,
      grid: { left: 6, right: 44, top: 16, bottom: 8, containLabel: true },
      tooltip: {
        ...theme.tooltip, trigger: 'axis', axisPointer: { lineStyle: { color: theme.color('--control-line') } },
        formatter: (samples: { value: [number, number]; dataIndex: number }[]) => {
          const sample = samples[0]
          if (!sample) return ''
          const [timestamp, bytes] = sample.value
          const prior = data[sample.dataIndex - 1]
          const precision = Math.max(1, digits + 1)
          const reading = `${tooltipDate.format(timestamp)}\n${size(bytes, precision)} used`
          if (!prior) return reading
          const change = bytes - prior[1]
          const detail = change === 0 ? 'No change' : `${change > 0 ? '+' : '−'}${size(Math.abs(change), precision)}`
          return `${reading}\n${detail} since the previous scan`
        },
      },
      xAxis: {
        type: 'time', splitNumber: 5,
        axisLabel: {
          color: theme.options.textStyle.color, hideOverlap: true, alignMinLabel: 'left', alignMaxLabel: 'right',
          formatter: (timestamp: number) => axisDate.format(timestamp),
        },
        axisLine: { lineStyle: { color: theme.color('--control-line') } },
      },
      yAxis: {
        type: 'value', scale: true, splitNumber: 4, minInterval: 1,
        min: low === 0 ? 0 : undefined,
        axisLabel: {
          formatter: (value: number) => `${axisNumber.format(value / unit)} ${byteUnits[power]}`,
          color: theme.options.textStyle.color, hideOverlap: true,
        },
        splitLine: { lineStyle: { color: theme.color('--line'), type: 'dashed' } },
      },
      series: [{
        name: 'Used storage', type: 'line', data,
        lineStyle: { width: 3 }, itemStyle: { color: seriesColor },
        symbol: 'circle', symbolSize: 6, showSymbol: data.length <= 25,
      }],
    })
    const observer = new ResizeObserver(() => chart.resize())
    observer.observe(element)
    return () => { observer.disconnect(); chart.dispose() }
  }, [points])
  return <figure>
    <div className="chart" ref={host} role="img" aria-label="Line chart showing used storage and changes between completed scans" />
    <figcaption className="chart-key history-key">
      {Object.values(historyTrends).map(trend => <span key={trend.label}>
        <i aria-hidden="true" style={{ background: `var(${trend.color})` }} />{trend.label}
      </span>)}
    </figcaption>
  </figure>
}
