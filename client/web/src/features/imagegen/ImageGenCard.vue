<script setup lang="ts">
/**
 * 画图卡片（generate_image / edit_image 这次调用，见 store.ts）：
 * - 在画：点阵动画 + 左上角阶段文字 + 右下角估计的百分比；
 * - 等员工确认：点阵变暗、写「确认后开始画」（确认按钮在输入框上方的确认条里，和别的操作一样）；
 * - 画好了：图片直接显示，点开看大图；鼠标移上去：编辑（把「修改这张图片」放进输入框）、复制、在文件夹中显示、用系统程序打开；
 * - 没画成（失败、被拦、员工拒绝）：照常显示默认的工具卡片，原因写在里面。
 */
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Check, Copy, ExternalLink, FolderOpen, Pencil } from '@lucide/vue'
import ToolCard from '../../components/ToolCard.vue'
import { convState, launchFile, revealFile, state, toast } from '../../store'
import { loadThumb, openGallery, thumbs } from '../../imageGallery'
import type { OutputFile, ToolActivity } from '../../types'
import DotField from './DotField.vue'
import { aspectOf, estimatedPercent, imagePaths, stageOf, startTime } from './store'

const props = defineProps<{ name: string; callId: string; args: string; conversationId: string; output: string }>()
const { t } = useI18n()

const tool = computed<ToolActivity | undefined>(() => convState(props.conversationId).tools[props.callId])
const phase = computed(() => tool.value?.state ?? (props.output ? 'done' : 'running'))
const output = computed(() => props.output || tool.value?.output || '')
const paths = computed(() => (phase.value === 'done' ? imagePaths(output.value) : []))
const editing = computed(() => props.name === 'edit_image')

// 改图不填 shape 时保持原图比例，占位按 4:3
const aspect = computed(() => {
  const a = aspectOf(props.args)
  if (editing.value && !/"shape"\s*:\s*"(square|landscape|portrait)"/i.test(props.args)) return 4 / 3
  return a
})
const frameWidth = computed(() => (aspect.value > 1.2 ? 560 : aspect.value < 0.8 ? 300 : 440))

// ---------- 在画：百分比和阶段 ----------
const now = ref(Date.now())
let timer = 0
function tick() {
  now.value = Date.now()
}
watch(
  phase,
  (p) => {
    window.clearInterval(timer)
    if (p === 'running') {
      startTime(props.callId)
      tick()
      timer = window.setInterval(tick, 250)
    }
  },
  { immediate: true },
)
onBeforeUnmount(() => window.clearInterval(timer))

const percent = computed(() => estimatedPercent(now.value - startTime(props.callId)))
const stageText = computed(() => t(`ui.imageGen.${editing.value ? 'edit' : 'gen'}Stage${stageOf(percent.value)}`))

// ---------- 画好了 ----------
const images = computed(() => paths.value.map((p) => ({ path: p, name: p.split(/[\\/]/).pop() || p })))
function load() {
  for (const img of images.value) void loadThumb(img.path)
}
onMounted(load)
watch(() => paths.value.join('|'), load)

function fileOf(path: string): OutputFile {
  const name = path.split(/[\\/]/).pop() || path
  return { path, name, extension: (/\.[^.]+$/.exec(name)?.[0] ?? '').toLowerCase(), size: 0, modifiedAt: '', previewable: true, exists: true }
}

function edit(path: string) {
  state.composerFill = t('ui.imageGen.editPrompt', { path })
  window.dispatchEvent(new Event('flyknit:focus-input'))
}

const copied = ref('')
/** 复制成 PNG（剪贴板只认 PNG：JPG / WEBP 先在 canvas 上画一遍） */
async function copy(path: string) {
  try {
    const src = thumbs[path] || (await loadThumb(path))
    if (!src) throw new Error('no image')
    const img = new Image()
    img.src = src
    await img.decode()
    const c = document.createElement('canvas')
    c.width = img.naturalWidth
    c.height = img.naturalHeight
    c.getContext('2d')!.drawImage(img, 0, 0)
    const blob = await new Promise<Blob | null>((resolve) => c.toBlob(resolve, 'image/png'))
    if (!blob) throw new Error('no blob')
    await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })])
    copied.value = path
    window.setTimeout(() => {
      if (copied.value === path) copied.value = ''
    }, 1500)
  } catch {
    toast(t('ui.imageGen.copyFailed'))
  }
}
</script>

<template>
  <!-- 在画 / 等确认 -->
  <div v-if="phase === 'running' || phase === 'waiting'" class="gen" :style="{ width: `min(100%, ${frameWidth}px)` }">
    <div class="frame" :style="{ aspectRatio: String(aspect) }" role="status" :aria-label="phase === 'waiting' ? t('ui.imageGen.waiting') : stageText">
      <DotField class="field" :dim="phase === 'waiting'" />
      <span class="stage">
        <Transition name="stage" mode="out-in">
          <span :key="phase === 'waiting' ? 'w' : stageText">{{ phase === 'waiting' ? t('ui.imageGen.waiting') : stageText }}</span>
        </Transition>
      </span>
      <span v-if="phase === 'running'" class="pct">{{ percent }}%</span>
    </div>
  </div>

  <!-- 画好了 -->
  <div v-else-if="images.length" class="done" :class="{ many: images.length > 1 }" :style="{ width: images.length > 1 ? 'min(100%, 560px)' : `min(100%, ${frameWidth}px)` }">
    <figure v-for="(img, i) in images" :key="img.path" class="shot">
      <button type="button" class="pic" :title="t('ui.imageGen.view')" @click="openGallery(images, i)">
        <img v-if="thumbs[img.path]" :src="thumbs[img.path]" :alt="img.name" />
        <span v-else class="ph" :style="{ aspectRatio: String(aspect) }" />
      </button>
      <div class="bar">
        <button type="button" class="pill" @click="edit(img.path)"><Pencil :size="14" /> {{ t('ui.imageGen.edit') }}</button>
        <span class="grow" />
        <button type="button" class="round" :title="t('ui.imageGen.copy')" :aria-label="t('ui.imageGen.copy')" @click="copy(img.path)">
          <component :is="copied === img.path ? Check : Copy" :size="15" />
        </button>
        <button type="button" class="round" :title="t('ui.imageGen.reveal')" :aria-label="t('ui.imageGen.reveal')" @click="revealFile(fileOf(img.path))">
          <FolderOpen :size="15" />
        </button>
        <button type="button" class="round" :title="t('ui.imageGen.open')" :aria-label="t('ui.imageGen.open')" @click="launchFile(fileOf(img.path))">
          <ExternalLink :size="15" />
        </button>
      </div>
    </figure>
  </div>

  <!-- 没画成：默认工具卡片（失败原因、被拦原因都在里面） -->
  <ToolCard
    v-else
    :tool="tool ?? { callId, name, summary: '', args, risk: 'auto', state: 'done', output }"
    :conversation-id="conversationId"
  />
</template>

<style scoped>
.gen,
.done {
  margin: 8px 0;
}
.frame {
  position: relative;
  overflow: hidden;
  border-radius: 18px;
  background: color-mix(in srgb, var(--indigo) 4%, var(--loom));
  border: 1px solid color-mix(in srgb, var(--indigo) 10%, var(--line));
}
:root[data-theme='dark'] .frame {
  background: #050608;
  border-color: color-mix(in srgb, var(--indigo) 18%, transparent);
}
.field {
  position: absolute;
  inset: 0;
}
.stage {
  position: absolute;
  top: 16px;
  left: 18px;
  color: var(--ink-soft);
  font-size: calc(15px * var(--font-scale));
  letter-spacing: 0.02em;
}
.pct {
  position: absolute;
  right: 14px;
  bottom: 14px;
  padding: 4px 12px;
  border-radius: 999px;
  background: color-mix(in srgb, var(--ink) 8%, transparent);
  color: var(--indigo);
  font-size: calc(14px * var(--font-scale));
  font-variant-numeric: tabular-nums;
}
:root[data-theme='dark'] .pct {
  background: rgb(255 255 255 / 10%);
}
.stage-enter-active,
.stage-leave-active {
  transition: opacity 0.35s ease, transform 0.35s ease;
}
.stage-enter-from {
  opacity: 0;
  transform: translateY(4px);
}
.stage-leave-to {
  opacity: 0;
  transform: translateY(-4px);
}

.done {
  display: grid;
  gap: 8px;
}
.done.many {
  grid-template-columns: 1fr 1fr;
}
.shot {
  position: relative;
  margin: 0;
  overflow: hidden;
  border-radius: 18px;
  animation: reveal 0.5s ease-out;
}
.pic {
  display: block;
  width: 100%;
  padding: 0;
  border: 0;
  background: var(--loom);
  cursor: zoom-in;
}
.pic img {
  display: block;
  width: 100%;
  height: auto;
}
.ph {
  display: block;
  width: 100%;
}
.bar {
  position: absolute;
  right: 0;
  bottom: 0;
  left: 0;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 10px;
  background: linear-gradient(transparent, rgb(0 0 0 / 35%));
  opacity: 0;
  transition: opacity 0.15s ease;
}
.shot:hover .bar,
.shot:focus-within .bar {
  opacity: 1;
}
.grow {
  flex: 1;
}
.pill,
.round {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
  border: 0;
  background: rgb(30 30 30 / 72%);
  color: #fff;
  cursor: pointer;
  backdrop-filter: blur(6px);
}
.pill {
  height: 30px;
  padding: 0 12px;
  border-radius: 999px;
  font-size: var(--t-sm);
}
.round {
  width: 30px;
  height: 30px;
  border-radius: 50%;
}
.pill:hover,
.round:hover {
  background: rgb(30 30 30 / 90%);
}
@keyframes reveal {
  from {
    opacity: 0;
    filter: blur(12px);
    transform: scale(0.985);
  }
  to {
    opacity: 1;
    filter: none;
    transform: none;
  }
}
@media (prefers-reduced-motion: reduce) {
  .shot {
    animation: none;
  }
}
</style>
