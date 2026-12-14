<script setup lang="ts">
/**
 * 「正在画」的点阵：一格一格的小点，几团看不见的光在画面里慢慢游走，经过的地方点变大变亮，
 * 整体再随呼吸轻轻起伏——表示图片正在成形（参照 ChatGPT 生图时的点阵动画）。
 * 用 canvas 画，跟着容器大小和屏幕倍率；看不见时（切走、最小化）浏览器自己会停 requestAnimationFrame。
 * 系统开了「减少动态效果」时只画一帧静止的点阵。
 */
import { onBeforeUnmount, onMounted, ref } from 'vue'

const props = defineProps<{ dim?: boolean }>()

const canvas = ref<HTMLCanvasElement | null>(null)
let frame = 0
let observer: ResizeObserver | null = null
let width = 0
let height = 0
let color = '30, 102, 253'

/** 点与点的间距（CSS 像素） */
const Gap = 14

function readColor() {
  // 跟着主题的品牌色（--indigo），读不到就用品牌蓝
  const el = canvas.value
  if (!el) return
  const probe = document.createElement('span')
  probe.style.color = 'var(--indigo, #1e66fd)'
  el.parentElement?.appendChild(probe)
  const rgb = /rgba?\((\d+),\s*(\d+),\s*(\d+)/.exec(getComputedStyle(probe).color)
  probe.remove()
  if (rgb) color = `${rgb[1]}, ${rgb[2]}, ${rgb[3]}`
}

function resize() {
  const el = canvas.value
  if (!el) return
  const r = el.getBoundingClientRect()
  const ratio = window.devicePixelRatio || 1
  width = r.width
  height = r.height
  el.width = Math.max(1, Math.round(r.width * ratio))
  el.height = Math.max(1, Math.round(r.height * ratio))
  el.getContext('2d')?.setTransform(ratio, 0, 0, ratio, 0, 0)
}

/** 三团光：各自按不同的速度绕圈，位置是 0–1 的相对坐标 */
function blobs(t: number) {
  return [
    { x: 0.5 + 0.28 * Math.sin(t * 0.37), y: 0.5 + 0.22 * Math.cos(t * 0.29), r: 0.34 },
    { x: 0.5 + 0.3 * Math.cos(t * 0.23 + 1.7), y: 0.5 + 0.26 * Math.sin(t * 0.41 + 0.6), r: 0.28 },
    { x: 0.5 + 0.22 * Math.sin(t * 0.53 + 3.1), y: 0.5 + 0.3 * Math.cos(t * 0.19 + 2.2), r: 0.22 },
  ]
}

function draw(now: number) {
  const ctx = canvas.value?.getContext('2d')
  if (!ctx || width <= 0 || height <= 0) return
  const t = now / 1000
  ctx.clearRect(0, 0, width, height)
  const cols = Math.floor(width / Gap)
  const rows = Math.floor(height / Gap)
  const ox = (width - (cols - 1) * Gap) / 2
  const oy = (height - (rows - 1) * Gap) / 2
  const lights = blobs(t)
  // 呼吸：整片点阵 4 秒一个来回，轻轻放大缩小
  const breath = 0.85 + 0.15 * Math.sin(t * 1.6)
  const aspect = width / height
  const scale = props.dim ? 0.45 : 1
  for (let i = 0; i < cols; i++) {
    for (let j = 0; j < rows; j++) {
      const u = cols > 1 ? i / (cols - 1) : 0.5
      const v = rows > 1 ? j / (rows - 1) : 0.5
      let glow = 0
      for (const b of lights) {
        const dx = (u - b.x) * aspect
        const dy = v - b.y
        glow += Math.exp(-(dx * dx + dy * dy) / (2 * b.r * b.r))
      }
      // 边上淡出去，中间亮
      const edge = Math.min(1, Math.min(u, 1 - u, v, 1 - v) * 6)
      const level = Math.min(1, glow * 0.75) * edge * breath * scale
      const radius = 0.6 + level * 3.1
      ctx.beginPath()
      ctx.arc(ox + i * Gap, oy + j * Gap, radius, 0, Math.PI * 2)
      ctx.fillStyle = `rgba(${color}, ${0.12 + level * 0.85})`
      ctx.fill()
    }
  }
}

function loop(now: number) {
  draw(now)
  frame = requestAnimationFrame(loop)
}

onMounted(() => {
  readColor()
  resize()
  observer = new ResizeObserver(() => {
    resize()
    draw(performance.now())
  })
  if (canvas.value) observer.observe(canvas.value)
  if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) draw(4000)
  else frame = requestAnimationFrame(loop)
})

onBeforeUnmount(() => {
  cancelAnimationFrame(frame)
  observer?.disconnect()
})
</script>

<template>
  <canvas ref="canvas" class="dots" aria-hidden="true" />
</template>

<style scoped>
.dots {
  display: block;
  width: 100%;
  height: 100%;
}
</style>
