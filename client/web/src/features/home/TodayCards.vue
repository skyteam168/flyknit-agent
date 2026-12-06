<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useI18n } from 'vue-i18n'
import { CalendarClock, ChevronRight, History } from '@lucide/vue'
import { loadSchedules, openConversation, openSchedules, resumeInterrupted, state } from '../../store'

/**
 * 首页「今天」：有内容才出现（docs/home-scenes.md）。
 * - 今天跑过的定时任务：最近一条的结果，点了打开那次运行的对话（没有对话就打开定时任务页）；
 * - 上次没做完的任务（程序关掉时还在做）：点「继续」接着做，和任务中心里的「继续」一样。
 * 数据都是本机已有的（定时任务、中断的运行），不向服务端要。
 */
const { t, locale } = useI18n()

onMounted(() => {
  if (!state.schedules.length) void loadSchedules()
})

const sameDay = (iso: string | null) => {
  if (!iso) return false
  const d = new Date(iso)
  const n = new Date()
  return d.getFullYear() === n.getFullYear() && d.getMonth() === n.getMonth() && d.getDate() === n.getDate()
}

const schedule = computed(() =>
  state.schedules
    .filter((s) => sameDay(s.lastRunAt) && s.lastStatus && s.lastStatus !== 'running')
    .sort((a, b) => String(b.lastRunAt).localeCompare(String(a.lastRunAt)))[0] ?? null,
)
const interrupted = computed(() => state.runs.interrupted[0] ?? null)

const clock = (iso: string | null) => (iso ? new Date(iso).toLocaleTimeString(locale.value, { hour: '2-digit', minute: '2-digit', hour12: false }) : '')

function openSchedule() {
  const s = schedule.value
  if (s?.lastConversationId) void openConversation(s.lastConversationId)
  else openSchedules()
}
</script>

<template>
  <section v-if="schedule || interrupted" class="today" :aria-label="t('ui.homeScenes.today.heading')">
    <button v-if="schedule" type="button" class="card" @click="openSchedule">
      <span class="ico teal"><CalendarClock :size="17" /></span>
      <span class="text">
        <b>{{ t('ui.homeScenes.today.schedule', { time: clock(schedule.lastRunAt), name: schedule.name }) }}</b>
        <small :class="{ bad: schedule.lastStatus === 'failed' }">{{ schedule.lastSummary || t(`ui.schedules.status.${schedule.lastStatus}`, schedule.lastStatus) }}</small>
      </span>
      <span class="go">{{ t('ui.homeScenes.today.view') }} <ChevronRight :size="13" /></span>
    </button>
    <button v-if="interrupted" type="button" class="card" @click="resumeInterrupted(interrupted.conversationId)">
      <span class="ico indigo"><History :size="17" /></span>
      <span class="text">
        <b>{{ t('ui.homeScenes.today.unfinished', { title: interrupted.title || t('ui.homeScenes.today.untitled') }) }}</b>
        <small>{{ interrupted.stage ? t('ui.homeScenes.today.stage', { stage: interrupted.stage }) : t('ui.homeScenes.today.unfinishedHint') }}</small>
      </span>
      <span class="go">{{ t('ui.homeScenes.today.resume') }} <ChevronRight :size="13" /></span>
    </button>
  </section>
</template>

<style scoped>
.today {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
  width: 100%;
  margin-top: 18px;
}
.card {
  display: flex;
  align-items: center;
  gap: 12px;
  min-width: 0;
  padding: 11px 14px;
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
}
.teal {
  background: var(--thread-wash);
  color: var(--thread);
}
.indigo {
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
.text small.bad {
  color: var(--red);
}
.go {
  display: inline-flex;
  flex: none;
  align-items: center;
  color: var(--indigo);
  font-size: var(--t-xs);
}
@media (max-width: 640px) {
  .today {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
