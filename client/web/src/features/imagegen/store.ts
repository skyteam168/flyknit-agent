/**
 * AI 画图在对话里直接显示（参照 ChatGPT 的生图体验，docs/image-generation.md「对话里的显示」）：
 * generate_image / edit_image 这两次调用不画成默认的工具卡片，而是画成一张图片卡——
 * 画的时候是一片「呼吸」的点阵 + 左上角的阶段文字 + 右下角的百分比；画好了图片直接出现在对话里，
 * 点开看大图，鼠标移上去有「编辑」「复制」「在文件夹中显示」「打开」。
 *
 * 生图接口是一次请求等结果，没有真实进度：百分比按时间估（越往后走得越慢，到 99% 停住），阶段文字跟着百分比换。
 * 图片已经在对话里了，所以画好时不再自动在右侧打开预览（员工要看可以点开大图，或点下面的文件卡片）。
 */
import { registerToolCard } from '../../toolCards'
import { currentState, suppressAutoPreview } from '../../store'
import ImageGenCard from './ImageGenCard.vue'

export const ImageTools = ['generate_image', 'edit_image'] as const

registerToolCard('generate_image', ImageGenCard)
registerToolCard('edit_image', ImageGenCard)

// 刚画完的那次调用是这一轮最后一个工具时，产出的图片不自动在右侧打开（对话里已经显示了）
suppressAutoPreview(() => {
  const tools = Object.values(currentState.value?.tools ?? {})
  const last = tools[tools.length - 1]
  return !!last && (ImageTools as readonly string[]).includes(last.name)
})

/** 每次调用开始画的时间：卡片重新挂载（切走再切回对话）时百分比接着走，不从 0 重来 */
const startedAt = new Map<string, number>()
export function startTime(callId: string): number {
  let t = startedAt.get(callId)
  if (t === undefined) {
    t = Date.now()
    startedAt.set(callId, t)
  }
  return t
}

/**
 * 估计的进度（0–99）：一般 15–40 秒出图。前面走得快、后面越来越慢，永远到不了 100，
 * 真画好了卡片直接换成图片。
 */
export function estimatedPercent(elapsedMs: number): number {
  const s = Math.max(0, elapsedMs) / 1000
  return Math.min(99, Math.floor(99 * (1 - Math.exp(-s / 16))))
}

/** 阶段：0 理解描述 → 1 布置场景 → 2 生成初稿 → 3 细化细节 → 4 即将完成 */
export function stageOf(percent: number): number {
  if (percent < 12) return 0
  if (percent < 35) return 1
  if (percent < 65) return 2
  if (percent < 90) return 3
  return 4
}

/** 工具结果里写着存好的图片路径（ImageFiles.Report：每张一行「- 路径」） */
export function imagePaths(output: string): string[] {
  const out: string[] = []
  for (const line of (output || '').split(/\r?\n/)) {
    const m = /^- (.+\.(?:png|jpe?g|webp|gif|bmp))\s*$/i.exec(line)
    if (m && !out.includes(m[1])) out.push(m[1])
  }
  return out
}

/** 画图卡片的长宽比：方图 1:1、横图 16:9、竖图 9:16（改图保持原图时按 4:3 占位） */
export function aspectOf(args: string): number {
  try {
    const shape = String((JSON.parse(args || '{}') as { shape?: string }).shape ?? '').toLowerCase()
    if (shape === 'landscape') return 16 / 9
    if (shape === 'portrait') return 9 / 16
    if (shape === 'square') return 1
  } catch {
    /* 参数还在流式输出时可能不完整 */
  }
  return 1
}
