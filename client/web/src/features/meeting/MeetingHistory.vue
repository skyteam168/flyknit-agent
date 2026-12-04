<script setup lang="ts">
/**
 * 以前的录音纪要：录多了以后一长串，所以
 * - 搜索（标题、分组、手机名）；
 * - 两种看法：按时间（今天 / 昨天 / 近 7 天 / 本月 / 更早按月）或按分组（员工自己起的名字，未分组放最后），每段可以折叠，
 *   一段先显示 8 条，多的点「再显示」；看法和折叠记在本机；
 * - 每条的「更多」：重命名、移到分组、删除；「选择」进入多选，批量移到分组或删除。
 * 删除只删这台电脑上的录音、转写稿和附件（宿主 meeting.delete），纪要任务留在任务列表里。
 */
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  AudioLines,
  Check,
  ChevronDown,
  FileText,
  FolderInput,
  FolderOpen,
  History,
  MoreHorizontal,
  Pencil,
  Search,
  Smartphone,
  Sparkles,
  Tag,
  Trash2,
  X,
} from '@lucide/vue'
import { bridge } from '../../bridge'
import { deleteMeetings, groupMeetings, meeting, openMeetingSummary, readPref, renameMeeting, writePref } from './store'
import type { MeetingSummary } from './types'

const { t, locale } = useI18n()

const PAGE = 8

const q = ref('')
const view = ref<'time' | 'group'>(readPref('flyknit.meeting.historyView', 'time') === 'group' ? 'group' : 'time')
const collapsed = ref<Set<string>>(new Set(parseList(readPref('flyknit.meeting.historyCollapsed', '[]'))))
const shown = ref<Record<string, number>>({})
const selecting = ref(false)
const selected = ref<Set<string>>(new Set())
const menuFor = ref<string | null>(null)
const dialog = ref<null | { kind: 'rename' | 'group'; ids: string[]; value: string }>(null)
const dialogInput = ref<HTMLInputElement | null>(null)
const saving = ref(false)

function parseList(raw: string): string[] {
  try {
    const v = JSON.parse(raw)
    return Array.isArray(v) ? v.filter((x) => typeof x === 'string') : []
  } catch {
    return []
  }
}

watch(view, (v) => writePref('flyknit.meeting.historyView', v))

function clock(ms: number) {
  const s = Math.max(0, Math.floor(ms / 1000))
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  const pad = (n: number) => String(n).padStart(2, '0')
  return h ? `${h}:${pad(m)}:${pad(s % 60)}` : `${pad(m)}:${pad(s % 60)}`
}

function when(iso: string) {
  return new Date(iso).toLocaleString(String(locale.value), { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}

const filtered = computed(() => {
  const k = q.value.trim().toLowerCase()
  if (!k) return meeting.history
  return meeting.history.filter((m) =>
    [m.title, m.group ?? '', m.phone ?? '', when(m.startedAt)].some((x) => x.toLowerCase().includes(k)),
  )
})

/** 已有的分组名（移到分组时可以直接点） */
const groups = computed(() => [...new Set(meeting.history.map((m) => m.group ?? '').filter(Boolean))].sort((a, b) => a.localeCompare(b, String(locale.value))))

interface Section {
  key: string
  label: string
  items: MeetingSummary[]
}

function startOfDay(d: Date) {
  return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
}

/** 按时间分段：key 用固定的英文 / 年月（折叠状态记住它），label 是界面上的文字 */
function timeBucket(iso: string, today: number): { key: string; label: string } {
  const d = new Date(iso)
  const day = startOfDay(d)
  const DAY = 86_400_000
  if (day >= today) return { key: 't:today', label: t('ui.meeting.bucket.today') }
  if (day >= today - DAY) return { key: 't:yesterday', label: t('ui.meeting.bucket.yesterday') }
  if (day >= today - 6 * DAY) return { key: 't:week', label: t('ui.meeting.bucket.week') }
  const now = new Date(today)
  if (d.getFullYear() === now.getFullYear() && d.getMonth() === now.getMonth()) return { key: 't:month', label: t('ui.meeting.bucket.month') }
  const ym = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}`
  return { key: 't:' + ym, label: d.toLocaleDateString(String(locale.value), { year: 'numeric', month: 'long' }) }
}

const sections = computed<Section[]>(() => {
  const out = new Map<string, Section>()
  if (view.value === 'time') {
    const today = startOfDay(new Date())
    for (const m of filtered.value) {
      const b = timeBucket(m.startedAt, today)
      const s = out.get(b.key) ?? out.set(b.key, { key: b.key, label: b.label, items: [] }).get(b.key)!
      s.items.push(m)
    }
    return [...out.values()]
  }
  for (const m of filtered.value) {
    const g = m.group ?? ''
    const key = 'g:' + g
    const s = out.get(key) ?? out.set(key, { key, label: g || t('ui.meeting.ungrouped'), items: [] }).get(key)!
    s.items.push(m)
  }
  // 有名字的分组按最近一场排（历史本来就是新的在前），未分组放最后
  return [...out.values()].sort((a, b) => (a.key === 'g:' ? 1 : b.key === 'g:' ? -1 : 0))
})

function toggleSection(key: string) {
  const next = new Set(collapsed.value)
  if (next.has(key)) next.delete(key)
  else next.add(key)
  collapsed.value = next
  writePref('flyknit.meeting.historyCollapsed', JSON.stringify([...next].slice(-200)))
}

function visible(s: Section) {
  // 搜索时全部展开、全部显示：找到的不要藏起来
  if (q.value.trim()) return s.items
  return s.items.slice(0, shown.value[s.key] ?? PAGE)
}

function isOpen(s: Section) {
  return !!q.value.trim() || !collapsed.value.has(s.key)
}

function showMore(s: Section) {
  shown.value = { ...shown.value, [s.key]: (shown.value[s.key] ?? PAGE) + 20 }
}

// ---------- 选择 ----------
function startSelecting() {
  selecting.value = true
  selected.value = new Set()
  menuFor.value = null
}
function stopSelecting() {
  selecting.value = false
  selected.value = new Set()
}
function toggleSelected(id: string) {
  const next = new Set(selected.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  selected.value = next
}
const allSelected = computed(() => filtered.value.length > 0 && filtered.value.every((m) => selected.value.has(m.id)))
function toggleAll() {
  selected.value = allSelected.value ? new Set() : new Set(filtered.value.map((m) => m.id))
}
function sectionSelected(s: Section) {
  return s.items.every((m) => selected.value.has(m.id))
}
function toggleSectionSelected(s: Section) {
  const next = new Set(selected.value)
  const on = !sectionSelected(s)
  for (const m of s.items) {
    if (on) next.add(m.id)
    else next.delete(m.id)
  }
  selected.value = next
}

function onRow(m: MeetingSummary) {
  if (selecting.value) toggleSelected(m.id)
}

// ---------- 更多菜单 ----------
function toggleMenu(id: string) {
  menuFor.value = menuFor.value === id ? null : id
}
function closeMenu(e: MouseEvent) {
  if (!(e.target as HTMLElement | null)?.closest('.more-wrap')) menuFor.value = null
}
watch(menuFor, (id) => {
  if (id) document.addEventListener('mousedown', closeMenu)
  else document.removeEventListener('mousedown', closeMenu)
})
onBeforeUnmount(() => document.removeEventListener('mousedown', closeMenu))

// ---------- 重命名 / 移到分组 / 删除 ----------
async function openDialog(kind: 'rename' | 'group', ids: string[]) {
  menuFor.value = null
  if (!ids.length) return
  const first = meeting.history.find((m) => m.id === ids[0])
  const value = kind === 'rename' ? (first?.title ?? '') : ids.length === 1 ? (first?.group ?? '') : ''
  dialog.value = { kind, ids, value }
  await nextTick()
  dialogInput.value?.focus()
  dialogInput.value?.select()
}

async function submitDialog() {
  const d = dialog.value
  if (!d || saving.value) return
  const value = d.value.trim()
  if (d.kind === 'rename' && !value) return
  saving.value = true
  try {
    const ok = d.kind === 'rename' ? await renameMeeting(d.ids[0], value) : await groupMeetings(d.ids, value)
    if (ok) {
      dialog.value = null
      if (d.kind === 'group') stopSelecting()
    }
  } finally {
    saving.value = false
  }
}

async function remove(ids: string[]) {
  menuFor.value = null
  if (!ids.length) return
  const one = ids.length === 1 ? meeting.history.find((m) => m.id === ids[0]) : undefined
  const msg = one ? t('ui.meeting.deleteConfirm', { title: one.title || when(one.startedAt) }) : t('ui.meeting.deleteManyConfirm', { n: ids.length })
  if (!window.confirm(msg)) return
  if (await deleteMeetings(ids)) stopSelecting()
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape') dialog.value = null
}
</script>

<template>
  <section class="history">
    <header class="h-head">
      <h3><History :size="16" /> {{ t('ui.meeting.history') }}<span v-if="meeting.history.length" class="count">{{ meeting.history.length }}</span></h3>
      <template v-if="meeting.history.length">
        <label class="search">
          <Search :size="14" />
          <input v-model="q" type="search" :placeholder="t('ui.meeting.searchHistory')" :aria-label="t('ui.meeting.searchHistory')" />
          <button v-if="q" type="button" class="clear" :aria-label="t('ui.meeting.clearSearch')" @click="q = ''"><X :size="13" /></button>
        </label>
        <div class="seg" role="radiogroup">
          <button type="button" role="radio" :aria-checked="view === 'time'" :class="{ on: view === 'time' }" @click="view = 'time'">{{ t('ui.meeting.viewTime') }}</button>
          <button type="button" role="radio" :aria-checked="view === 'group'" :class="{ on: view === 'group' }" @click="view = 'group'">{{ t('ui.meeting.viewGroup') }}</button>
        </div>
        <button v-if="!selecting" type="button" class="h-btn" @click="startSelecting">{{ t('ui.meeting.select') }}</button>
        <button v-else type="button" class="h-btn" @click="stopSelecting">{{ t('ui.meeting.cancel') }}</button>
      </template>
    </header>

    <!-- 多选时的操作条 -->
    <Transition name="bar">
      <div v-if="selecting" class="sel-bar">
        <button type="button" class="tick" :class="{ on: allSelected }" role="checkbox" :aria-checked="allSelected" :aria-label="t('ui.meeting.selectAll')" @click="toggleAll">
          <Check v-if="allSelected" :size="12" :stroke-width="3" />
        </button>
        <span class="sel-n">{{ t('ui.meeting.selectedN', { n: selected.size }) }}</span>
        <span class="grow" />
        <button type="button" class="bar-btn" :disabled="!selected.size" @click="openDialog('group', [...selected])"><FolderInput :size="14" /> {{ t('ui.meeting.moveToGroup') }}</button>
        <button type="button" class="bar-btn danger" :disabled="!selected.size" @click="remove([...selected])"><Trash2 :size="14" /> {{ t('ui.meeting.delete') }}</button>
      </div>
    </Transition>

    <p v-if="!meeting.history.length" class="empty-line">{{ t('ui.meeting.historyEmpty') }}</p>
    <p v-else-if="!filtered.length" class="empty-line">{{ t('ui.meeting.noMatch') }}</p>

    <div v-for="s in sections" :key="s.key" class="sec">
      <div class="sec-head">
        <button v-if="selecting" type="button" class="tick" :class="{ on: sectionSelected(s) }" role="checkbox" :aria-checked="sectionSelected(s)" @click="toggleSectionSelected(s)">
          <Check v-if="sectionSelected(s)" :size="12" :stroke-width="3" />
        </button>
        <button type="button" class="sec-toggle" :aria-expanded="isOpen(s)" @click="toggleSection(s.key)">
          <ChevronDown :size="15" class="chev" :class="{ shut: !isOpen(s) }" />
          <Tag v-if="view === 'group' && s.key !== 'g:'" :size="13" class="sec-tag" />
          <span class="sec-label">{{ s.label }}</span>
          <span class="sec-n">{{ s.items.length }}</span>
        </button>
      </div>

      <template v-if="isOpen(s)">
        <article
          v-for="m in visible(s)"
          :key="m.id"
          class="row"
          :class="{ selecting, picked: selected.has(m.id), 'menu-open': menuFor === m.id }"
          @click="onRow(m)"
        >
          <button v-if="selecting" type="button" class="tick" :class="{ on: selected.has(m.id) }" role="checkbox" :aria-checked="selected.has(m.id)" @click.stop="toggleSelected(m.id)">
            <Check v-if="selected.has(m.id)" :size="12" :stroke-width="3" />
          </button>
          <span class="row-ico"><AudioLines :size="17" /></span>
          <span class="row-text">
            <strong>{{ m.title || when(m.startedAt) }}</strong>
            <small>
              <span v-if="m.phone != null" class="tag" :title="m.phone || ''"><Smartphone :size="12" /> {{ t('ui.meeting.fromPhone') }}</span>
              <span v-if="m.group && view === 'time'" class="tag"><Tag :size="11" /> {{ m.group }}</span>
              {{ when(m.startedAt) }} · {{ clock(m.durationMs) }} · {{ t('ui.meeting.chars', { n: m.chars }) }}
            </small>
          </span>
          <template v-if="!selecting">
            <button type="button" class="row-btn" @click="openMeetingSummary(m)">
              <Sparkles :size="14" /> {{ m.conversationId || m.summarized ? t('ui.meeting.openSummary') : t('ui.meeting.makeSummary') }}
            </button>
            <button v-if="m.transcriptPath" type="button" class="icon-btn" :title="t('ui.meeting.openTranscript')" @click="bridge.openPath(m.transcriptPath!).catch(() => {})">
              <FileText :size="16" />
            </button>
            <button v-if="m.audioPath" type="button" class="icon-btn" :title="t('ui.meeting.openAudio')" @click="bridge.openPath(m.audioPath!).catch(() => {})">
              <FolderOpen :size="16" />
            </button>
            <div class="more-wrap">
              <button type="button" class="icon-btn" :title="t('ui.meeting.more')" :aria-expanded="menuFor === m.id" @click="toggleMenu(m.id)">
                <MoreHorizontal :size="16" />
              </button>
              <Transition name="pop">
                <div v-if="menuFor === m.id" class="menu" role="menu">
                  <button type="button" role="menuitem" @click="openDialog('rename', [m.id])"><Pencil :size="14" /> {{ t('ui.meeting.rename') }}</button>
                  <button type="button" role="menuitem" @click="openDialog('group', [m.id])"><FolderInput :size="14" /> {{ t('ui.meeting.moveToGroup') }}</button>
                  <hr />
                  <button type="button" role="menuitem" class="danger" @click="remove([m.id])"><Trash2 :size="14" /> {{ t('ui.meeting.delete') }}</button>
                </div>
              </Transition>
            </div>
          </template>
        </article>
        <button v-if="visible(s).length < s.items.length" type="button" class="more-line" @click="showMore(s)">
          {{ t('ui.meeting.showMore', { n: s.items.length - visible(s).length }) }}
        </button>
      </template>
    </div>

    <!-- 重命名 / 移到分组 -->
    <Teleport to="body">
      <Transition name="fade">
        <div v-if="dialog" class="mh-mask" @mousedown.self="dialog = null" @keydown="onKey">
          <form class="mh-dialog" role="dialog" aria-modal="true" @submit.prevent="submitDialog">
            <h4>{{ dialog.kind === 'rename' ? t('ui.meeting.rename') : t('ui.meeting.moveToGroup') }}</h4>
            <p v-if="dialog.kind === 'group' && dialog.ids.length > 1" class="mh-sub">{{ t('ui.meeting.selectedN', { n: dialog.ids.length }) }}</p>
            <input
              ref="dialogInput"
              v-model="dialog.value"
              class="mh-input"
              :maxlength="dialog.kind === 'rename' ? 100 : 30"
              :placeholder="dialog.kind === 'rename' ? '' : t('ui.meeting.groupPlaceholder')"
            />
            <template v-if="dialog.kind === 'group'">
              <p class="mh-hint">{{ t('ui.meeting.groupHint') }}</p>
              <div v-if="groups.length" class="mh-chips">
                <button v-for="g in groups" :key="g" type="button" class="mh-chip" :class="{ on: dialog.value.trim() === g }" @click="dialog.value = g">
                  <Tag :size="12" /> {{ g }}
                </button>
              </div>
            </template>
            <footer>
              <button type="button" class="mh-btn" @click="dialog = null">{{ t('ui.meeting.cancel') }}</button>
              <button type="submit" class="mh-btn primary" :disabled="saving || (dialog.kind === 'rename' && !dialog.value.trim())">{{ t('ui.meeting.ok') }}</button>
            </footer>
          </form>
        </div>
      </Transition>
    </Teleport>
  </section>
</template>

<style scoped>
.history {
  margin-top: 26px;
}
.h-head {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px 10px;
  margin-bottom: 10px;
}
.h-head h3 {
  flex: 1;
  display: flex;
  align-items: center;
  gap: 7px;
  min-width: 160px;
  margin: 0;
  font-size: var(--t-md);
  font-weight: 650;
  color: var(--ink);
}
.h-head h3 svg {
  color: var(--ink-soft);
}
.count {
  padding: 0 7px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 600;
}
.search {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  width: 220px;
  height: 32px;
  padding: 0 8px 0 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--ink-faint);
}
.search:focus-within {
  border-color: var(--line-strong);
}
.search input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: none;
  color: var(--ink);
  font-size: var(--t-sm);
}
.search input::-webkit-search-cancel-button {
  display: none;
}
.clear {
  display: grid;
  place-items: center;
  width: 18px;
  height: 18px;
  border-radius: 50%;
  color: var(--ink-faint);
}
.clear:hover {
  background: var(--chip);
  color: var(--ink);
}
.seg {
  display: inline-flex;
  padding: 3px;
  border-radius: 999px;
  background: var(--chip);
}
.seg button {
  height: 26px;
  padding: 0 12px;
  border-radius: 999px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 600;
}
.seg button.on {
  background: var(--seg);
  color: var(--seg-ink);
  box-shadow: var(--seg-shadow);
}
.h-btn {
  height: 32px;
  padding: 0 14px;
  border: 1px solid var(--line);
  border-radius: 999px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 600;
}
.h-btn:hover {
  background: var(--chip);
  color: var(--ink);
}

/* 多选操作条 */
.sel-bar {
  position: sticky;
  top: 0;
  z-index: 3;
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 10px;
  padding: 8px 10px 8px 14px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
  box-shadow: var(--shadow-card);
}
.sel-n {
  font-size: var(--t-sm);
  font-weight: 600;
}
.grow {
  flex: 1;
}
.bar-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 30px;
  padding: 0 12px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink);
  font-size: var(--t-xs);
  font-weight: 600;
}
.bar-btn.danger {
  background: var(--red-wash);
  color: var(--red);
}
.bar-btn:disabled {
  opacity: 0.45;
  cursor: default;
}
.tick {
  display: grid;
  place-items: center;
  flex: none;
  width: 18px;
  height: 18px;
  border: 1.5px solid var(--line-strong);
  border-radius: 5px;
  color: var(--action-ink);
}
.tick.on {
  border-color: transparent;
  background: var(--action);
}

/* 分段 */
.sec + .sec {
  margin-top: 6px;
}
.sec-head {
  display: flex;
  align-items: center;
  gap: 8px;
  padding-left: 14px;
}
.sec-toggle {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 30px;
  padding: 0 8px 0 2px;
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 650;
}
.sec-toggle:hover {
  color: var(--ink);
}
.chev {
  transition: transform 160ms;
}
.chev.shut {
  transform: rotate(-90deg);
}
.sec-tag {
  color: var(--ink-faint);
}
.sec-n {
  color: var(--ink-faint);
  font-weight: 500;
}

.row {
  position: relative;
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 12px 14px;
  margin-bottom: 8px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  transition:
    border-color 150ms,
    box-shadow 150ms,
    background 150ms;
}
.row:hover,
.row.menu-open {
  border-color: var(--line-strong);
  box-shadow: var(--shadow-card);
}
.row.menu-open {
  z-index: 2;
}
.row.selecting {
  cursor: pointer;
}
.row.picked {
  border-color: var(--ink-faint);
  background: var(--cloth-sunk);
}
.row-ico {
  display: grid;
  place-items: center;
  flex: none;
  width: 38px;
  height: 38px;
  border-radius: 11px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
:root[data-theme='dark'] .row-ico {
  background: var(--chip);
  color: var(--ink-soft);
}
.row-text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.row-text strong {
  overflow: hidden;
  font-size: var(--t-sm);
  font-weight: 600;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.row-text small {
  overflow: hidden;
  font-size: var(--t-xs);
  color: var(--ink-faint);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tag {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  margin-right: 6px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink-soft);
  font-weight: 600;
  vertical-align: 1px;
}
.row-btn {
  display: inline-flex;
  flex: none;
  align-items: center;
  gap: 5px;
  height: 30px;
  padding: 0 12px;
  border-radius: 999px;
  background: color-mix(in srgb, var(--indigo) 10%, transparent);
  color: var(--indigo);
  font-size: var(--t-xs);
  font-weight: 600;
}
.row-btn:hover {
  background: color-mix(in srgb, var(--indigo) 18%, transparent);
}
:root[data-theme='dark'] .row-btn {
  background: var(--chip);
  color: var(--ink);
}
:root[data-theme='dark'] .row-btn:hover {
  background: var(--line-strong);
}
.icon-btn {
  display: grid;
  place-items: center;
  flex: none;
  width: 30px;
  height: 30px;
  border-radius: 8px;
  color: var(--ink-soft);
}
.icon-btn:hover {
  background: var(--chip);
  color: var(--ink);
}
.more-wrap {
  position: relative;
}
.menu {
  position: absolute;
  top: calc(100% + 4px);
  right: 0;
  z-index: 5;
  min-width: 150px;
  padding: 5px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.menu button {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 7px 10px;
  border-radius: 8px;
  color: var(--ink);
  font-size: var(--t-sm);
  text-align: left;
}
.menu button:hover {
  background: var(--chip);
}
.menu button.danger {
  color: var(--red);
}
.menu button.danger:hover {
  background: var(--red-wash);
}
.menu hr {
  margin: 4px 6px;
  border: 0;
  border-top: 1px solid var(--line);
}
.more-line {
  display: block;
  width: 100%;
  margin-bottom: 8px;
  padding: 8px;
  border: 1px dashed var(--line-strong);
  border-radius: 12px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 600;
}
.more-line:hover {
  background: var(--chip);
  color: var(--ink);
}
.empty-line {
  margin: 6px 2px;
  font-size: var(--t-sm);
  color: var(--ink-faint);
}

/* 重命名 / 移到分组 */
.mh-mask {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  padding: 16px;
  background: rgb(0 0 0 / 0.35);
}
.mh-dialog {
  width: min(400px, 100%);
  padding: 20px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  color: var(--ink);
}
.mh-dialog h4 {
  margin: 0 0 12px;
  font-size: var(--t-lg);
  font-weight: 650;
}
.mh-sub {
  margin: -6px 0 10px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.mh-input {
  width: 100%;
  height: 38px;
  padding: 0 12px;
  border: 1px solid var(--line-strong);
  border-radius: 10px;
  outline: 0;
  background: var(--loom);
  font-size: var(--t-sm);
}
.mh-input:focus {
  border-color: var(--indigo);
}
.mh-hint {
  margin: 6px 2px 0;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.mh-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  margin-top: 12px;
}
.mh-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 28px;
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.mh-chip:hover {
  background: var(--chip);
  color: var(--ink);
}
.mh-chip.on {
  border-color: transparent;
  background: var(--action);
  color: var(--action-ink);
}
.mh-dialog footer {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 18px;
}
.mh-btn {
  height: 34px;
  padding: 0 16px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 600;
}
.mh-btn.primary {
  background: var(--action);
  color: var(--action-ink);
}
.mh-btn:disabled {
  opacity: 0.45;
  cursor: default;
}

.pop-enter-active,
.pop-leave-active,
.bar-enter-active,
.bar-leave-active,
.fade-enter-active,
.fade-leave-active {
  transition:
    opacity 140ms,
    transform 160ms;
}
.pop-enter-from,
.pop-leave-to {
  opacity: 0;
  transform: translateY(-4px);
}
.bar-enter-from,
.bar-leave-to {
  opacity: 0;
  transform: translateY(-6px);
}
.fade-enter-from,
.fade-leave-to {
  opacity: 0;
}
@media (max-width: 640px) {
  .search {
    width: 100%;
    order: 5;
  }
}
</style>
