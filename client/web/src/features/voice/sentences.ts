/**
 * 边生成边念：从正在流式输出的回答里找出「已经完整、可以先念」的部分。
 *
 * 不能在表格、代码块中间切：切开以后每一小段都会被朗读改写成「这里有一张表格」，念好几遍。
 * 所以表格行、代码块里不切；表格要等到它后面出现了普通的一行，才把整张表格连同前文一起交出去。
 */

const SENTENCE_END = '。！？!?；;'

/**
 * 返回 text 里从 from 往后、最靠后的一个可以切的位置（这之前的都可以念了）；没有返回 -1。
 * 能切的位置：普通行里的句末标点之后、普通行（或表格、代码块整体）结束的换行之后。
 */
export function lastBoundary(text: string, from: number): number {
  let end = -1
  let inFence = false
  let tableOpen = false
  let pos = 0
  while (pos < text.length) {
    const nl = text.indexOf('\n', pos)
    const complete = nl >= 0
    const lineEnd = complete ? nl : text.length
    const line = text.slice(pos, lineEnd).trim()
    const at = (p: number) => {
      if (p > from) end = p
    }
    if (line.startsWith('```') || line.startsWith('~~~')) {
      // 代码块开始或结束；没写完整的这一行先不管
      if (!complete) break
      inFence = !inFence
      if (!inFence) at(lineEnd + 1)
    } else if (inFence) {
      // 代码块里面：不切
    } else if (line.startsWith('|') || (!complete && line === '')) {
      // 表格行（或者刚换行、还不知道下一行是什么）：先不切
      if (line.startsWith('|')) tableOpen = true
    } else {
      // 普通的一行：前面如果是表格，表格到这里结束了，表格整体可以交出去
      if (tableOpen) {
        at(pos)
        tableOpen = false
      }
      // 只写了一个反引号开头的半行，可能是代码块，等它写完
      if (!complete && line.startsWith('`')) break
      for (let i = Math.max(pos, from); i < lineEnd; i++) {
        const c = text[i]
        if (SENTENCE_END.includes(c) || (c === '.' && i + 1 < text.length && /\s/.test(text[i + 1]))) at(i + 1)
      }
      if (complete) at(lineEnd + 1)
    }
    if (!complete) break
    pos = lineEnd + 1
  }
  return end
}
