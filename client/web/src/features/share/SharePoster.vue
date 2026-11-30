<script setup lang="ts">
/**
 * 分享图片（第三期）：把勾选的消息排成一张长图。先在这里预览，员工点「保存图片 / 复制图片」时
 * 把长图挪到左上角、盖住其它东西，宿主用 DevTools 协议把界面临时撑到长图的大小截下来（MainWindow.CapturePageAsync），
 * 截完马上恢复。图片只在本机生成，不上传服务器。
 *
 * 长图固定用浅色，跟着谁的主题都一样好看；内容和对话里一样过 markdown + DOMPurify。
 */
import { computed, nextTick, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ClipboardCopy, Download, Loader2, X } from '@lucide/vue'
import mark from '../../assets/flyknitbuddy-mark.png'
import { state, toast } from '../../store'
import { bridge } from '../../bridge'
import { renderMarkdown } from '../../markdown'
import { share } from './store'

const { t } = useI18n()
const p = computed(() => share.poster!)
const conv = computed(() => state.conversations.find((c) => c.id === p.value.conversationId))
const title = computed(() => conv.value?.title || t('ui.share.untitled'))
const messages = computed(() =>
  (state.byId[p.value.conversationId]?.messages ?? []).filter((m) => p.value.ids.includes(m.id) && m.content.trim()),
)
const who = computed(() => share.me?.name || t('ui.share.you'))
const today = new Date().toLocaleDateString()
const posterEl = ref<HTMLElement | null>(null)
const capturing = ref(false)
const busy = ref<'' | 'save' | 'copy'>('')

/** 等界面真的画好（挪位置、图片加载）再截 */
async function settle() {
  await nextTick()
  const imgs = Array.from(posterEl.value?.querySelectorAll('img') ?? [])
  await Promise.all(imgs.map((img) => (img.complete ? null : new Promise((r) => img.addEventListener('load', r, { once: true })))))
  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)))
}

async function make(action: 'save' | 'copy') {
  if (busy.value || !posterEl.value) return
  busy.value = action
  capturing.value = true
  try {
    await settle()
    const rect = posterEl.value.getBoundingClientRect()
    type R = { ok: boolean; message?: string; path?: string; copied?: boolean; tooLong?: boolean }
    const r: R = await bridge
      .share<R>('image', { width: Math.ceil(rect.width), height: Math.ceil(rect.height), action, title: title.value })
      .catch((e) => ({ ok: false, message: String(e) }))
    if (r.tooLong) toast(t('ui.share.imageTooLong'))
    else if (!r.ok) {
      if (r.message) toast(r.message)
    } else {
      toast(r.copied ? t('ui.share.imageCopied') : t('ui.share.imageSaved'))
      share.poster = null
      share.picking = null
    }
  } finally {
    capturing.value = false
    busy.value = ''
  }
}
</script>

<template>
  <div class="stage" :class="{ capturing }" @mousedown.self="!busy && (share.poster = null)">
    <div class="scroller">
      <article ref="posterEl" class="poster">
        <header class="p-head">
          <img :src="mark" alt="" class="p-mark" />
          <div class="p-titles">
            <h1>{{ title }}</h1>
            <p>{{ t('ui.share.posterBy', { name: who, date: today }) }}</p>
          </div>
        </header>
        <section class="p-body">
          <div v-for="m in messages" :key="m.id" class="p-msg" :class="m.role">
            <span class="p-who">{{ m.role === 'user' ? who : 'FlyknitBuddy' }}</span>
            <!-- eslint-disable-next-line vue/no-v-html -->
            <div class="p-md" v-html="renderMarkdown(m.content)" />
          </div>
        </section>
        <footer class="p-foot">
          <img :src="mark" alt="" />
          <span>{{ t('ui.share.posterFooter') }}</span>
        </footer>
      </article>
    </div>
    <aside v-if="!capturing" class="tools">
      <p class="tip">{{ t('ui.share.posterTip', { n: messages.length }) }}</p>
      <button type="button" class="btn primary" :disabled="!!busy" @click="make('save')">
        <Loader2 v-if="busy === 'save'" :size="15" class="spin" /><Download v-else :size="15" /> {{ t('ui.share.saveImage') }}
      </button>
      <button type="button" class="btn" :disabled="!!busy" @click="make('copy')">
        <Loader2 v-if="busy === 'copy'" :size="15" class="spin" /><ClipboardCopy v-else :size="15" /> {{ t('ui.share.copyImage') }}
      </button>
      <button type="button" class="btn ghost" :disabled="!!busy" @click="share.poster = null"><X :size="15" /> {{ t('ui.share.back') }}</button>
    </aside>
  </div>
</template>

<style scoped>
.stage {
  position: fixed;
  inset: 0;
  z-index: 70;
  display: flex;
  gap: 20px;
  justify-content: center;
  padding: 28px 24px;
  background: color-mix(in srgb, #10131c 55%, transparent);
}
.scroller {
  overflow: auto;
  max-height: 100%;
  border-radius: 14px;
  box-shadow: 0 12px 40px rgba(0, 0, 0, 0.3);
}
/* 截图时：长图挪到左上角、背景纯白、别的都不画（宿主只截左上角这一块） */
.stage.capturing {
  z-index: 2147483647;
  display: block;
  padding: 0;
  background: #fff;
}
.stage.capturing .scroller {
  overflow: visible;
  max-height: none;
  border-radius: 0;
  box-shadow: none;
}
.tools {
  display: flex;
  flex-direction: column;
  gap: 8px;
  width: 180px;
  align-self: flex-start;
  padding: 14px;
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.tools .tip {
  margin: 0 0 4px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  line-height: 1.5;
}
.tools .btn {
  justify-content: center;
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

/* ---------- 长图本身：固定浅色 ---------- */
.poster {
  width: 750px;
  background: #ffffff;
  color: #1f2330;
  font-family: 'Microsoft YaHei UI', 'Segoe UI', 'Be Vietnam Pro', sans-serif;
  font-size: 15px;
  line-height: 1.7;
}
.p-head {
  display: flex;
  align-items: center;
  gap: 14px;
  padding: 28px 32px 22px;
  background: linear-gradient(135deg, #eef1ff, #f7f8fc);
  border-bottom: 1px solid #e6e8ee;
}
.p-mark {
  width: 48px;
  height: 48px;
  object-fit: contain;
}
.p-titles h1 {
  margin: 0;
  font-size: 20px;
  font-weight: 700;
  line-height: 1.4;
}
.p-titles p {
  margin: 2px 0 0;
  color: #7a8092;
  font-size: 13px;
}
.p-body {
  padding: 22px 32px 8px;
}
.p-msg {
  margin: 0 0 18px;
}
.p-msg.user {
  margin-left: auto;
  width: fit-content;
  max-width: 85%;
  padding: 10px 14px;
  border-radius: 14px;
  background: #eef1ff;
}
.p-who {
  display: block;
  margin-bottom: 4px;
  color: #9aa0ae;
  font-size: 12px;
}
.p-msg.user .p-who {
  color: #3446c9;
}
.p-md :deep(p) {
  margin: 0 0 8px;
}
.p-md :deep(p:last-child) {
  margin-bottom: 0;
}
.p-md :deep(h1),
.p-md :deep(h2),
.p-md :deep(h3) {
  margin: 14px 0 6px;
  font-size: 16px;
  font-weight: 700;
}
.p-md :deep(ul),
.p-md :deep(ol) {
  margin: 4px 0 8px;
  padding-left: 22px;
}
.p-md :deep(table) {
  width: 100%;
  margin: 8px 0;
  border-collapse: collapse;
  font-size: 13px;
}
.p-md :deep(th),
.p-md :deep(td) {
  padding: 6px 10px;
  border: 1px solid #e6e8ee;
  text-align: left;
}
.p-md :deep(th) {
  background: #f4f6f9;
}
.p-md :deep(pre) {
  padding: 10px 12px;
  border-radius: 8px;
  background: #f4f6f9;
  white-space: pre-wrap;
  word-break: break-all;
  font-size: 12.5px;
}
.p-md :deep(code) {
  font-family: Consolas, 'Cascadia Mono', monospace;
}
.p-md :deep(blockquote) {
  margin: 8px 0;
  padding-left: 12px;
  border-left: 3px solid #d5d9e3;
  color: #5c6272;
}
.p-md :deep(img) {
  max-width: 100%;
}
.p-md :deep(a) {
  color: #3446c9;
  text-decoration: none;
}
/* 代码块上的「复制」等按钮在图片里没用 */
.p-md :deep(button) {
  display: none;
}
.p-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
  padding: 16px 32px 22px;
  border-top: 1px solid #eef0f4;
  color: #9aa0ae;
  font-size: 12px;
}
.p-foot img {
  width: 20px;
  height: 20px;
  object-fit: contain;
}
</style>
