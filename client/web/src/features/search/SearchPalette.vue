<script setup lang="ts">
/**
 * 搜索面板（Ctrl+K，参照 Claude 桌面端的搜索弹窗）：
 * - 没输入时：最近的任务 + 常用操作；
 * - 输入后：任务（标题和内容都搜，内容命中带那段话）、项目、定时任务、操作；
 * - 上面一排类型切换（全部 / 任务 / 项目 / 定时任务），← → 切换，↑ ↓ 选，回车打开，Esc 关。
 * 任务的内容搜索在宿主本机会话库里做（search.conversations），其余在界面里就地过滤，不经过服务端。
 */
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch, type Component } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  CalendarClock,
  CornerDownLeft,
  FolderKanban,
  ImagePlus,
  AudioLines,
  Languages,
  MessageSquare,
  Plus,
  Puzzle,
  Search,
  Settings,
  Wrench,
  X,
} from '@lucide/vue'
import { bridge } from '../../bridge'
import { newConversation, openConversation, openSchedules, openSkills, state } from '../../store'
import { openProjects, projects, loadProjects, selectProject } from '../projects/store'
import type { Mode } from '../../types'
import { closeSearch } from './store'
import { meeting, openMeeting } from '../meeting/store'

const { t } = useI18n()

type Tab = 'all' | 'tasks' | 'projects' | 'schedules'
type Kind = 'task' | 'project' | 'schedule' | 'action'
interface Row {
  key: string
  kind: Kind
  icon: Component
  title: string
  sub?: string
  time?: string
  run: () => void
}

const query = ref('')
const tab = ref<Tab>('all')
const active = ref(0)
const input = ref<HTMLInputElement | null>(null)
const listEl = ref<HTMLElement | null>(null)
const hits = ref<Awaited<ReturnType<typeof bridge.searchConversations>>>([])
const loading = ref(false)

const modeIcon: Record<Mode, Component> = { agent: Wrench, chat: MessageSquare, translate: Languages }
const tabs: Tab[] = ['all', 'tasks', 'projects', 'schedules']

const needle = computed(() => query.value.trim().toLowerCase())

function ago(iso: string) {
  const m = Math.floor(Math.max(0, Date.now() - new Date(iso).getTime()) / 60000)
  if (m < 1) return t('ui.search.justNow')
  if (m < 60) return t('ui.search.minutes', { n: m })
  const h = Math.floor(m / 60)
  if (h < 24) return t('ui.search.hours', { n: h })
  return t('ui.search.days', { n: Math.floor(h / 24) })
}

const base = (p?: string | null) => (p ? p.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || p : '')

function go(fn: () => void) {
  closeSearch()
  fn()
}

// ---------- 数据 ----------
let timer = 0
let seq = 0
watch(needle, (q) => {
  clearTimeout(timer)
  active.value = 0
  if (!q) {
    hits.value = []
    loading.value = false
    return
  }
  loading.value = true
  timer = window.setTimeout(async () => {
    const mine = ++seq
    const list = await bridge.searchConversations(q).catch(() => [])
    if (mine !== seq) return
    hits.value = list
    loading.value = false
  }, 140)
})

const taskRows = computed<Row[]>(() => {
  const list = needle.value
    ? hits.value.map((h) => ({ id: h.id, title: h.title, mode: h.mode, updatedAt: h.updatedAt, workspace: h.workspace, snippet: h.snippet }))
    : state.conversations
        .filter((c) => !c.deletedAt)
        .slice()
        .sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))
        .slice(0, 8)
        .map((c) => ({ id: c.id, title: c.title, mode: c.mode, updatedAt: c.updatedAt, workspace: c.workspace, snippet: '' }))
  return list.map((c) => ({
    key: `t:${c.id}`,
    kind: 'task' as const,
    icon: modeIcon[c.mode] ?? Wrench,
    title: c.title || t('sidebar.untitled'),
    sub: c.snippet || base(c.workspace),
    time: ago(c.updatedAt),
    run: () => go(() => void openConversation(c.id)),
  }))
})

const projectRows = computed<Row[]>(() =>
  projects.list
    .filter((p) => !needle.value || [p.name, p.goal, p.path].some((x) => (x ?? '').toLowerCase().includes(needle.value)))
    .slice(0, needle.value ? 20 : 5)
    .map((p) => ({
      key: `p:${p.id}`,
      kind: 'project' as const,
      icon: FolderKanban,
      title: p.name,
      sub: p.goal || p.path,
      run: () =>
        go(() => {
          openProjects()
          selectProject(p.id)
        }),
    })),
)

const scheduleRows = computed<Row[]>(() =>
  state.schedules
    .filter((s) => !needle.value || [s.name, s.instructions].some((x) => x.toLowerCase().includes(needle.value)))
    .slice(0, needle.value ? 20 : 5)
    .map((s) => ({
      key: `s:${s.id}`,
      kind: 'schedule' as const,
      icon: CalendarClock,
      title: s.name,
      sub: s.instructions,
      run: () => go(openSchedules),
    })),
)

const actionRows = computed<Row[]>(() => {
  const all: Row[] = [
    { key: 'a:new', kind: 'action', icon: Plus, title: t('sidebar.newChat'), run: () => go(() => newConversation()) },
    {
      key: 'a:image',
      kind: 'action',
      icon: ImagePlus,
      title: t('ui.search.newImage'),
      run: () =>
        go(() => {
          newConversation('agent')
          // 首页的「生图」入口：进首页后在输入框开头加「生成图片：」
          void nextTick(() => window.dispatchEvent(new CustomEvent('flyknit:image-entry')))
        }),
    },
    ...(meeting.enabled ? [{ key: 'a:meeting', kind: 'action' as const, icon: AudioLines, title: t('ui.search.meeting'), run: () => go(openMeeting) }] : []),
    { key: 'a:skills', kind: 'action', icon: Puzzle, title: t('ui.search.openSkills'), run: () => go(openSkills) },
    { key: 'a:schedules', kind: 'action', icon: CalendarClock, title: t('ui.search.openSchedules'), run: () => go(openSchedules) },
    { key: 'a:settings', kind: 'action', icon: Settings, title: t('ui.search.openSettings'), run: () => go(() => (state.settingsOpen = true)) },
  ]
  return needle.value ? all.filter((a) => a.title.toLowerCase().includes(needle.value)) : all
})

/** 当前类型下要显示的分组（标题 + 行） */
const sections = computed(() => {
  const out: { id: string; label: string; rows: Row[] }[] = []
  const add = (id: string, label: string, rows: Row[]) => rows.length && out.push({ id, label, rows })
  if (tab.value === 'all' || tab.value === 'tasks') add('tasks', needle.value ? t('ui.search.tasks') : t('ui.search.recent'), taskRows.value)
  if (tab.value === 'all' || tab.value === 'projects') add('projects', t('ui.search.projects'), projectRows.value)
  if (tab.value === 'all' || tab.value === 'schedules') add('schedules', t('ui.search.schedules'), scheduleRows.value)
  if (tab.value === 'all') add('actions', t('ui.search.actions'), actionRows.value)
  return out
})
const flat = computed(() => sections.value.flatMap((s) => s.rows))

watch(tab, () => (active.value = 0))
watch(flat, (list) => {
  if (active.value >= list.length) active.value = Math.max(0, list.length - 1)
})

function scrollIntoView() {
  void nextTick(() => listEl.value?.querySelector<HTMLElement>('.row.on')?.scrollIntoView({ block: 'nearest' }))
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape') {
    e.preventDefault()
    e.stopPropagation()
    closeSearch()
  } else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault()
    const n = flat.value.length
    if (!n) return
    active.value = (active.value + (e.key === 'ArrowDown' ? 1 : -1) + n) % n
    scrollIntoView()
  } else if ((e.key === 'ArrowLeft' || e.key === 'ArrowRight') && (!query.value || e.altKey)) {
    // 输入框里有字时 ← → 留给光标移动；按住 Alt 也能切类型
    e.preventDefault()
    const i = tabs.indexOf(tab.value)
    tab.value = tabs[(i + (e.key === 'ArrowRight' ? 1 : -1) + tabs.length) % tabs.length]
  } else if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    flat.value[active.value]?.run()
  }
}

/** 标题里命中的字高亮：切成三段，模板里中间那段加 mark */
function parts(text: string): [string, string, string] {
  const q = needle.value
  const i = q ? text.toLowerCase().indexOf(q) : -1
  return i < 0 ? [text, '', ''] : [text.slice(0, i), text.slice(i, i + q.length), text.slice(i + q.length)]
}

onMounted(() => {
  void nextTick(() => input.value?.focus())
  if (!projects.list.length) void loadProjects()
})
onBeforeUnmount(() => clearTimeout(timer))
</script>

<template>
  <div class="scrim" @mousedown.self="closeSearch">
    <div class="palette" role="dialog" aria-modal="true" :aria-label="t('ui.search.title')" @keydown="onKey">
      <header>
        <Search :size="17" class="lead" />
        <input
          ref="input"
          v-model="query"
          :placeholder="t('ui.search.placeholder')"
          :aria-label="t('ui.search.title')"
          spellcheck="false"
          autocomplete="off"
        />
        <button type="button" class="close" :aria-label="t('ui.search.close')" @click="closeSearch"><X :size="16" /></button>
      </header>

      <nav class="tabs" role="tablist">
        <button v-for="k in tabs" :key="k" type="button" role="tab" :aria-selected="tab === k" :class="{ on: tab === k }" @click="(tab = k), input?.focus()">
          {{ t(`ui.search.tab.${k}`) }}
        </button>
      </nav>

      <div ref="listEl" class="list" role="listbox">
        <template v-for="sec in sections" :key="sec.id">
          <p class="sec">{{ sec.label }}</p>
          <button
            v-for="r in sec.rows"
            :key="r.key"
            type="button"
            role="option"
            class="row"
            :class="{ on: flat[active]?.key === r.key }"
            :aria-selected="flat[active]?.key === r.key"
            @mousemove="active = flat.indexOf(r)"
            @click="r.run()"
          >
            <component :is="r.icon" :size="16" class="ico" />
            <span class="text">
              <span class="title">{{ parts(r.title)[0] }}<mark>{{ parts(r.title)[1] }}</mark>{{ parts(r.title)[2] }}</span>
              <span v-if="r.sub" class="sub">{{ parts(r.sub)[0] }}<mark>{{ parts(r.sub)[1] }}</mark>{{ parts(r.sub)[2] }}</span>
            </span>
            <span v-if="r.time" class="time">{{ r.time }}</span>
            <CornerDownLeft :size="14" class="enter" />
          </button>
        </template>
        <p v-if="!flat.length" class="empty">{{ loading ? t('ui.search.searching') : t('ui.search.none') }}</p>
      </div>

      <footer>
        <span><kbd>Esc</kbd> {{ t('ui.search.hintClose') }}</span>
        <span><kbd>↑</kbd><kbd>↓</kbd> {{ t('ui.search.hintMove') }}</span>
        <span><kbd>←</kbd><kbd>→</kbd> {{ t('ui.search.hintTab') }}</span>
        <span class="spacer" />
        <span><kbd>↵</kbd> {{ t('ui.search.hintOpen') }}</span>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 80;
  display: flex;
  justify-content: center;
  align-items: flex-start;
  padding: 10vh 16px 16px;
  background: color-mix(in srgb, #000 35%, transparent);
  animation: fade 140ms ease-out;
}
.palette {
  width: min(640px, 100%);
  max-height: min(560px, 80vh);
  display: flex;
  flex-direction: column;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  overflow: hidden;
  animation: rise 180ms cubic-bezier(0.2, 0.9, 0.3, 1.1);
}
header {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 14px 14px 10px 18px;
}
.lead {
  flex: none;
  color: var(--ink-faint);
}
header input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: transparent;
  color: var(--ink);
  font-size: calc(15px * var(--font-scale));
}
header input:focus,
header input:focus-visible {
  outline: none;
  box-shadow: none;
  border: 0;
}
header input::placeholder {
  color: var(--ink-faint);
}
.close {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  color: var(--ink-faint);
}
.close:hover {
  background: var(--chip);
  color: var(--ink);
}
.tabs {
  display: flex;
  gap: 4px;
  padding: 0 14px 10px;
  border-bottom: 1px solid var(--line);
}
.tabs button {
  height: 28px;
  padding: 0 12px;
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  transition:
    background 120ms,
    color 120ms;
}
.tabs button:hover {
  color: var(--ink);
}
.tabs button.on {
  background: var(--chip);
  color: var(--ink);
  font-weight: 550;
}
.list {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 6px 8px 8px;
}
.sec {
  margin: 10px 10px 4px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.row {
  display: flex;
  align-items: center;
  gap: 11px;
  width: 100%;
  min-height: 38px;
  padding: 6px 10px;
  border-radius: 9px;
  text-align: left;
  color: var(--ink);
}
.row.on {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
}
.ico {
  flex: none;
  color: var(--ink-soft);
}
.text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.title,
.sub {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.title {
  font-size: calc(13.5px * var(--font-scale));
}
.sub {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
mark {
  background: transparent;
  color: var(--indigo);
  font-weight: 600;
}
.time {
  flex: none;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.enter {
  flex: none;
  color: var(--ink-faint);
  opacity: 0;
}
.row.on .enter {
  opacity: 1;
}
.empty {
  margin: 28px 0;
  text-align: center;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
footer {
  display: flex;
  align-items: center;
  gap: 14px;
  padding: 9px 16px;
  border-top: 1px solid var(--line);
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.spacer {
  flex: 1;
}
kbd {
  display: inline-grid;
  place-items: center;
  min-width: 18px;
  height: 18px;
  margin-right: 2px;
  padding: 0 4px;
  border: 1px solid var(--line-strong);
  border-radius: 5px;
  font-family: inherit;
  font-size: calc(10.5px * var(--font-scale));
  color: var(--ink-soft);
}
@keyframes fade {
  from {
    opacity: 0;
  }
}
@keyframes rise {
  from {
    opacity: 0;
    transform: translateY(-8px) scale(0.98);
  }
}
@media (prefers-reduced-motion: reduce) {
  .scrim,
  .palette {
    animation: none;
  }
}
</style>
