<script setup lang="ts">
/**
 * 个人周报详情（docs/personal-insights.md）：这一周做了几件事、出了哪些文件、用了哪些技能、每天做了多少，
 * 以及按经验值估算省下的时间（一律标「估算」）。可以往前翻，最多一年。数据只在本机。
 */
import { computed, nextTick, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronLeft, ChevronRight, X } from '@lucide/vue'
import { bridge } from '../../bridge'
import type { WeeklyReport } from '../../types'
import { hours, insights } from './store'
import { home } from '../home/store'
import { openAssets } from '../assets/store'

const emit = defineEmits<{ close: [] }>()
const { t, locale } = useI18n()

const offset = ref(-1)
const report = ref<WeeklyReport | null>(insights.weekly?.report ?? null)
const loading = ref(false)
const dialog = ref<HTMLElement | null>(null)

async function load() {
  loading.value = true
  try {
    report.value = (await bridge.insightsWeekly(offset.value))?.report ?? null
  } catch {
    report.value = null
  } finally {
    loading.value = false
  }
}
function go(step: number) {
  const next = offset.value + step
  if (next > 0 || next < -52) return
  offset.value = next
  void load()
}

const day = (iso: string, opts: Intl.DateTimeFormatOptions) => new Date(`${iso}T00:00:00`).toLocaleDateString(locale.value, opts)
const range = computed(() =>
  report.value ? `${day(report.value.weekStart, { month: 'numeric', day: 'numeric' })} – ${day(report.value.weekEnd, { month: 'numeric', day: 'numeric' })}` : '',
)
const title = computed(() => (offset.value === 0 ? t('ui.insights.weekly.thisWeek') : offset.value === -1 ? t('ui.insights.weekly.lastWeek') : range.value))
const weekdays = computed(() => {
  if (!report.value) return []
  const start = new Date(`${report.value.weekStart}T00:00:00`)
  return report.value.days.map((n, i) => {
    const d = new Date(start)
    d.setDate(start.getDate() + i)
    return { n, label: d.toLocaleDateString(locale.value, { weekday: 'short' }) }
  })
})
const savedLine = computed(() => {
  const s = report.value?.saved
  if (!s) return ''
  return (['commands', 'templates', 'skills', 'memories'] as const)
    .filter((k) => s[k] > 0)
    .map((k) => t(`ui.insights.weekly.savedKinds.${k}`, { n: s[k] }))
    .join(t('ui.insights.weekly.sep'))
})
function goAssets() {
  emit('close')
  openAssets()
}
const max = computed(() => Math.max(1, ...(report.value?.days ?? [0])))

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape') {
    e.stopPropagation()
    emit('close')
  }
}
onMounted(async () => {
  if (!report.value) void load()
  await nextTick()
  dialog.value?.focus()
})
</script>

<template>
  <Teleport to="body">
    <div class="scrim" @mousedown.self="emit('close')">
      <div ref="dialog" class="dialog" tabindex="-1" role="dialog" aria-modal="true" :aria-label="t('ui.insights.weekly.heading')" @keydown="onKey">
        <header>
          <button type="button" class="icon-btn" :disabled="offset <= -52 || loading" :aria-label="t('ui.insights.weekly.prev')" :title="t('ui.insights.weekly.prev')" @click="go(-1)">
            <ChevronLeft :size="16" />
          </button>
          <div class="head">
            <h2>{{ title }}</h2>
            <small v-if="offset >= -1">{{ range }}</small>
          </div>
          <button type="button" class="icon-btn" :disabled="offset >= 0 || loading" :aria-label="t('ui.insights.weekly.next')" :title="t('ui.insights.weekly.next')" @click="go(1)">
            <ChevronRight :size="16" />
          </button>
          <button type="button" class="icon-btn close" :aria-label="t('ui.insights.close')" @click="emit('close')"><X :size="18" /></button>
        </header>

        <p v-if="!report || report.empty" class="empty">{{ loading ? '…' : t('ui.insights.weekly.empty') }}</p>
        <template v-else>
          <div class="saved">
            <b>{{ t('ui.insights.weekly.saved', { h: hours(report.estimatedMinutes) }) }}</b>
            <small>{{ t('ui.insights.weekly.estimateNote') }}</small>
          </div>

          <div class="stats">
            <div><b>{{ report.tasks }}</b><small>{{ t('ui.insights.weekly.tasks') }}</small></div>
            <div><b>{{ report.files }}</b><small>{{ t('ui.insights.weekly.files') }}</small></div>
            <div><b>{{ report.translations }}</b><small>{{ t('ui.insights.weekly.translations') }}</small></div>
            <div><b>{{ report.chats }}</b><small>{{ t('ui.insights.weekly.chats') }}</small></div>
          </div>

          <section v-if="report.outputs.length">
            <h3>{{ t('ui.insights.weekly.outputs') }}</h3>
            <ul class="rows">
              <li v-for="o in report.outputs" :key="o.kind">
                <span>{{ t(`ui.insights.weekly.kind.${o.kind}`) }}</span>
                <b>{{ o.count }}</b>
              </li>
            </ul>
          </section>

          <section v-if="report.skills.length">
            <h3>{{ t('ui.insights.weekly.skills') }}</h3>
            <ul class="rows">
              <li v-for="s in report.skills" :key="s.name">
                <span>{{ s.name }}</span>
                <b>{{ t('ui.insights.weekly.times', { n: s.count }) }}</b>
              </li>
            </ul>
          </section>

          <section>
            <h3>{{ t('ui.insights.weekly.byDay') }}</h3>
            <div class="bars">
              <div v-for="(d, i) in weekdays" :key="i" class="bar" :title="t('ui.insights.weekly.dayTasks', { n: d.n })">
                <span class="fill" :style="{ height: `calc((100% - 18px) * ${d.n / max})` }" />
                <small>{{ d.label }}</small>
              </div>
            </div>
          </section>

          <!-- 这一周新攒下的（「我的」页面，features/assets） -->
          <section v-if="report.saved?.total">
            <h3>{{ t('ui.insights.weekly.savedHeading') }}</h3>
            <p class="saved-line">
              {{ savedLine }}
              <button v-if="home.personalAssets" type="button" class="link" @click="goAssets">{{ t('ui.insights.weekly.savedGo') }}</button>
            </p>
          </section>

          <p class="local">{{ t('ui.insights.weekly.local') }}</p>
        </template>
      </div>
    </div>
  </Teleport>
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
  app-region: no-drag;
  -webkit-app-region: no-drag;
  --app-region: no-drag;
}
.dialog {
  width: min(460px, 100%);
  max-height: calc(100vh - 32px);
  overflow: auto;
  padding: 16px 18px 18px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  outline: 0;
}
header {
  display: flex;
  align-items: center;
  gap: 6px;
}
.head {
  display: flex;
  flex: 1;
  flex-direction: column;
  align-items: center;
}
h2 {
  margin: 0;
  font-size: var(--t-md, 15px);
}
.head small,
.saved small,
.stats small,
.local,
.empty {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.icon-btn {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border: 0;
  border-radius: 8px;
  background: none;
  color: var(--ink-soft, var(--ink));
}
.icon-btn:hover:not(:disabled) {
  background: var(--indigo-wash);
}
.icon-btn:disabled {
  opacity: 0.35;
}
.empty {
  margin: 28px 0;
  text-align: center;
}
.saved {
  display: flex;
  flex-direction: column;
  gap: 2px;
  margin: 14px 0 12px;
  padding: 12px 14px;
  border-radius: 12px;
  background: var(--indigo-wash);
}
.saved b {
  color: var(--indigo);
  font-size: var(--t-lg, 17px);
}
.stats {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 8px;
}
.stats div {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 8px 4px;
  border: 1px solid var(--line);
  border-radius: 10px;
}
.stats b {
  font-size: var(--t-lg, 17px);
}
h3 {
  margin: 16px 0 6px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  font-weight: 600;
}
.rows {
  margin: 0;
  padding: 0;
  list-style: none;
}
.rows li {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  padding: 5px 0;
  border-bottom: 1px solid var(--line);
  font-size: var(--t-sm);
}
.rows li span {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.bars {
  display: grid;
  grid-template-columns: repeat(7, 1fr);
  gap: 6px;
  height: 90px;
}
.bar {
  display: flex;
  flex-direction: column;
  justify-content: flex-end;
  align-items: center;
  gap: 4px;
}
.fill {
  width: 60%;
  min-height: 2px;
  border-radius: 4px 4px 0 0;
  background: var(--indigo);
}
.bar small {
  color: var(--ink-faint);
  font-size: 11px;
}
.local {
  margin: 14px 0 0;
}
.saved-line {
  margin: 0;
  font-size: var(--t-sm);
}
.link {
  border: 0;
  background: none;
  color: var(--indigo);
  font-size: var(--t-xs);
}
</style>
