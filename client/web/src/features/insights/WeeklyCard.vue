<script setup lang="ts">
/**
 * 首页「上周 AI 帮你做了什么」卡片（docs/personal-insights.md）：IT 开了、上周有记录、这一周还没看过才出现。
 * 点开看详情；看过或点 × 后这一周不再出现。
 */
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { BarChart3, ChevronRight, X } from '@lucide/vue'
import { home } from '../home/store'
import WeeklyReportDialog from './WeeklyReportDialog.vue'
import { hours, insights, markWeeklySeen } from './store'

const { t } = useI18n()

const report = computed(() => {
  const w = insights.weekly
  return home.weeklyReport && w && !w.seen && !w.report.empty ? w.report : null
})

const kindCount = (kind: string) => report.value?.outputs.find((o) => o.kind === kind)?.count ?? 0

/** 一句话：上周帮你做了 12 件事，写了 3 份文稿、2 份表格… 约省 6 小时（估算） */
const summary = computed(() => {
  const r = report.value
  if (!r) return ''
  const parts: string[] = []
  for (const k of ['document', 'sheet', 'slides'] as const) {
    const n = kindCount(k)
    if (n) parts.push(t(`ui.insights.weekly.made.${k}`, { n }))
  }
  if (r.translations) parts.push(t('ui.insights.weekly.made.translations', { n: r.translations }))
  return parts.join(t('ui.insights.weekly.sep'))
})

function open() {
  insights.dialog = true
}
function close() {
  insights.dialog = false
  markWeeklySeen()
}
</script>

<template>
  <section v-if="report" class="weekly" :aria-label="t('ui.insights.weekly.heading')">
    <button type="button" class="card" @click="open">
      <span class="ico"><BarChart3 :size="17" /></span>
      <span class="text">
        <b>{{ t('ui.insights.weekly.card', { n: report.tasks + report.translations + report.chats }) }}<template v-if="summary">{{ t('ui.insights.weekly.sep') }}{{ summary }}</template></b>
        <small>{{ t('ui.insights.weekly.saved', { h: hours(report.estimatedMinutes) }) }}</small>
      </span>
      <span class="go">{{ t('ui.insights.weekly.view') }} <ChevronRight :size="13" /></span>
    </button>
    <button type="button" class="x" :aria-label="t('ui.insights.close')" :title="t('ui.insights.close')" @click="markWeeklySeen">
      <X :size="14" />
    </button>
  </section>
  <WeeklyReportDialog v-if="insights.dialog" @close="close" />
</template>

<style scoped>
.weekly {
  position: relative;
  width: 100%;
  margin-top: 18px;
}
.card {
  display: flex;
  align-items: center;
  gap: 12px;
  width: 100%;
  min-width: 0;
  padding: 11px 40px 11px 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  text-align: left;
}
.card:hover,
.card:focus-visible {
  border-color: var(--line-strong);
  outline: none;
}
.ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 34px;
  height: 34px;
  border-radius: 10px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.text {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
.text b,
.text small {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.text b {
  font-size: var(--t-sm);
  font-weight: 600;
}
.text small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.go {
  display: inline-flex;
  flex: none;
  align-items: center;
  color: var(--indigo);
  font-size: var(--t-xs);
}
.x {
  position: absolute;
  top: 8px;
  right: 8px;
  display: grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.x:hover {
  background: var(--paper, var(--cloth));
  color: var(--ink);
}
</style>
