import StorageCore
import SwiftUI

struct Treemap: View {
    let entries: [IndexedEntry]
    let indexed: Int64
    let inspect: (IndexedEntry?) -> Void

    private let palette: [Color] = [
        Color(red: 0.07, green: 0.28, blue: 0.51), Color(red: 0.06, green: 0.36, blue: 0.40),
        Color(red: 0.24, green: 0.27, blue: 0.51), Color(red: 0.15, green: 0.37, blue: 0.49)
    ]

    var body: some View {
        GeometryReader { geometry in
            let rect = CGRect(origin: .zero, size: geometry.size)
            ZStack(alignment: .topLeading) {
                ForEach(Self.layout(entries: entries, indexed: indexed, in: rect)) { tile in
                    if tile.bounds.width > 3 && tile.bounds.height > 3 {
                        Button { inspect(tile.entry) } label: {
                            VStack(alignment: .leading, spacing: 3) {
                                if tile.bounds.width > 72 && tile.bounds.height > 31 {
                                    Text(tile.name).fontWeight(.semibold).lineLimit(1)
                                    if tile.bounds.height > 50 { Text(size(tile.bytes)).font(.caption).lineLimit(1) }
                                }
                            }
                            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
                            .padding(3)
                            .foregroundStyle(.white)
                            .background(palette[tile.id % palette.count], in: RoundedRectangle(cornerRadius: 4))
                        }
                        .buttonStyle(.plain)
                        .frame(width: tile.bounds.width - 2, height: tile.bounds.height - 2)
                        .position(x: tile.bounds.midX, y: tile.bounds.midY)
                        .help("\(tile.name) · \(size(tile.bytes)) allocated")
                        .accessibilityLabel("\(tile.name), \(size(tile.bytes)) allocated")
                    }
                }
            }
        }
    }

    nonisolated static func layout(entries: [IndexedEntry], indexed: Int64, in rect: CGRect) -> [Tile] {
        var items = entries.filter { $0.allocated > 0 }.map { (Optional($0), $0.allocated) }
        let remaining = items.reduce(max(0, indexed)) { $0 - min($0, $1.1) }
        if remaining > 0 { items.append((nil, remaining)) }
        items.sort { $0.1 > $1.1 }
        guard rect.width.isFinite, rect.height.isFinite, rect.width > 0, rect.height > 0, !items.isEmpty else { return [] }
        var pending = [(0..<items.count, rect)]
        var tiles: [Tile] = []
        tiles.reserveCapacity(items.count)
        while let (range, bounds) = pending.popLast() {
            if range.count == 1 {
                let (entry, bytes) = items[range.lowerBound]
                tiles.append(Tile(id: range.lowerBound, entry: entry, bytes: bytes, bounds: bounds))
                continue
            }
            let total = items[range].reduce(0.0) { $0 + Double($1.1) }
            var middle = range.lowerBound
            var partial = 0.0
            repeat {
                partial += Double(items[middle].1)
                middle += 1
            } while partial < total / 2 && middle < range.upperBound - 1
            var first = bounds
            var second = bounds
            if bounds.width >= bounds.height {
                first.size.width *= partial / total
                second.origin.x += first.width
                second.size.width -= first.width
            } else {
                first.size.height *= partial / total
                second.origin.y += first.height
                second.size.height -= first.height
            }
            pending.append((middle..<range.upperBound, second))
            pending.append((range.lowerBound..<middle, first))
        }
        return tiles
    }

    struct Tile: Identifiable {
        let id: Int
        let entry: IndexedEntry?
        let bytes: Int64
        let bounds: CGRect
        var name: String { entry?.name ?? "Other indexed items" }
    }
}
