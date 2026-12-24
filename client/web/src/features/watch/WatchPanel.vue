<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ArrowLeftRight, Check, CircleAlert, LoaderCircle, X } from '@lucide/vue'
import { renderMarkdown } from '../../markdown'
import { ensureLoaded, runStatus, state } from '../../store'
import { swapWatched, watchView } from './store'

/** 侧面板「并排看」标签：只读看着另一个任务（features/watch/store.ts） */
const { t } = useI18n()
const list = ref<HTMLElement>()

/** 一次最多显示最近这么多条，前面的切过去再看（这里只是瞄一眼进度） */
const MAX = 40

const conv = computed(() => state.conversations.find((c) => c.id === watchView.id) ?? null)
const s = computed(() => (watchView.id ? state.byId[watchView.id] ?? null : null))
const status = computed(() => (watchView.id ? runStatus(watchView.id) : 'idle'))
const isCurrent = computed(() => !!watchView.id && watchView.id === state.currentId)

/** 能选的任务：当前这个除外；正在做 / 等确认的排前面，再按最近更新 */
const choices = computed(() => {
  const rank = (id: string) => ({ waiting: 0, running: 1, idle: 2 })[runStatus(id)]
  return state.conversations
    .filter((c) => c.id !== state.currentId && !c.deletedAt)
    .slice()
    .sort((a, b) => rank(a.id) - rank(b.id) || b.updatedAt.localeCompare(a.updatedAt))
    .slice(0, 50)
})

interface Row {
  kind: 'user' | 'assistant' | 'step'
  key: string
  text: string
  /** 步骤的状态（running / waiting / done / failed …） */
  state?: string
}

const rows = computed<Row[]>(() => {
  const v = s.value
  if (!v) return []
  const out: Row[] = []
  for (const m of v.messages) {
    if (m.role === 'user') out.push({ kind: 'user', key: m.id, text: m.content })
    else if (m.role === 'assistant') {
      if (m.content.trim()) out.push({ kind: 'assistant', key: m.id, text: m.content })
      for (const c of m.toolCalls ?? []) {
        const tool = v.tools[c.id]
        out.push({ kind: 'step', key: c.id, text: tool?.summary || c.name, state: tool?.state ?? 'done' })
      }
    }
  }
  // 这一轮还没写进消息的步骤（正在跑、等确认）
  const shown = new Set(out.map((x) => x.key))
  for (const tool of Object.values(v.tools)) {
    if (!shown.has(tool.callId) && (tool.state === 'running' || tool.state === 'waiting')) {
      out.push({ kind: 'step', key: tool.callId, text: tool.summary || tool.name, state: tool.state })
    }
  }
  return out
})
const hidden = computed(() => Math.max(0, rows.value.length - MAX))
const visible = computed(() => rows.value.slice(-MAX))
const draft = computed(() => s.value?.draft?.content ?? '')
const planDone = computed(() => s.value?.plan.filter((p) => p.status === 'completed').length ?? 0)

function pick(e: Event) {
  const id = (e.target as HTMLSelectElement).value
  watchView.id = id
  if (id) void ensureLoaded(id)
}

function retry() {
  if (watchView.id) void ensureLoaded(watchView.id)
}

// 新内容到了：本来就在底部才跟着滚（员工往上翻着看时不打断）
watch(
  () => [watchView.id, rows.value.length, draft.value.length],
  async ([id], [oldId]) => {
    const el = list.value
    const atBottom = !el || el.scrollHeight - el.scrollTop - el.clientHeight < 80
    await nextTick()
    if (list.value && (atBottom || id !== oldId)) list.value.scrollTop = list.value.scrollHeight
  },
)

function statusText(v: string) {
  return t(`ui.watch.status.${v}`)
}
</script>

<template>
  <section class="watch" :aria-label="t('ui.watch.title')">
    <header>
      <select class="pick" :value="isCurrent ? '' : watchView.id" :aria-label="t('ui.watch.pick')" @change="pick">
        <option value="">{{ t('ui.watch.pick') }}</option>
        <option v-for="c in choices" :key="c.id" :value="c.id">{{ c.title || t('ui.watch.untitled') }} · {{ statusText(runStatus(c.id)) }}</option>
      </select>
      <button
        v-if="conv && !isCurrent"
        type="button"
        class="swap"
        :title="t('ui.watch.swapHint')"
        @click="swapWatched"
      >
        <ArrowLeftRight :size="13" /> {{ t('ui.watch.swap') }}
      </button>
    </header>

    <p v-if="!conv" class="empty">{{ t('ui.watch.empty') }}</p>
    <p v-else-if="isCurrent" class="empty">{{ t('ui.watch.current') }}</p>
    <template v-else>
      <div class="meta">
        <span class="badge" :class="status">
          <LoaderCircle v-if="status === 'running'" :size="12" class="spin" />
          <CircleAlert v-else-if="status === 'waiting'" :size="12" />
          {{ statusText(status) }}
        </span>
        <span v-if="s?.plan.length" class="plan">{{ t('ui.watch.plan', { done: planDone, total: s.plan.length }) }}</span>
      </div>
      <button v-if="status === 'waiting'" type="button" class="need-you" @click="swapWatched">
        <CircleAlert :size="14" /> {{ t('ui.watch.waiting') }}
      </button>
      <div ref="list" class="list" aria-live="polite">
        <p v-if="s?.loadError" class="empty">
          {{ t('ui.watch.loadError') }} <button type="button" class="link" @click="retry">{{ t('ui.watch.retry') }}</button>
        </p>
        <p v-else-if="!s?.loaded && !rows.length" class="empty">{{ t('ui.watch.loading') }}</p>
        <p v-else-if="!rows.length && !draft" class="empty">{{ t('ui.watch.noMessages') }}</p>
        <p v-if="hidden" class="more">{{ t('ui.watch.more', { n: hidden }) }}</p>
        <template v-for="r in visible" :key="r.key">
          <div v-if="r.kind === 'user'" class="q">{{ r.text }}</div>
          <div v-else-if="r.kind === 'assistant'" class="a md" v-html="renderMarkdown(r.text)" />
          <div v-else class="step" :class="r.state">
            <LoaderCircle v-if="r.state === 'running'" :size="12" class="spin" />
            <CircleAlert v-else-if="r.state === 'waiting'" :size="12" />
            <X v-else-if="r.state === 'failed' || r.state === 'blocked' || r.state === 'rejected'" :size="12" />
            <Check v-else :size="12" />
            <span>{{ r.text }}</span>
          </div>
        </template>
        <div v-if="draft" class="a md" v-html="renderMarkdown(draft, { streaming: true })" />
      </div>
    </template>
  </section>
</template>

<style scoped>
.watch {
  display: flex;
  flex-direction: column;
  min-height: 0;
  font-size: var(--t-sm);
}
header {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 8px;
  border-bottom: 1px solid var(--line);
}
.pick {
  flex: 1;
  min-width: 0;
  height: 28px;
  padding: 0 6px;
  border: 1px solid var(--line);
  border-radius: var(--r-sm);
  background: var(--loom);
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
}
.swap {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 28px;
  padding: 0 10px;
  border-radius: var(--r-sm);
  background: var(--chip);
  color: var(--ink);
  white-space: nowrap;
}
.swap:hover {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.meta {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 12px 0;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--chip);
}
.badge.running {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.badge.waiting {
  background: var(--amber-wash, var(--chip));
  color: var(--amber, var(--ink));
}
.need-you {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 8px 12px 0;
  padding: 7px 10px;
  border: 1px solid var(--amber, var(--line-strong));
  border-radius: var(--r-sm);
  background: var(--amber-wash, var(--chip));
  color: var(--ink);
  text-align: left;
}
.list {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 10px 12px;
}
.empty,
.more {
  margin: 8px 12px;
  color: var(--ink-faint);
}
.list .empty,
.list .more {
  margin: 0 0 8px;
}
.link {
  color: var(--indigo);
  text-decoration: underline;
}
.q {
  width: fit-content;
  max-width: 85%;
  margin: 0 0 8px auto;
  padding: 6px 10px;
  border-radius: 10px;
  background: var(--chip);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
.a {
  margin-bottom: 8px;
  overflow-wrap: anywhere;
}
.a :deep(p) {
  margin: 0 0 6px;
}
.step {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 0 0 4px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.step span {
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.step.waiting {
  color: var(--amber, var(--ink));
}
.step.failed,
.step.blocked,
.step.rejected {
  color: var(--red);
}
.spin {
  animation: watch-spin 1s linear infinite;
}
@keyframes watch-spin {
  to {
    transform: rotate(360deg);
  }
}
</style>
