<script setup lang="ts">
/** 选择要分享的消息（参照截图「选择对话」）：默认整段勾上，可以取消几条；只列员工说的话和 AI 的回答 */
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ImageIcon, Loader2, Paperclip, X } from '@lucide/vue'
import { state } from '../../store'
import { renderMarkdown } from '../../markdown'
import { createShare, replaceContent, share } from './store'

const { t } = useI18n()
const p = computed(() => share.picking!)
const conv = computed(() => state.conversations.find((c) => c.id === p.value.conversationId))
const items = computed(() =>
  (state.byId[p.value.conversationId]?.messages ?? []).filter((m) => (m.role === 'user' || m.role === 'assistant') && m.content.trim()),
)
// 从某条回答点的「分享」：默认还是整段（和截图一样），员工自己取消不要的
const picked = ref<Set<string>>(new Set(items.value.map((m) => m.id)))
const allOn = computed(() => items.value.length > 0 && items.value.every((m) => picked.value.has(m.id)))
const busy = ref(false)
// 第二期：有效期、带上附件（IT 开了 share_attachments 才有这一项）
const expiryDays = ref(0)
const attach = ref(true)
const attachmentCount = computed(() =>
  items.value.filter((m) => picked.value.has(m.id)).reduce((n, m) => n + (m.attachments?.length ?? 0), 0),
)

function toggle(id: string) {
  const next = new Set(picked.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  picked.value = next
}
/** 分享图片：勾选的消息排成一张长图（只在本机生成） */
function makeImage() {
  const ids = items.value.filter((m) => picked.value.has(m.id)).map((m) => m.id)
  if (ids.length) share.poster = { conversationId: p.value.conversationId, ids }
}
function toggleAll() {
  picked.value = allOn.value ? new Set() : new Set(items.value.map((m) => m.id))
}
async function go() {
  if (!picked.value.size || busy.value) return
  busy.value = true
  const ids = items.value.filter((m) => picked.value.has(m.id)).map((m) => m.id)
  const title = conv.value?.title || t('ui.share.untitled')
  const withFiles = attach.value && attachmentCount.value > 0
  if (p.value.shareId) await replaceContent(p.value.shareId, p.value.conversationId, title, ids, withFiles)
  else await createShare(p.value.conversationId, title, ids, { expiryDays: expiryDays.value, attach: withFiles })
  busy.value = false
}
</script>

<template>
  <div class="scrim" @mousedown.self="share.picking = null">
    <section class="picker" role="dialog" aria-modal="true" :aria-label="t('ui.share.pickTitle')">
      <header>
        <h2>{{ t('ui.share.pickTitle') }}</h2>
        <button type="button" class="x" :title="t('ui.share.cancel')" @click="share.picking = null"><X :size="16" /></button>
      </header>
      <p class="hint">{{ t('ui.share.pickHint') }}</p>
      <ul class="list">
        <li v-for="m in items" :key="m.id" :class="{ on: picked.has(m.id), mine: m.role === 'user' }" @click="toggle(m.id)">
          <input type="checkbox" :checked="picked.has(m.id)" :aria-label="t('ui.share.pickOne')" @click.stop="toggle(m.id)" />
          <div class="body">
            <span class="who">{{ m.role === 'user' ? t('ui.share.you') : 'FlyknitBuddy' }}</span>
            <!-- eslint-disable-next-line vue/no-v-html -->
            <div class="md" v-html="renderMarkdown(m.content)" />
          </div>
        </li>
      </ul>
      <footer>
        <label class="all"><input type="checkbox" :checked="allOn" @change="toggleAll" /> {{ t('ui.share.selectAll') }}</label>
        <span class="count">{{ t('ui.share.pickedCount', { n: picked.size }) }}</span>
        <label v-if="share.attachmentsAllowed && attachmentCount" class="opt" :title="t('ui.share.attachHint', { mb: share.attachmentMb })">
          <input v-model="attach" type="checkbox" /> <Paperclip :size="13" /> {{ t('ui.share.attach', { n: attachmentCount }) }}
        </label>
        <label v-if="!p.shareId" class="opt">
          {{ t('ui.share.expiry') }}
          <select v-model.number="expiryDays">
            <option v-for="d in [0, 1, 7, 30, 90]" :key="d" :value="d">{{ d ? t('ui.share.expiryDays', { n: d }) : t('ui.share.expiryNever') }}</option>
          </select>
        </label>
        <button type="button" class="btn" @click="share.picking = null">{{ t('ui.share.cancel') }}</button>
        <button v-if="!p.shareId" type="button" class="btn" :disabled="!picked.size" @click="makeImage">
          <ImageIcon :size="14" /> {{ t('ui.share.makeImage') }}
        </button>
        <button type="button" class="btn primary" :disabled="!picked.size || busy" @click="go">
          <Loader2 v-if="busy" :size="14" class="spin" />
          {{ p.shareId ? t('ui.share.updateContent') : t('ui.share.makeLink') }}
        </button>
      </footer>
    </section>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 40px 24px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
}
.picker {
  display: flex;
  flex-direction: column;
  width: min(860px, 100%);
  height: min(720px, 100%);
  overflow: hidden;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
header {
  display: flex;
  align-items: center;
  padding: 14px 18px 4px;
}
h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 600;
}
.x {
  margin-left: auto;
  border: 0;
  background: none;
  color: var(--ink-soft);
  cursor: pointer;
}
.hint {
  margin: 0;
  padding: 0 18px 10px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  border-bottom: 1px solid var(--line);
}
.list {
  flex: 1;
  min-height: 0;
  overflow: auto;
  margin: 0;
  padding: 10px 14px;
  list-style: none;
}
.list li {
  display: flex;
  gap: 10px;
  padding: 10px;
  border-radius: 10px;
  cursor: pointer;
  opacity: 0.55;
}
.list li.on {
  opacity: 1;
}
.list li:hover {
  background: var(--paper);
}
.list input {
  flex: none;
  margin-top: 3px;
}
.body {
  min-width: 0;
  flex: 1;
}
.who {
  display: block;
  margin-bottom: 2px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.mine .who {
  color: var(--indigo);
}
.md {
  max-height: 180px;
  overflow: hidden;
  font-size: var(--t-sm);
  mask-image: linear-gradient(to bottom, #000 75%, transparent);
}
.md :deep(p) {
  margin: 0 0 6px;
}
footer {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 12px 18px;
  border-top: 1px solid var(--line);
}
.all {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: var(--t-sm);
}
.opt {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.opt select {
  height: 28px;
  padding: 0 6px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--paper);
  color: var(--ink);
  font: inherit;
}
.count {
  margin-right: auto;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
</style>
