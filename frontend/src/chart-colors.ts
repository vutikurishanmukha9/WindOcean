const storageColors = new Map([
  ['Applications', '--chart-applications'],
  ['Personal files', '--chart-personal'],
  ['Windows & system', '--chart-system'],
  ['Caches & temporary', '--chart-temporary'],
  ['Developer storage', '--chart-developer'],
  ['App data', '--chart-app-data'],
  ['Shared files', '--chart-shared'],
  ['Other', '--chart-other'],
])

export function storageColor(category: string) {
  return storageColors.get(category) ?? '--chart-other'
}
