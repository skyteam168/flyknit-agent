<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { BookOpenCheck, Brain, CalendarCheck, FolderOpen, Heart, History, Info, Lightbulb, Loader2, Pin, PinOff, Plus, RotateCcw, Sparkles, ThumbsDown, ThumbsUp, Trash2, Wand2, X } from '@lucide/vue'
import { bridge } from '../bridge'
import { errorText, fail, openPath, setLearning, state, toast } from '../store'
import BrandLoader from './BrandLoader.vue'
import type { MemoryKind, MemoryMetrics, MemoryOverview } from '../types'

const { t, locale } = useI18n()
type Tab = 'preference' | 'fact' | 'experience' | 'episodes' | 'skills'
const tab = ref<Tab>('preference')
const data = ref<MemoryOverview | null>(null)
const metrics = ref<MemoryMetrics | null>(null)
const draft = ref('')
const openEpisode = ref<string | null>(null)
const openHistory = ref<string | null>(null)
const tidying = ref(false)
const loading = ref(false)
/** 第一次就没加载出来的原因（显示重试，不要误显示成「还没有记忆」） */
const loadError = ref('')

const tabs: { key: Tab; icon: unknown }[] = [
  { key: 'preference', icon: Heart },
  { key: 'fact', icon: Info },
  { key: 'experience', icon: Lightbulb },
  { key: 'episodes', icon: History },
  { key: 'skills', icon: Sparkles },
]

async function load() {
  loading.value = true
  try {
    data.value = await bridge.memoryOverview()
    loadError.value = ''
  } catch (e) {
    // 已经有内容时保留旧的，只提示一下
    if (data.value) fail(e)
    else loadError.value = errorText(e)
  } finally {
    loading.value = false
  }
  // 指标拿不到不影响使用
  metrics.value = await bridge.memoryMetrics().catch(() => null)
}

const pct = (x: number) => `${Math.round(x * 100)}%`
/** 12345 → 1.2万 / 12.3k，按界面语言 */
const compact = (x: number) => new Intl.NumberFormat(locale.value, { notation: 'compact', maximumFractionDigits: 1 }).format(x)
// 用了记忆 / 没用的两组都有任务时才比（只有一组没法比）
const effect = computed(() => {
  const e = metrics.value?.memoryEffect
  if (!e || !e.with.runs || !e.without.runs) return null
  return {
    days: metrics.value!.days,
    with: pct(e.with.completionRate), withRuns: e.with.runs, withDown: pct(e.with.dislikeRate), withSteps: e.with.avgSteps, withTokens: compact(e.with.avgTokens),
    without: pct(e.without.completionRate), withoutRuns: e.without.runs, withoutDown: pct(e.without.dislikeRate), withoutSteps: e.without.avgSteps, withoutTokens: compact(e.without.avgTokens),
  }
})

async function reviveSkill(name: string) {
  const k = data.value?.skills.find((s) => s.name === name)
  if (!k) return
  const ok = await bridge.setLearnedSkillStatus(name, 'active').catch((e) => (fail(e), false))
  if (ok) {
    k.status = 'active'
    k.uses = k.successes = k.failures = 0
    toast(t('ui.memory.skillRevived'))
  }
}
onMounted(load)

const items = computed(() => {
  const all = data.value?.items ?? []
  const list = tab.value === 'experience' ? all.filter((i) => i.kind === 'success' || i.kind === 'lesson') : all.filter((i) => i.kind === tab.value)
  // 置顶的排在前面
  return [...list.filter((i) => i.pinned), ...list.filter((i) => !i.pinned)]
})

async function renew(id: string) {
  const item = data.value?.items.find((i) => i.id === id)
  if (!item) return
  const ok = await bridge.renewMemory(id).catch((e) => (fail(e), false))
  if (ok) {
    toast(t('ui.memory.renewed'))
    await load()
  }
}

async function togglePin(id: string) {
  const item = data.value?.items.find((i) => i.id === id)
  if (!item) return
  const next = !item.pinned
  item.pinned = next
  const ok = await bridge.pinMemory(id, next).catch((e) => (fail(e), false))
  if (!ok) item.pinned = !next
  else toast(next ? t('ui.memory.pinned') : t('ui.memory.unpinned'))
}

function count(k: Tab) {
  const d = data.value
  if (!d) return 0
  if (k === 'episodes') return d.episodes.length
  if (k === 'skills') return d.skills.length
  if (k === 'experience') return d.items.filter((i) => i.kind === 'success' || i.kind === 'lesson').length
  return d.items.filter((i) => i.kind === k).length
}

// 删除先从界面上拿掉，宿主删失败了再放回原处
async function removeItem(id: string) {
  const d = data.value
  if (!d) return
  const before = d.items
  d.items = before.filter((i) => i.id !== id)
  try {
    await bridge.deleteMemory(id)
  } catch (e) {
    d.items = before
    fail(e)
  }
}

async function removeEpisode(id: string) {
  const d = data.value
  if (!d) return
  const before = d.episodes
  d.episodes = before.filter((e) => e.id !== id)
  try {
    await bridge.deleteEpisode(id)
  } catch (e) {
    d.episodes = before
    fail(e)
  }
}

async function removeSkill(name: string) {
  const d = data.value
  if (!d) return
  const before = d.skills
  d.skills = before.filter((s) => s.name !== name)
  try {
    await bridge.deleteLearnedSkill(name)
  } catch (e) {
    d.skills = before
    fail(e)
  }
}

async function add() {
  const text = draft.value.trim()
  if (!text || (tab.value !== 'preference' && tab.value !== 'fact')) return
  let res
  try {
    res = await bridge.addMemory(tab.value as MemoryKind, text)
  } catch (e) {
    // 没加上就把输入的内容留着，改一改还能再加
    fail(e)
    return
  }
  if (res.outcome !== 'rejected' && draft.value.trim() === text) draft.value = ''
  if (res.outcome === 'reinforced') toast(t('ui.memory.duplicate'))
  else if (res.outcome === 'rejected') toast(t('ui.memory.rejected', { reason: res.reason ?? '' }))
  await load()
}

async function tidy() {
  if (tidying.value) return
  tidying.value = true
  try {
    const r = await bridge.consolidateMemory()
    if (r.errors.length && !r.groups) toast(r.errors[0])
    else toast(r.groups ? t('ui.memory.tidyDone', { groups: r.groups, merged: r.merged }) : t('ui.memory.tidyNone'))
    await load()
  } catch (e) {
    fail(e)
  } finally {
    tidying.value = false
  }
}

async function toggleLearning() {
  const next = !(state.app?.learning ?? true)
  await setLearning(next)
  if (data.value) data.value.learning = next
}

const fmtDate = (iso: string) => new Date(iso).toLocaleDateString()
const close = () => (state.memoryOpen = false)
</script>

<template>
  <div class="scrim" @mousedown.self="close" @keydown.esc="close">
    <div class="dialog" role="dialog" aria-modal="true" :aria-label="t('ui.memory.title')">
      <header>
        <div class="badge"><Brain :size="20" /></div>
        <div class="head-text">
          <h2>{{ t('ui.memory.title') }}</h2>
          <p>{{ t('ui.memory.subtitle') }}</p>
        </div>
        <button type="button" class="icon-btn" :aria-label="t('settings.close')" @click="close"><X :size="18" /></button>
      </header>

      <div class="learning">
        <div>
          <strong>{{ t('ui.memory.learning') }}</strong>
          <small>{{ t('ui.memory.learningHint') }}</small>
        </div>
        <button
          type="button"
          class="switch"
          role="switch"
          :aria-checked="state.app?.learning ?? true"
          :class="{ on: state.app?.learning ?? true }"
          @click="toggleLearning"
        >
          <i />
        </button>
      </div>

      <!-- 记忆指标：注入量、利用率、新鲜度 -->
      <dl v-if="metrics && metrics.active" class="metrics">
        <div :data-tip="t('ui.memory.metrics.injectHint', { days: metrics.days, answers: metrics.answers, max: metrics.maxTokens }) + ' ' + t(metrics.semantic ? 'ui.memory.metrics.semanticOn' : 'ui.memory.metrics.semanticOff')">
          <dt>{{ t('ui.memory.metrics.inject') }}</dt>
          <dd>{{ t('ui.memory.metrics.injectValue', { items: metrics.avgItems, tokens: metrics.avgTokens }) }}</dd>
        </div>
        <div :data-tip="t('ui.memory.metrics.usageHint', { days: metrics.days, never: metrics.neverUsed, liked: metrics.liked, disliked: metrics.disliked })">
          <dt>{{ t('ui.memory.metrics.usage') }}</dt>
          <dd>{{ pct(metrics.usedShare) }}<small>{{ metrics.usedRecently }}/{{ metrics.active }}</small></dd>
        </div>
        <div :data-tip="t('ui.memory.metrics.freshHint', { fresh90: metrics.fresh90, median: metrics.medianAgeDays })">
          <dt>{{ t('ui.memory.metrics.fresh') }}</dt>
          <dd>{{ metrics.fresh30 }}/{{ metrics.active }}<small>{{ metrics.expired ? t('ui.memory.metrics.expired', { n: metrics.expired }) : t('ui.memory.metrics.stale', { n: metrics.stale }) }}</small></dd>
        </div>
        <div v-if="metrics.runs?.total" :data-tip="t('ui.memory.metrics.runsHint', { ...metrics.runs, days: metrics.days })">
          <dt>{{ t('ui.memory.metrics.runs') }}</dt>
          <dd>{{ pct(metrics.runs.completionRate) }}<small>{{ t('ui.memory.metrics.runsValue', { n: metrics.runs.total, steps: metrics.runs.avgSteps }) }}</small></dd>
        </div>
        <div v-if="metrics.runs?.avgTokens" :data-tip="t('ui.memory.metrics.tokensHint', { days: metrics.days, max: (metrics.runs.maxTokens ?? 0).toLocaleString(), budget: metrics.runs.budgetStops ?? 0, byTokens: metrics.runs.budgetTokenStops ?? 0, stalled: metrics.runs.budgetStalledStops ?? 0, stuck: metrics.runs.stuckStops ?? 0, nudged: metrics.runs.guardNudgeRuns ?? 0, paused: metrics.runs.paused, disliked: metrics.runs.disliked })">
          <dt>{{ t('ui.memory.metrics.tokens') }}</dt>
          <dd>{{ compact(metrics.runs.avgTokens) }}<small>{{ t('ui.memory.metrics.tokensValue', { paused: metrics.runs.paused, n: metrics.runs.total }) }}</small></dd>
        </div>
        <div :data-tip="t('ui.memory.metrics.reuseHint', { recent: metrics.episodesRecent, active: metrics.skillsActive, candidate: metrics.skillsCandidate, retired: metrics.skillsRetired })">
          <dt>{{ t('ui.memory.metrics.reuse') }}</dt>
          <dd>{{ metrics.episodesReused }}/{{ metrics.episodes }}</dd>
        </div>
        <div v-if="effect" :data-tip="t('ui.memory.metrics.effectHint', effect)">
          <dt>{{ t('ui.memory.metrics.effect') }}</dt>
          <dd>{{ t('ui.memory.metrics.effectValue', { with: effect.with, without: effect.without }) }}</dd>
        </div>
      </dl>

      <nav class="tabs" role="tablist">
        <button
          v-for="x in tabs"
          :key="x.key"
          type="button"
          role="tab"
          :aria-selected="tab === x.key"
          :class="{ on: tab === x.key }"
          @click="tab = x.key"
        >
          <component :is="x.icon" :size="15" />
          <span>{{ t(`ui.memory.tabs.${x.key}`) }}</span>
          <em>{{ count(x.key) }}</em>
        </button>
      </nav>

      <p class="tab-hint">{{ t(`ui.memory.hints.${tab}`) }}</p>

      <div class="body">
        <BrandLoader v-if="!data && !loadError" class="loader" :text="t('ui.common.loading').replace(/[.…]+$/, '')" />
        <div v-else-if="!data" class="load-failed">
          <p>{{ t('ui.common.loadFailed', { msg: loadError }) }}</p>
          <button type="button" class="btn" :disabled="loading" @click="load">{{ t('ui.common.retry') }}</button>
        </div>
        <!-- 偏好、信息、经验教训 -->
        <template v-else-if="tab === 'preference' || tab === 'fact' || tab === 'experience'">
          <form v-if="tab !== 'experience'" class="add" @submit.prevent="add">
            <input v-model="draft" :placeholder="t(`ui.memory.addPlaceholder.${tab}`)" maxlength="300" />
            <button type="submit" class="btn primary" :disabled="!draft.trim()"><Plus :size="15" /> {{ t('ui.memory.add') }}</button>
          </form>
          <p v-if="items.length === 0" class="empty">{{ t('ui.memory.empty') }}</p>
          <ul v-else class="list">
            <li v-for="i in items" :key="i.id" class="item">
              <div class="row">
                <span v-if="tab === 'experience'" class="kind" :class="i.kind">{{ t(`ui.memory.kinds.${i.kind}`) }}</span>
                <span class="text" :title="i.evidence ? t('ui.memory.evidence', { text: i.evidence }) : undefined">{{ i.text }}</span>
                <span v-if="i.pinned" class="pin-badge" :title="t('ui.memory.pinnedHint')"><Pin :size="11" />{{ t('ui.memory.pinBadge') }}</span>
                <span v-if="i.slotLabel" class="slot" :title="t('ui.memory.slotHint')">{{ i.slotLabel }}</span>
                <span v-if="i.expired" class="expired" :title="t('ui.memory.expiredHint', { date: i.validUntil ?? '' })">{{ t('ui.memory.expired') }}</span>
                <span v-else-if="i.validUntil" class="guess" :title="t('ui.memory.validHint')">{{ t('ui.memory.validUntil', { date: i.validUntil }) }}</span>
                <span v-if="i.origin === 'inferred'" class="guess" :title="t('ui.memory.inferredHint')">{{ t('ui.memory.inferred') }}</span>
                <span v-if="(i.proofCount ?? 1) > 1" class="proof" :title="t('ui.memory.proofHint')">{{ t('ui.memory.proof', { n: i.proofCount }) }}</span>
                <button
                  v-if="i.history?.length"
                  type="button"
                  class="mini keep"
                  :title="t('ui.memory.history')"
                  :aria-expanded="openHistory === i.id"
                  @click="openHistory = openHistory === i.id ? null : i.id"
                >
                  <History :size="14" />
                </button>
                <span v-if="i.lastSeen || i.date" class="date">{{ i.lastSeen || i.date }}</span>
                <button v-if="i.expired" type="button" class="mini keep" :title="t('ui.memory.renew')" @click="renew(i.id)"><CalendarCheck :size="14" /></button>
                <button type="button" class="mini" :class="{ keep: i.pinned }" :title="i.pinned ? t('ui.memory.unpin') : t('ui.memory.pin')" @click="togglePin(i.id)">
                  <component :is="i.pinned ? PinOff : Pin" :size="14" />
                </button>
                <button type="button" class="mini" :title="t('ui.memory.deleteForever')" @click="removeItem(i.id)"><Trash2 :size="14" /></button>
              </div>
              <ul v-if="openHistory === i.id" class="history">
                <li v-for="h in i.history" :key="h">{{ h }}</li>
              </ul>
            </li>
          </ul>
        </template>

        <!-- 历史任务 -->
        <template v-else-if="tab === 'episodes'">
          <p v-if="!data?.episodes.length" class="empty">{{ t('ui.memory.empty') }}</p>
          <ul v-else class="list episodes">
            <li v-for="e in data.episodes" :key="e.id" :class="{ open: openEpisode === e.id }">
              <button type="button" class="ep-head" @click="openEpisode = openEpisode === e.id ? null : e.id">
                <span class="outcome" :class="e.outcome">{{ t(`ui.memory.outcome.${e.outcome}`) }}</span>
                <span class="text">{{ e.title }}</span>
                <ThumbsUp v-if="e.feedback > 0" :size="13" class="fb up" />
                <ThumbsDown v-if="e.feedback < 0" :size="13" class="fb down" />
                <span v-if="e.uses" class="uses">{{ t('ui.memory.uses', { n: e.uses }) }}</span>
                <span class="date">{{ fmtDate(e.createdAt) }}</span>
              </button>
              <div v-if="openEpisode === e.id" class="ep-body">
                <p v-if="e.task"><b>{{ t('ui.memory.task') }}</b>{{ e.task }}</p>
                <p v-if="e.summary"><b>{{ t('ui.memory.summary') }}</b>{{ e.summary }}</p>
                <div v-if="e.procedure"><b>{{ t('ui.memory.procedure') }}</b><pre>{{ e.procedure }}</pre></div>
                <p v-for="l in e.lessons" :key="l"><b>{{ t('ui.memory.kinds.lesson') }}</b>{{ l }}</p>
                <button type="button" class="btn" @click="removeEpisode(e.id)"><Trash2 :size="14" /> {{ t('ui.memory.delete') }}</button>
              </div>
            </li>
          </ul>
        </template>

        <!-- 学到的技能 -->
        <template v-else>
          <p v-if="!data?.skills.length" class="empty">{{ t('ui.memory.noSkills') }}</p>
          <ul v-else class="list">
            <li v-for="k in data.skills" :key="k.name" :class="{ retired: k.status === 'retired' }">
              <BookOpenCheck :size="16" class="skill-ico" />
              <span class="text">
                <b>{{ k.name }}</b><small>{{ k.description }}</small>
                <small class="skill-stats">v{{ k.version }} · {{ t('ui.memory.skillStats', { uses: k.uses, ok: k.successes, bad: k.failures }) }}<template v-if="k.lastUsed"> · {{ t('ui.memory.skillLastUsed', { date: new Date(k.lastUsed).toLocaleDateString() }) }}</template></small>
              </span>
              <span class="status" :class="k.status" :title="t(`ui.memory.skillStatusHint.${k.status}`)">{{ t(`ui.memory.skillStatus.${k.status}`) }}</span>
              <button v-if="k.status === 'retired'" type="button" class="mini keep" :title="t('ui.memory.skillRevive')" @click="reviveSkill(k.name)"><RotateCcw :size="14" /></button>
              <button type="button" class="mini" :title="t('ui.workspace.open')" @click="openPath(k.path)"><FolderOpen :size="14" /></button>
              <button type="button" class="mini" :title="t('ui.memory.delete')" @click="removeSkill(k.name)"><Trash2 :size="14" /></button>
            </li>
          </ul>
        </template>
      </div>

      <footer>
        <button type="button" class="btn" @click="bridge.openMemoryFolder().catch(fail)"><FolderOpen :size="15" /> {{ t('settings.openMemory') }}</button>
        <button type="button" class="btn" :disabled="tidying" :title="t('ui.memory.tidyHint')" @click="tidy">
          <Loader2 v-if="tidying" :size="15" class="spin" /><Wand2 v-else :size="15" />
          {{ tidying ? t('ui.memory.tidying') : t('ui.memory.tidy') }}
        </button>
        <span class="spacer" />
        <button type="button" class="btn primary" @click="close">{{ t('settings.close') }}</button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  padding: 16px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
}
.dialog {
  display: flex;
  flex-direction: column;
  width: min(720px, 100%);
  height: min(640px, calc(100vh - 32px));
  padding: 22px 24px 18px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  animation: pop 160ms ease-out;
}
header {
  display: flex;
  align-items: center;
  gap: 12px;
}
.badge {
  display: grid;
  place-items: center;
  flex: none;
  width: 40px;
  height: 40px;
  border-radius: 12px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.head-text {
  flex: 1;
  min-width: 0;
}
h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 600;
}
.head-text p {
  margin: 2px 0 0;
  font-size: var(--t-sm);
  color: var(--ink-faint);
}
.learning {
  display: flex;
  align-items: center;
  gap: 12px;
  margin: 16px 0 12px;
  padding: 10px 14px;
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
}
.learning div {
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.learning strong {
  font-size: var(--t-sm);
  font-weight: 600;
}
.learning small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.switch {
  position: relative;
  flex: none;
  width: 40px;
  height: 22px;
  border-radius: 11px;
  background: var(--line-strong);
  transition: background 140ms;
}
.switch i {
  position: absolute;
  top: 3px;
  left: 3px;
  width: 16px;
  height: 16px;
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.2);
  transition: transform 140ms;
}
.switch.on {
  background: var(--indigo);
}
.switch.on i {
  transform: translateX(18px);
}
.tabs {
  display: flex;
  gap: 2px;
  border-bottom: 1px solid var(--line);
  overflow-x: auto;
}
.tabs button {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 38px;
  padding: 0 12px;
  border-bottom: 2px solid transparent;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  white-space: nowrap;
}
.tabs button.on {
  border-bottom-color: var(--indigo);
  color: var(--ink);
  font-weight: 500;
}
.tabs em {
  padding: 0 6px;
  border-radius: 8px;
  background: var(--chip);
  color: var(--ink-faint);
  font-style: normal;
  font-size: calc(11px * var(--font-scale));
}
.tab-hint {
  margin: 10px 2px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
}
.add {
  display: flex;
  gap: 8px;
  margin-bottom: 10px;
}
.add input {
  flex: 1;
  min-width: 0;
  height: 36px;
  padding: 0 12px;
  border: 1px solid var(--line-strong);
  border-radius: var(--r-sm);
  background: var(--cloth);
  outline: 0;
}
.add input:focus {
  border-color: var(--indigo);
}
.empty {
  margin: 28px 0;
  text-align: center;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.list {
  margin: 0;
  padding: 0;
  list-style: none;
}
.list > li {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 9px 8px;
  border-bottom: 1px solid var(--line);
}
.list > li:hover {
  background: var(--cloth-sunk);
}
.list > li.item {
  display: block;
}
.item .row {
  display: flex;
  align-items: center;
  gap: 10px;
}
.proof {
  flex: none;
  padding: 1px 7px;
  border-radius: 9px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.mini.keep {
  opacity: 1;
}
.pin-badge,
.guess {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  flex: none;
  padding: 1px 7px;
  border-radius: 9px;
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.metrics {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(118px, 1fr));
  gap: 8px;
  margin: 0 0 12px;
}
.metrics div {
  position: relative;
  min-width: 0;
  padding: 8px 10px;
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
  cursor: default;
}
/* 自定义 tooltip：限制最大宽度，自动换行，向下显示 */
.metrics div[data-tip]::after {
  content: attr(data-tip);
  position: absolute;
  left: 0;
  top: calc(100% + 4px);
  z-index: 100;
  width: max-content;
  max-width: 280px;
  padding: 8px 12px;
  border-radius: var(--r-sm);
  background: var(--ink);
  color: var(--loom);
  font-size: calc(12px * var(--font-scale));
  line-height: 1.5;
  white-space: normal;
  word-wrap: break-word;
  text-align: left;
  box-shadow: var(--shadow-pop);
  opacity: 0;
  pointer-events: none;
  transition: opacity 0.15s;
}
.metrics div[data-tip]:hover::after {
  opacity: 1;
}
.metrics dt {
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
}
.metrics dd {
  margin: 2px 0 0;
  overflow: hidden;
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 600;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.metrics dd small {
  margin-left: 6px;
  color: var(--ink-faint);
  font-weight: 400;
}
.status {
  flex: none;
  padding: 1px 7px;
  border-radius: 9px;
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.status.active {
  background: var(--thread-wash);
  color: var(--thread);
}
.status.candidate {
  background: var(--amber-wash);
  color: var(--amber);
}
.status.retired {
  background: var(--chip);
  color: var(--ink-faint);
}
li.retired .text b {
  color: var(--ink-faint);
  text-decoration: line-through;
}
.skill-stats {
  color: var(--ink-faint);
}
.slot,
.expired {
  flex: none;
  padding: 1px 7px;
  border-radius: 9px;
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.slot {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.expired {
  background: var(--red-wash);
  color: var(--red);
}
.pin-badge {
  background: var(--amber-wash);
  color: var(--amber);
}
.guess {
  background: var(--chip);
  color: var(--ink-faint);
}
.mini.keep:hover {
  color: var(--indigo);
}
.history {
  margin: 6px 0 2px;
  padding: 6px 10px 6px 22px;
  border-left: 2px solid var(--line-strong);
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-decoration: line-through;
  text-decoration-color: color-mix(in srgb, var(--ink-faint) 50%, transparent);
}
.history li {
  margin: 2px 0;
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
.text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
  font-size: var(--t-sm);
  line-height: 1.5;
}
.text small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.date,
.uses {
  flex: none;
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
  font-variant-numeric: tabular-nums;
}
.kind,
.outcome {
  flex: none;
  padding: 1px 7px;
  border-radius: 9px;
  font-size: calc(11px * var(--font-scale));
}
.kind.success,
.outcome.success {
  background: var(--thread-wash);
  color: var(--thread);
}
.kind.lesson,
.outcome.failure {
  background: var(--red-wash);
  color: var(--red);
}
.outcome.partial {
  background: var(--amber-wash);
  color: var(--amber);
}
.fb.up {
  color: var(--indigo);
}
.fb.down {
  color: var(--red);
}
.mini {
  display: grid;
  place-items: center;
  flex: none;
  width: 26px;
  height: 26px;
  border-radius: 6px;
  color: var(--ink-faint);
  opacity: 0;
}
li:hover .mini,
.mini:focus-visible {
  opacity: 1;
}
.mini:hover {
  background: var(--line);
  color: var(--red);
}
.episodes > li {
  display: block;
  padding: 0;
}
.ep-head {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  padding: 10px 8px;
  text-align: left;
}
.ep-body {
  padding: 2px 12px 14px 12px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.ep-body p {
  margin: 0 0 6px;
}
.ep-body b {
  margin-right: 6px;
  color: var(--ink);
  font-weight: 500;
}
.ep-body pre {
  margin: 4px 0 10px;
  padding: 8px 10px;
  border-radius: var(--r-sm);
  background: var(--cloth-sunk);
  font-family: var(--font);
  font-size: var(--t-xs);
  white-space: pre-wrap;
}
.skill-ico {
  flex: none;
  color: var(--indigo);
}
footer {
  display: flex;
  align-items: center;
  gap: 8px;
  padding-top: 14px;
  border-top: 1px solid var(--line);
}
.spacer {
  flex: 1;
}
@keyframes pop {
  from {
    opacity: 0;
    transform: translateY(6px) scale(0.98);
  }
}
</style>
