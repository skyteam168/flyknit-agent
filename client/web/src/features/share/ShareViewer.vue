<script setup lang="ts">
/** 打开别人分享来的对话：只读；可以复制到自己的任务接着问，可管理的人能打开「管理分享」 */
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { Copy, CopyPlus, Download, Eye, FileText, Loader2, Settings2, X } from '@lucide/vue'
import { renderMarkdown } from '../../markdown'
import { copyLink, copyToTask, downloadFile, formatSize, share } from './store'

const { t } = useI18n()
const v = computed(() => share.viewing!)
const canManage = computed(() => v.value.data?.role === 'owner' || v.value.data?.role === 'manager')
const when = (iso: string) => (iso ? new Date(iso).toLocaleString() : '')
function manage() {
  share.managing = { id: v.value.id, link: v.value.link }
}
</script>

<template>
  <div class="scrim" @mousedown.self="share.viewing = null">
    <section class="viewer" role="dialog" aria-modal="true" :aria-label="v.data?.title || t('ui.share.viewerTitle')">
      <header>
        <div class="head">
          <h2>{{ v.data?.title || t('ui.share.viewerTitle') }}</h2>
          <p v-if="v.data">
            <Eye :size="13" /> {{ t('ui.share.sharedBy', { name: v.data.owner, dept: v.data.owner_department || '—' }) }} ·
            {{ when(v.data.updated_at) }} · {{ t('ui.share.readOnly') }}
          </p>
        </div>
        <button v-if="v.data" type="button" class="btn primary" @click="copyToTask(v.id)"><CopyPlus :size="14" /> {{ t('ui.share.copyToTask') }}</button>
        <button v-if="v.link" type="button" class="btn" @click="copyLink(v.link)"><Copy :size="14" /> {{ t('ui.share.copyLink') }}</button>
        <button v-if="canManage" type="button" class="btn" @click="manage"><Settings2 :size="14" /> {{ t('ui.share.manage') }}</button>
        <button type="button" class="x" :title="t('ui.share.close')" @click="share.viewing = null"><X :size="16" /></button>
      </header>
      <div v-if="v.loading" class="empty"><Loader2 :size="20" class="spin" /></div>
      <div v-else-if="v.error" class="empty">{{ v.error }}</div>
      <div v-else-if="v.data" class="msgs">
        <div v-for="(m, i) in v.data.messages" :key="i" class="msg" :class="m.role">
          <!-- 内容是别人写的：和对话里的消息一样过 markdown + DOMPurify -->
          <!-- eslint-disable-next-line vue/no-v-html -->
          <div class="md" v-html="renderMarkdown(m.content)" />
        </div>
        <section v-if="v.data.files?.length" class="files">
          <h3>{{ t('ui.share.files', { n: v.data.files.length }) }}</h3>
          <button v-for="f in v.data.files" :key="f.id" type="button" class="file" :title="t('ui.share.download')" @click="downloadFile(v.id, f)">
            <FileText :size="16" />
            <span class="fname">{{ f.name }}</span>
            <small>{{ formatSize(f.size) }}</small>
            <Download :size="14" />
          </button>
          <p class="hint">{{ t('ui.share.downloadHint') }}</p>
        </section>
        <p v-if="v.data.expires_at" class="foot">{{ t('ui.share.expiresAt') }} {{ when(v.data.expires_at) }}</p>
        <p class="foot">{{ t('ui.share.copyHint') }}</p>
      </div>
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
  padding: 32px 24px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
}
.viewer {
  display: flex;
  flex-direction: column;
  width: min(960px, 100%);
  height: 100%;
  max-height: 860px;
  overflow: hidden;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
header {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 14px 18px;
  border-bottom: 1px solid var(--line);
}
.head {
  flex: 1;
  min-width: 0;
}
h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.head p {
  display: flex;
  align-items: center;
  gap: 4px;
  margin: 2px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.x {
  border: 0;
  background: none;
  color: var(--ink-soft);
  cursor: pointer;
}
.msgs {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 18px 24px;
}
.msg {
  max-width: 100%;
  margin: 0 0 14px;
}
.msg.user {
  margin-left: auto;
  width: fit-content;
  max-width: 80%;
  padding: 8px 12px;
  border-radius: 12px;
  background: var(--indigo-wash);
}
.md :deep(p) {
  margin: 0 0 8px;
}
.md :deep(pre) {
  overflow: auto;
}
.md :deep(h1),
.md :deep(h2),
.md :deep(h3) {
  margin: 12px 0 6px;
  font-size: var(--t-md, 15px);
  font-weight: 600;
}
.md :deep(table) {
  display: block;
  overflow: auto;
  margin: 8px 0;
  border-collapse: collapse;
}
.md :deep(th),
.md :deep(td) {
  padding: 6px 12px;
  border: 1px solid var(--line);
  text-align: left;
}
.md :deep(th) {
  background: var(--cloth-sunk);
  font-weight: 600;
}
.md :deep(blockquote) {
  margin: 10px 0;
  padding-left: 12px;
  border-left: 3px solid var(--line-strong);
  color: var(--ink-soft);
}
.files {
  margin: 18px 0 0;
  padding-top: 12px;
  border-top: 1px solid var(--line);
}
.files h3 {
  margin: 0 0 8px;
  font-size: var(--t-sm);
  font-weight: 600;
}
.file {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  max-width: 520px;
  margin: 0 0 6px;
  padding: 8px 10px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--paper);
  color: var(--ink);
  cursor: pointer;
  font: inherit;
  text-align: left;
}
.file:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
.fname {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.file small,
.hint {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.foot {
  margin: 12px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-align: center;
}
.empty {
  display: grid;
  flex: 1;
  place-items: center;
  padding: 16px;
  color: var(--ink-soft);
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
