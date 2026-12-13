<script setup lang="ts">
/**
 * 首页右侧「任务动态」栏（企业版样式）：正在执行的任务和步骤进度、上次没做完的、最近跑完的、最近会话，
 * 另一页是系统通知。全部是现成的真实数据（state.runs、state.byId[].plan、state.conversations、notices），
 * 没有的就不显示，不编数字。只在首页、窗口够宽时出现；收起状态记在本机。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Bell, Check, ChevronRight, Circle, Clock, Languages, LoaderCircle, MessageSquare, PanelRightClose, Pause, Play, RotateCcw, Wrench } from '@lucide/vue'
import { loadRuns, openConversation, openSkills, openTasks, state } from '../../store'
import KnitMark from '../../components/KnitMark.vue'
import { loadNotices, notices, openNotice } from '../notices/store'
import type { Mode } from '../../types'

const emit = defineEmits<{ close: [] }>()
const { t } = useI18n()

const tab = ref<'tasks' | 'notices'>('tasks')

onMounted(() => void loadRuns())
watch(tab, (v) => {
  if (v === 'notices' && notices.supported && !notices.loaded && !notices.loading) void loadNotices()
})

const running = computed(() => state.runs.running.slice(0, 3))
const interrupted = computed(() => state.runs.interrupted.slice(0, 2))
const finished = computed(() => state.runs.recent.slice(0, 3))
const recent = computed(() =>
  state.conversations
    .filter((c) => !c.deletedAt)
    .slice()
    .sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))
    .slice(0, 5),
)

/** 计划步骤：对话已经载入过才有（state.byId），最多列 6 步 */
const planOf = (id: string) => (state.byId[id]?.plan ?? []).slice(0, 6)
const pct = (done: number, total: number) => (total > 0 ? Math.round((Math.min(done, total) / total) * 100) : 0)

const modeIcon = (m: Mode) => (m === 'chat' ? MessageSquare : m === 'translate' ? Languages : Wrench)

function ago(iso: string | null | undefined) {
  if (!iso) return ''
  const ms = Date.now() - new Date(iso).getTime()
  if (!Number.isFinite(ms) || ms < 60_000) return t('ui.activity.justNow')
  const m = Math.floor(ms / 60_000)
  if (m < 60) return t('ui.activity.minutes', { n: m })
  const h = Math.floor(m / 60)
  if (h < 24) return t('ui.activity.hours', { n: h })
  return t('ui.activity.days', { n: Math.floor(h / 24) })
}

const stopText = (reason: string) => (reason === 'Completed' ? t('ui.activity.completed') : t('ui.activity.stopped'))
</script>

<template>
  <aside class="activity" :aria-label="t('ui.activity.title')">
    <header>
      <div class="tabs" role="tablist">
        <button type="button" role="tab" :aria-selected="tab === 'tasks'" :class="{ on: tab === 'tasks' }" @click="tab = 'tasks'">
          {{ t('ui.activity.tasks') }}
          <span v-if="state.runs.running.length" class="count">{{ state.runs.running.length }}</span>
        </button>
        <button
          v-if="notices.supported"
          type="button"
          role="tab"
          :aria-selected="tab === 'notices'"
          :class="{ on: tab === 'notices' }"
          @click="tab = 'notices'"
        >
          {{ t('ui.activity.notices') }}
          <span v-if="notices.unread" class="count">{{ notices.unread > 99 ? '99+' : notices.unread }}</span>
        </button>
      </div>
      <button type="button" class="icon-btn" :title="t('ui.activity.collapse')" :aria-label="t('ui.activity.collapse')" @click="emit('close')">
        <PanelRightClose :size="16" />
      </button>
    </header>

    <div v-if="tab === 'tasks'" class="body">
      <!-- 正在执行 -->
      <section v-for="r in running" :key="r.conversationId" class="card run">
        <div class="run-head">
          <span class="run-ico" :class="{ paused: r.paused }">
            <component :is="r.paused ? Pause : Play" :size="13" fill="currentColor" />
          </span>
          <div class="run-meta">
            <b>{{ r.paused ? t('ui.activity.paused') : t('ui.activity.running') }}</b>
            <small><i class="live" :class="{ paused: r.paused }" />{{ t('ui.activity.startedAt', { time: ago(r.startedAt) }) }}</small>
          </div>
        </div>
        <strong class="run-title">{{ r.title }}</strong>
        <div v-if="r.total > 0" class="progress">
          <span class="bar"><span :style="{ width: pct(r.done, r.total) + '%' }" /></span>
          <small>{{ t('ui.activity.steps', { done: Math.min(r.done, r.total), total: r.total }) }}</small>
        </div>
        <ol v-if="planOf(r.conversationId).length" class="plan">
          <li v-for="(p, i) in planOf(r.conversationId)" :key="i" :class="p.status">
            <Check v-if="p.status === 'completed'" :size="11" />
            <LoaderCircle v-else-if="p.status === 'in_progress'" :size="11" class="spin" />
            <Circle v-else :size="9" />
            <span>{{ p.step }}</span>
          </li>
        </ol>
        <p v-else-if="r.step" class="step">{{ r.step }}</p>
        <button type="button" class="detail" @click="openConversation(r.conversationId)">
          {{ t('ui.activity.viewDetail') }} <ChevronRight :size="14" />
        </button>
      </section>

      <section v-if="!running.length" class="card idle">
        <Clock :size="18" />
        <span>{{ t('ui.activity.noRunning') }}</span>
      </section>

      <!-- 上次没做完 -->
      <section v-if="interrupted.length" class="group">
        <h4>{{ t('ui.activity.interrupted') }}</h4>
        <button v-for="r in interrupted" :key="r.conversationId" type="button" class="row" @click="openConversation(r.conversationId)">
          <span class="row-ico warn"><RotateCcw :size="14" /></span>
          <span class="row-text"><b>{{ r.title }}</b><small>{{ r.stage || ago(r.startedAt) }}</small></span>
          <span class="go">{{ t('ui.activity.resume') }}</span>
        </button>
      </section>

      <!-- 最近跑完 -->
      <section v-if="finished.length" class="group">
        <h4>{{ t('ui.activity.finished') }}</h4>
        <button v-for="r in finished" :key="r.conversationId + r.finishedAt" type="button" class="row" @click="openConversation(r.conversationId)">
          <span class="row-ico" :class="r.stopReason === 'Completed' ? 'ok' : 'muted'"><Check :size="14" /></span>
          <span class="row-text"><b>{{ r.title }}</b><small>{{ stopText(r.stopReason) }} · {{ ago(r.finishedAt) }}</small></span>
        </button>
      </section>

      <!-- 最近会话 -->
      <section v-if="recent.length" class="group">
        <h4>
          {{ t('ui.activity.recent') }}
          <button type="button" class="more" @click="openTasks()">{{ t('ui.activity.more') }} <ChevronRight :size="13" /></button>
        </h4>
        <button v-for="c in recent" :key="c.id" type="button" class="row" @click="openConversation(c.id)">
          <span class="row-ico"><component :is="modeIcon(c.mode)" :size="14" /></span>
          <span class="row-text"><b>{{ c.title || t('ui.activity.untitled') }}</b><small>{{ ago(c.updatedAt) }}</small></span>
        </button>
      </section>

      <!-- 探索更多：去技能中心装技能、连连接器 -->
      <button type="button" class="explore" @click="openSkills()">
        <KnitMark :size="52" />
        <span class="explore-text"><b>{{ t('ui.activity.exploreTitle') }}</b><small>{{ t('ui.activity.exploreDesc') }}</small></span>
        <span class="explore-go"><ChevronRight :size="15" /></span>
      </button>
    </div>

    <div v-else class="body">
      <p v-if="notices.loading && !notices.list.length" class="empty">{{ t('ui.activity.loading') }}</p>
      <p v-else-if="!notices.list.length" class="empty"><Bell :size="16" /> {{ t('ui.activity.noNotices') }}</p>
      <button v-for="n in notices.list.slice(0, 12)" :key="n.id" type="button" class="row notice" @click="openNotice(n.id)">
        <span class="row-ico" :class="{ warn: n.important }"><Bell :size="14" /></span>
        <span class="row-text"><b>{{ n.title }}</b><small>{{ ago(n.published_at) }}</small></span>
        <i v-if="!n.read" class="unread" />
      </button>
    </div>
  </aside>
</template>

<style scoped>
/* 浮在页面上的白色圆角面板（企业版样式），四周留出页面底色 */
.activity {
  display: flex;
  flex-direction: column;
  width: 316px;
  flex: none;
  min-height: 0;
  margin: 12px 12px 12px 0;
  overflow: hidden;
  border: 1px solid var(--line);
  border-radius: 18px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04), 0 12px 32px -20px rgba(31, 45, 61, 0.22);
}
header {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 48px;
  padding: 0 10px 0 16px;
  border-bottom: 1px solid var(--line);
  flex: none;
}
.tabs {
  display: flex;
  gap: 18px;
  flex: 1;
  height: 100%;
}
.tabs button {
  position: relative;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  font-weight: 500;
}
.tabs button.on {
  color: var(--indigo);
  font-weight: 650;
}
.tabs button.on::after {
  content: '';
  position: absolute;
  left: 0;
  right: 0;
  bottom: -1px;
  height: 3px;
  border-radius: 3px 3px 0 0;
  background: var(--indigo);
}
.count {
  min-width: 18px;
  height: 18px;
  padding: 0 5px;
  border-radius: 9px;
  background: var(--red);
  color: #fff;
  font-size: 11px;
  line-height: 18px;
  text-align: center;
}
.body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  /* 和首页一样不显示滚动条，内容照样能滚 */
  scrollbar-width: none;
  padding: 14px 14px 18px;
}
.body::-webkit-scrollbar {
  display: none;
}
.card {
  padding: 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: color-mix(in srgb, var(--indigo-wash) 55%, var(--cloth));
}
.card + .card {
  margin-top: 10px;
}
.run-head {
  display: flex;
  align-items: center;
  gap: 10px;
}
.run-ico {
  display: grid;
  place-items: center;
  width: 30px;
  height: 30px;
  border-radius: 50%;
  background: var(--action);
  color: var(--action-ink);
}
.run-ico.paused {
  background: var(--amber);
}
.run-meta {
  display: flex;
  flex-direction: column;
  line-height: 1.3;
}
.run-meta b {
  font-size: var(--t-sm);
}
.run-meta small {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.live {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--thread);
}
.live.paused {
  background: var(--amber);
}
.run-title {
  display: block;
  margin: 12px 0 8px;
  font-size: calc(14px * var(--font-scale));
  font-weight: 600;
  overflow-wrap: anywhere;
}
.progress {
  display: flex;
  align-items: center;
  gap: 10px;
}
.bar {
  flex: 1;
  height: 6px;
  border-radius: 3px;
  background: color-mix(in srgb, var(--ink) 9%, transparent);
  overflow: hidden;
}
.bar span {
  display: block;
  height: 100%;
  border-radius: 3px;
  background: var(--action);
  transition: width 0.3s;
}
.progress small {
  color: var(--ink-soft);
  font-size: var(--t-xs);
  white-space: nowrap;
}
.plan {
  margin: 12px 0 4px;
  padding: 0;
  list-style: none;
  display: flex;
  flex-direction: column;
  gap: 7px;
}
.plan li {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.4;
}
.plan li > svg {
  flex: none;
  margin-top: 2px;
}
.plan li.completed {
  color: var(--ink-soft);
}
.plan li.completed > svg {
  padding: 1px;
  border-radius: 50%;
  background: var(--thread);
  color: #fff;
}
.plan li.in_progress {
  color: var(--ink);
  font-weight: 500;
}
.plan li.in_progress > svg {
  color: var(--indigo);
}
.step {
  margin: 10px 0 0;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.detail {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 4px;
  width: 100%;
  height: 32px;
  margin-top: 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  font-size: var(--t-sm);
}
.detail:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
.idle {
  display: flex;
  align-items: center;
  gap: 10px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.idle svg {
  color: var(--indigo);
  flex: none;
}
.group {
  margin-top: 18px;
}
.group h4 {
  display: flex;
  align-items: center;
  margin: 0 2px 6px;
  font-size: var(--t-sm);
  font-weight: 600;
}
.group h4 .more {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  margin-left: auto;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  font-weight: 400;
}
.group h4 .more:hover {
  color: var(--indigo);
}
.row {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  padding: 7px 6px;
  border-radius: 8px;
  text-align: left;
}
.row:hover {
  background: var(--cloth-sunk);
}
.row-ico {
  display: grid;
  place-items: center;
  flex: none;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.row-ico.ok {
  background: var(--thread-wash);
  color: var(--thread);
}
.row-ico.warn {
  background: var(--amber-wash);
  color: var(--amber);
}
.row-ico.muted {
  background: var(--chip);
  color: var(--ink-faint);
}
.row-text {
  display: flex;
  flex-direction: column;
  flex: 1;
  min-width: 0;
  line-height: 1.35;
}
.row-text b {
  overflow: hidden;
  font-size: var(--t-sm);
  font-weight: 500;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.row-text small {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.go {
  flex: none;
  color: var(--indigo);
  font-size: var(--t-xs);
}
.unread {
  flex: none;
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--red);
}
.empty {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  margin: 40px 0;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.explore {
  position: relative;
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  margin-top: 18px;
  padding: 12px 12px 12px 10px;
  overflow: hidden;
  border: 1px solid color-mix(in srgb, var(--indigo) 14%, var(--line));
  border-radius: 14px;
  background: linear-gradient(115deg, color-mix(in srgb, var(--indigo) 6%, var(--cloth)), color-mix(in srgb, var(--indigo) 16%, var(--cloth)));
  text-align: left;
}
.explore:hover {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
}
.explore-text {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 3px;
  min-width: 0;
}
.explore-text b {
  font-size: var(--t-sm);
  font-weight: 650;
}
.explore-text small {
  color: var(--ink-soft);
  font-size: var(--t-xs);
  line-height: 1.45;
}
.explore-go {
  display: grid;
  place-items: center;
  flex: none;
  width: 28px;
  height: 28px;
  border-radius: 50%;
  background: var(--cloth);
  color: var(--indigo);
  box-shadow: 0 2px 6px -2px color-mix(in srgb, var(--indigo) 40%, transparent);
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
