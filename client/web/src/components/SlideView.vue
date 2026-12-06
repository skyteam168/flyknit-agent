<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronLeft, ChevronRight, Maximize2 } from '@lucide/vue'
import type { PreviewSection } from '../types'

// PPT 预览：宿主把每一页画成一份完整的 HTML（自带 CSP，只有 data: 图片和内联样式），
// 这里放进 sandbox="" 的 iframe —— 不给脚本、表单、弹窗、同源任何权限，文件里的内容碰不到界面。
// 页面内部全用 cqw（页宽的百分比）排版，iframe 多宽画面就按比例缩放，不需要脚本。
const props = defineProps<{ sections: PreviewSection[]; aspect?: number | null; images?: Record<string, string> | null }>()
const index = defineModel<number>({ default: 0 })
const { t } = useI18n()

const total = computed(() => props.sections.length)
const slide = computed(() => props.sections[index.value] ?? null)
// 图片在页面里只是占位符 fkimg-N-（同一张母版图不必每页传一遍），放进 iframe 前换回 data URI；
// 只认宿主给的表里有的，换进去的也只能是 data:image/…，CSP 本来就只放行 data: 图片
const html = computed(() => {
  const raw = slide.value?.html ?? ''
  const images = props.images ?? {}
  return raw.replace(/fkimg-\d+-/g, (token) => {
    const uri = images[token]
    return uri && uri.startsWith('data:image/') ? uri : ''
  })
})
const ratio = computed(() => (props.aspect && props.aspect > 0.2 && props.aspect < 5 ? props.aspect : 16 / 9))

function go(i: number) {
  if (!total.value) return
  index.value = Math.min(Math.max(i, 0), total.value - 1)
}

function onKey(e: KeyboardEvent) {
  const k = e.key
  if (k === 'ArrowRight' || k === 'ArrowDown' || k === 'PageDown' || k === ' ') go(index.value + 1)
  else if (k === 'ArrowLeft' || k === 'ArrowUp' || k === 'PageUp') go(index.value - 1)
  else if (k === 'Home') go(0)
  else if (k === 'End') go(total.value - 1)
  else return
  e.preventDefault()
}

// ---------- 放映：整个舞台全屏，点一下 / 方向键翻页，Esc 退出 ----------
const stage = ref<HTMLElement>()
const presenting = ref(false)

async function present() {
  try {
    await stage.value?.requestFullscreen()
    stage.value?.focus()
  } catch {
    /* 不支持全屏就留在原处 */
  }
}

function onFullscreen() {
  presenting.value = !!document.fullscreenElement && document.fullscreenElement === stage.value
}

onMounted(() => document.addEventListener('fullscreenchange', onFullscreen))
onBeforeUnmount(() => document.removeEventListener('fullscreenchange', onFullscreen))
</script>

<template>
  <div class="slides" tabindex="0" @keydown="onKey">
    <div class="bar">
      <button type="button" class="ico" :title="t('ui.preview.prevSlide')" :disabled="index <= 0" @click="go(index - 1)">
        <ChevronLeft :size="16" />
      </button>
      <select class="jump" :value="index" :aria-label="t('ui.preview.jumpSlide')" @change="go(Number(($event.target as HTMLSelectElement).value))">
        <option v-for="(s, i) in sections" :key="i" :value="i">{{ s.title }}</option>
      </select>
      <span class="count">{{ index + 1 }} / {{ total }}</span>
      <button type="button" class="ico" :title="t('ui.preview.nextSlide')" :disabled="index >= total - 1" @click="go(index + 1)">
        <ChevronRight :size="16" />
      </button>
      <span class="gap" />
      <button v-if="slide?.html" type="button" class="ico" :title="t('ui.preview.present')" @click="present">
        <Maximize2 :size="15" />
      </button>
    </div>

    <div ref="stage" class="stage" :class="{ presenting }" tabindex="-1" @keydown="onKey">
      <template v-if="slide?.html">
        <iframe
          :key="index"
          class="frame"
          :style="{ aspectRatio: String(ratio), '--ratio': String(ratio) }"
          :srcdoc="html"
          sandbox=""
          referrerpolicy="no-referrer"
          :title="slide.title"
        />
        <!-- 盖一层透明板：放映时点一下翻页，平时也挡住 iframe 抢走键盘焦点 -->
        <div class="shield" @click="presenting ? go(index + 1) : undefined" />
      </template>
      <article v-else-if="slide" class="plain">
        <h3>{{ slide.title }}</h3>
        <p v-if="slide.text" class="text">{{ slide.text }}</p>
        <p v-else class="hint">{{ t('ui.preview.emptySection') }}</p>
      </article>
    </div>

    <section v-if="slide?.html && slide.notes" class="notes">
      <h4>{{ t('ui.preview.notes') }}</h4>
      <p>{{ slide.notes }}</p>
    </section>
  </div>
</template>

<style scoped>
.slides {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
/* 整块可以接方向键翻页，焦点框不画 */
.slides:focus,
.slides:focus-visible,
.stage:focus,
.stage:focus-visible {
  outline: none;
  box-shadow: none;
}
.bar {
  display: flex;
  gap: 6px;
  align-items: center;
}
.gap {
  flex: 1;
}
.ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 0;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--ink-soft);
  cursor: pointer;
}
.ico:hover:not(:disabled) {
  background: color-mix(in srgb, var(--ink) 7%, transparent);
  color: var(--ink);
}
.ico:disabled {
  opacity: 0.35;
  cursor: default;
}
.jump {
  min-width: 0;
  max-width: 60%;
  padding: 4px 6px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
  font-size: calc(12.5px * var(--font-scale));
}
.count {
  flex: none;
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
  font-variant-numeric: tabular-nums;
}
.stage {
  position: relative;
  outline: none;
}
.frame {
  display: block;
  width: 100%;
  border: 0;
  border-radius: 4px;
  background: #fff;
  box-shadow:
    0 0 0 1px var(--line),
    0 4px 14px color-mix(in srgb, var(--ink) 12%, transparent);
}
.shield {
  position: absolute;
  inset: 0;
}
.stage.presenting {
  display: grid;
  place-items: center;
  background: #000;
}
.stage.presenting .frame {
  width: min(100vw, calc(100vh * var(--ratio)));
  border-radius: 0;
  box-shadow: none;
}
.stage.presenting .shield {
  cursor: pointer;
}
.plain h3 {
  margin: 0 0 10px;
  font-size: calc(15px * var(--font-scale));
}
.plain .text {
  font-size: calc(14px * var(--font-scale));
  line-height: 1.8;
  white-space: pre-wrap;
}
.hint {
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
}
.notes {
  padding: 8px 12px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--ink) 5%, transparent);
}
.notes h4 {
  margin: 0 0 4px;
  color: var(--ink-soft);
  font-size: calc(12px * var(--font-scale));
  font-weight: 600;
}
.notes p {
  margin: 0;
  font-size: calc(13px * var(--font-scale));
  line-height: 1.7;
  white-space: pre-wrap;
}
</style>
