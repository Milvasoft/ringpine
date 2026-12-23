/** Çağrı grafiğinin soldan sağa katmanlı yerleşimi. Saf hesap: aynı veri hep aynı resmi verir. */
export interface Placed { id: string; x: number; y: number }
export const BOX = { w: 228, h: 62, dx: 108, dy: 20 }

export function layers(ids: string[], edges: { from: string; to: string }[]): { at: Map<string, Placed>; w: number; h: number } {
  const known = new Set(ids), out = new Map(ids.map((x) => [x, [] as string[]])), into = new Map(ids.map((x) => [x, [] as string[]]))
  for (const e of edges) if (e.from !== e.to && known.has(e.from) && known.has(e.to)) { out.get(e.from)!.push(e.to); into.get(e.to)!.push(e.from) }
  // Karşılıklı çağrılar döngü yapar; derine inerken geri dönen ok sıralamaya katılmaz
  const state = new Map<string, 1 | 2>(), order: string[] = [], down = new Map(ids.map((x) => [x, [] as string[]]))
  const visit = (root: string) => {
    const stack: [string, number][] = [[root, 0]]; state.set(root, 1)
    while (stack.length) {
      const top = stack[stack.length - 1], next = out.get(top[0])![top[1]++]
      if (next === undefined) { state.set(top[0], 2); order.push(top[0]); stack.pop() } else if (state.get(next) !== 1) { down.get(top[0])!.push(next); if (!state.has(next)) { state.set(next, 1); stack.push([next, 0]) } }
    }
  }
  for (const x of [...ids].sort((a, b) => into.get(a)!.length - into.get(b)!.length)) if (!state.has(x)) visit(x)
  const rank = new Map(ids.map((x) => [x, 0]))
  for (const x of order.reverse()) for (const y of down.get(x)!) rank.set(y, Math.max(rank.get(y)!, rank.get(x)! + 1))
  const cols: string[][] = []
  for (const x of ids) (cols[rank.get(x)!] ??= []).push(x)
  // Kesişen okları azaltmak için her sütun komşularının ortasına göre birkaç kez sıralanır
  const pos = new Map<string, number>(), number = () => cols.forEach((c) => c.forEach((x, i) => pos.set(x, i - (c.length - 1) / 2)))
  number()
  for (let round = 0; round < 6; round++) {
    const near = round % 2 ? out : into
    for (const c of round % 2 ? [...cols].reverse() : cols) {
      const mid = new Map(c.map((x) => { const l = near.get(x)!; return [x, l.length ? l.reduce((s, y) => s + pos.get(y)!, 0) / l.length : pos.get(x)!] }))
      c.sort((a, b) => mid.get(a)! - mid.get(b)!); c.forEach((x, i) => pos.set(x, i - (c.length - 1) / 2))
    }
  }
  const tall = Math.max(1, ...cols.map((c) => c.length)), h = tall * (BOX.h + BOX.dy) - BOX.dy, at = new Map<string, Placed>()
  cols.forEach((c, i) => c.forEach((x) => at.set(x, { id: x, x: i * (BOX.w + BOX.dx), y: h / 2 + pos.get(x)! * (BOX.h + BOX.dy) - BOX.h / 2 })))
  return { at, w: Math.max(1, cols.length) * (BOX.w + BOX.dx) - BOX.dx, h }
}
