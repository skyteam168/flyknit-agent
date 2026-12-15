<script setup lang="ts">
/** 左侧「分享」：分享给我的 / 我分享的；粘贴链接直接打开 */
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Inbox, Link2, Send, Share2 } from '@lucide/vue'
import { loadInbox, loadMine, openShare, share, type ShareSummary } from './store'

const { t } = useI18n()
const tab = ref<'inbox' | 'mine'>('inbox')
const link = ref('')
onMounted(() => {
  void loadInbox()
  void loadMine()
})
const when = (iso: string) => (iso ? new Date(iso).toLocaleString() : '')
function manage(s: ShareSummary) {
  share.managing = { id: s.id, link: '' }
}
function open() {
  if (link.value.trim()) void openShare(link.value)
  link.value = ''
}
</script>

<template>
  <div class="page">
    <header>
      <h1><Share2 :size="20" /> {{ t('ui.share.pageTitle') }}</h1>
      <p>{{ t('ui.share.pageHint') }}</p>
      <form class="paste" @submit.prevent="open">
        <Link2 :size="15" />
        <input v-model="link" :placeholder="t('ui.share.pastePlaceholder')" />
        <button type="submit" class="btn primary" :disabled="!link.trim()">{{ t('ui.share.open') }}</button>
      </form>
    </header>
    <nav class="tabs">
      <button type="button" :class="{ on: tab === 'inbox' }" @click="tab = 'inbox'"><Inbox :size="14" /> {{ t('ui.share.inbox') }} <em v-if="share.inbox.length">{{ share.inbox.length }}</em></button>
      <button type="button" :class="{ on: tab === 'mine' }" @click="tab = 'mine'"><Send :size="14" /> {{ t('ui.share.mine') }} <em v-if="share.mine.length">{{ share.mine.length }}</em></button>
    </nav>
    <ul v-if="(tab === 'inbox' ? share.inbox : share.mine).length" class="list">
      <li v-for="s in tab === 'inbox' ? share.inbox : share.mine" :key="s.id">
        <button type="button" class="main" @click="openShare(s.id)">
          <strong>
            <span v-if="tab === 'inbox' && !share.seen.includes(s.id)" class="dot" />
            {{ s.title }}
          </strong>
          <small>
            <template v-if="tab === 'inbox'">{{ t('ui.share.sharedBy', { name: s.owner, dept: s.owner_department || '—' }) }} · </template>
            {{ t('ui.share.messageCount', { n: s.message_count }) }} · {{ t(`ui.share.scopeShort.${s.scope}`) }}
            <template v-if="tab === 'mine'"> · {{ t('ui.share.views', { n: s.views }) }}</template>
            <b v-if="s.expired" class="expired"> · {{ t('ui.share.expiredTag') }}</b>
            · {{ when(s.updated_at) }}
          </small>
        </button>
        <span v-if="tab === 'inbox'" class="role">{{ t(`ui.share.role.${s.role || 'reader'}`) }}</span>
        <button v-if="tab === 'mine' || s.role === 'manager'" type="button" class="btn" @click="manage(s)">{{ t('ui.share.manage') }}</button>
      </li>
    </ul>
    <div v-else class="empty">{{ tab === 'inbox' ? t('ui.share.inboxEmpty') : t('ui.share.mineEmpty') }}</div>
  </div>
</template>

<style scoped>
.page {
  /* 页面自己滚（外层不滚）；内容仍居中、最宽 880，滚动条贴着窗口右边 */
  flex: 1;
  min-width: 0;
  min-height: 0;
  overflow-y: auto;
  padding: 28px max(32px, calc((100% - 880px) / 2 + 32px));
}
h1 {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0;
  font-size: var(--t-xl, 20px);
  font-weight: 600;
}
header p {
  margin: 6px 0 14px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.paste {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 6px 6px 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--paper);
  color: var(--ink-faint);
}
.paste input {
  flex: 1;
  min-width: 0;
  border: 0;
  background: none;
  color: var(--ink);
  font: inherit;
  outline: none;
}
.tabs {
  display: flex;
  gap: 4px;
  margin: 18px 0 8px;
  border-bottom: 1px solid var(--line);
}
.tabs button {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 8px 12px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: none;
  color: var(--ink-soft);
  cursor: pointer;
  font: inherit;
}
.tabs button.on {
  border-bottom-color: var(--indigo);
  color: var(--indigo);
}
.tabs em {
  font-style: normal;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.list {
  margin: 0;
  padding: 0;
  list-style: none;
}
.list li {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 10px 8px;
  border-bottom: 1px solid var(--line);
}
.main {
  flex: 1;
  min-width: 0;
  border: 0;
  background: none;
  color: inherit;
  text-align: left;
  cursor: pointer;
  font: inherit;
}
.main strong {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.main small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.main:hover strong {
  color: var(--indigo);
}
.expired {
  color: var(--red, #c4362d);
  font-weight: 500;
}
.dot {
  flex: none;
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--danger, #e5484d);
}
.role {
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--paper);
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.empty {
  padding: 48px 0;
  color: var(--ink-faint);
  text-align: center;
}
</style>
