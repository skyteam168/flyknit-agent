<script setup lang="ts">
/**
 * 录音纪要页（参照千问「录音纪要」）：
 * - 没在录：一张大卡片（左边麦克风插画，右边选会议语言、录哪几路声音、纪要模板、开会提醒，右下角开始录音），
 *   下面是以前的录音纪要；卡片配色自带一套浅色 / 深色（--hero-*），跟着主题走；
 * - 录音中：左边实时转写（时间 + 文字，正在说的那句淡色显示），右边笔记，底部浮动控制条（音量、暂停 / 继续、结束、声音来源）；
 * - 结束：宿主收尾后自动开一个整理纪要的任务（features/meeting/store.ts finishMeeting）。
 */
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  AudioLines,
  Bell,
  BriefcaseBusiness,
  ChartLine,
  Check,
  Clock3,
  GraduationCap,
  History,
  Info,
  ShieldCheck,
  UserRound,
  UsersRound,
  FileText,
  FolderOpen,
  Languages,
  Loader2,
  Mic,
  MonitorSpeaker,
  Pause,
  Play,
  Settings2,
  Smartphone,
  Sparkles,
  Square,
  TriangleAlert,
} from '@lucide/vue'
import { bridge } from '../../bridge'
import { state } from '../../store'
import { speakerClass, speakerKey } from './util'
import type { MeetingSegment } from './types'
import {
  TEMPLATES,
  TRANSLATE_TARGETS,
  finishMeeting,
  loadMeetingHistory,
  loadMeetingStatus,
  meeting,
  openMeetingSummary,
  pauseMeeting,
  resumeMeeting,
  saveNotes,
  setMeetingReminder,
  setMeetingSources,
  setMeetingTemplate,
  setTranslateTo,
  startMeeting,
} from './store'

const { t, locale } = useI18n()

/** 每个纪要模板的小图标（模板本身在宿主 MeetingTemplates.cs） */
const TEMPLATE_ICONS: Record<string, unknown> = {
  general: BriefcaseBusiness,
  production: ChartLine,
  quality: ShieldCheck,
  customer: UsersRound,
  training: GraduationCap,
  interview: UserRound,
}

const langs = [
  { code: 'zh-CN', label: '中文' },
  { code: 'vi-VN', label: 'Tiếng Việt' },
  { code: 'en-US', label: 'English' },
]
const language = ref(String(locale.value).startsWith('vi') ? 'vi-VN' : String(locale.value).startsWith('en') ? 'en-US' : 'zh-CN')
const useSystem = ref(true)
const useMic = ref(true)
const notes = ref('')
const sourcesOpen = ref(false)
const listEl = ref<HTMLElement | null>(null)
const follow = ref(true)

const live = computed(() => meeting.live)
const recording = computed(() => live.value?.status === 'recording')
const canStart = computed(() => meeting.enabled && meeting.configured && (useSystem.value || useMic.value) && !meeting.busy)

watch(
  () => meeting.hasSystem,
  (has) => {
    if (!has) useSystem.value = false
  },
  { immediate: true },
)
watch(
  () => meeting.hasMic,
  (has) => {
    if (!has) useMic.value = false
  },
  { immediate: true },
)
watch(
  () => live.value?.id,
  () => (notes.value = live.value?.notes ?? ''),
  { immediate: true },
)

// 新的一句出来时滚到底；员工往上翻看时不打扰
watch(
  () => [meeting.segments.length, meeting.partial],
  () => {
    if (!follow.value) return
    void nextTick(() => listEl.value?.scrollTo({ top: listEl.value.scrollHeight, behavior: 'smooth' }))
  },
)
function onScroll() {
  const el = listEl.value
  if (el) follow.value = el.scrollHeight - el.scrollTop - el.clientHeight < 60
}

function clock(ms: number) {
  const s = Math.max(0, Math.floor(ms / 1000))
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  const sec = s % 60
  const pad = (n: number) => String(n).padStart(2, '0')
  return h ? `${h}:${pad(m)}:${pad(sec)}` : `${pad(m)}:${pad(sec)}`
}

function when(iso: string) {
  const d = new Date(iso)
  return d.toLocaleString(String(locale.value), { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}

/** 音量条：5 根，按音量高低起伏（0 时是静止的短条） */
const bars = computed(() => {
  const l = recording.value ? Math.min(1, meeting.level * 2.2) : 0
  return [0.45, 0.8, 1, 0.7, 0.5].map((k, i) => Math.max(0.18, Math.min(1, l * k * (0.85 + ((i * 37) % 10) / 40))))
})

/** 全局快捷键（设置里能改）：提示用 */
const hotkey = computed(() => state.shortcuts.find((x) => x.id === 'meeting.toggle')?.binding ?? '')

function who(s: MeetingSegment) {
  const k = speakerKey(s.speaker)
  return k ? t(`ui.meeting.speaker.${k.key}`, { n: k.n }) : ''
}

async function start() {
  await startMeeting(language.value, useMic.value, useSystem.value)
}

async function toggleSource(which: 'mic' | 'system') {
  if (!live.value) return
  const mic = which === 'mic' ? !live.value.mic : live.value.mic
  const system = which === 'system' ? !live.value.system : live.value.system
  await setMeetingSources(mic, system)
}

async function finish() {
  sourcesOpen.value = false
  await finishMeeting(notes.value)
}

onMounted(() => {
  if (!meeting.loaded) void loadMeetingStatus()
  void loadMeetingHistory()
})
</script>

<template>
  <div class="meeting-page">
    <!-- ================= 录音中 / 暂停中 ================= -->
    <div v-if="live" class="live">
      <section class="transcript-col">
        <header class="live-head">
          <h2>{{ t('ui.meeting.liveTitle', { title: live.title }) }}</h2>
          <div class="status-row">
            <span class="status" :class="live.status">
              <i class="dot" />
              {{ live.status === 'recording' ? t('ui.meeting.recording') : t('ui.meeting.pausedState') }}
            </span>
            <span class="timer">{{ clock(meeting.elapsedMs) }}</span>
            <span v-if="live.asr === 'offline'" class="asr warn"><TriangleAlert :size="13" /> {{ t('ui.meeting.asrOffline') }}</span>
            <span v-else-if="live.asr === 'blocked'" class="asr warn" :title="live.asrMessage"><TriangleAlert :size="13" /> {{ live.asrMessage || t('ui.meeting.asrBlocked') }}</span>
            <span class="spacer" />
            <label class="pick">
              <Languages :size="14" />
              <select :value="meeting.translateTo" :aria-label="t('ui.meeting.translate')" @change="setTranslateTo(($event.target as HTMLSelectElement).value)">
                <option value="">{{ t('ui.meeting.translateOff') }}</option>
                <option v-for="code in TRANSLATE_TARGETS" :key="code" :value="code">{{ t(`ui.meeting.langs.${code.replace('-', '_')}`) }}</option>
              </select>
            </label>
          </div>
        </header>

        <div ref="listEl" class="segments" @scroll.passive="onScroll">
          <p v-if="!meeting.segments.length && !meeting.partial" class="empty-line">{{ t('ui.meeting.transcriptEmpty') }}</p>
          <article v-for="(s, i) in meeting.segments" :key="i" class="seg">
            <span class="time">{{ clock(s.begin) }}</span>
            <span v-if="who(s)" class="who" :class="speakerClass(s.speaker)">{{ who(s) }}</span>
            <p>{{ s.text }}</p>
            <p v-if="meeting.translateTo && s.translations?.[meeting.translateTo]" class="trans">{{ s.translations[meeting.translateTo] }}</p>
          </article>
          <article v-if="meeting.partial" class="seg partial">
            <span class="time">{{ clock(meeting.elapsedMs) }}</span>
            <p>{{ meeting.partial }}<span class="caret" /></p>
          </article>
          <div class="pad" />
        </div>

        <!-- 底部浮动控制条 -->
        <div class="controls">
          <span class="wave" :class="{ on: recording }" aria-hidden="true">
            <i v-for="(b, i) in bars" :key="i" :style="{ transform: `scaleY(${b})` }" />
          </span>
          <span class="ctl-status">{{ recording ? t('ui.meeting.recording') : t('ui.meeting.pausedState') }}</span>
          <button v-if="recording" type="button" class="ctl primary" :disabled="!!meeting.busy" @click="pauseMeeting">
            <Loader2 v-if="meeting.busy === 'pause'" :size="15" class="spin" /><Pause v-else :size="15" /> {{ t('ui.meeting.pause') }}
          </button>
          <button v-else type="button" class="ctl primary" :disabled="!!meeting.busy" @click="resumeMeeting">
            <Loader2 v-if="meeting.busy === 'resume'" :size="15" class="spin" /><Play v-else :size="15" /> {{ t('ui.meeting.resume') }}
          </button>
          <button type="button" class="ctl" :disabled="!!meeting.busy" @click="finish">
            <Loader2 v-if="meeting.busy === 'stop' || meeting.busy === 'summary'" :size="15" class="spin" /><Square v-else :size="13" />
            {{ meeting.busy === 'summary' ? t('ui.meeting.summarizing') : meeting.busy === 'stop' ? t('ui.meeting.finishing') : t('ui.meeting.finish') }}
          </button>
          <span class="sep" />
          <div class="src-wrap">
            <button type="button" class="ctl icon" :aria-expanded="sourcesOpen" :title="t('ui.meeting.sources')" @click="sourcesOpen = !sourcesOpen">
              <Settings2 :size="16" />
            </button>
            <Transition name="pop">
              <div v-if="sourcesOpen" class="src-pop" role="menu">
                <button type="button" role="menuitemcheckbox" :aria-checked="live.system" :disabled="!meeting.hasSystem" @click="toggleSource('system')">
                  <MonitorSpeaker :size="15" /><span>{{ t('ui.meeting.system') }}</span>
                  <i class="tgl" :class="{ on: live.system }" />
                </button>
                <button type="button" role="menuitemcheckbox" :aria-checked="live.mic" :disabled="!meeting.hasMic" @click="toggleSource('mic')">
                  <Mic :size="15" /><span>{{ t('ui.meeting.mic') }}</span>
                  <i class="tgl" :class="{ on: live.mic }" />
                </button>
              </div>
            </Transition>
          </div>
        </div>
      </section>

      <aside class="notes-col">
        <header>
          <h3>{{ t('ui.meeting.notes') }}</h3>
        </header>
        <textarea v-model="notes" :placeholder="t('ui.meeting.notesPlaceholder')" @input="saveNotes(notes)" />
      </aside>
    </div>

    <!-- ================= 没在录 ================= -->
    <div v-else class="setup">
      <div v-if="meeting.loaded && !meeting.enabled" class="notice"><TriangleAlert :size="16" /> {{ meeting.supported ? t('ui.meeting.disabled') : t('ui.meeting.unsupported') }}</div>
      <div v-else-if="meeting.loaded && !meeting.configured" class="notice"><TriangleAlert :size="16" /> {{ t('ui.meeting.notConfigured') }}</div>

      <section class="hero">
        <header class="hero-head">
          <span class="badge"><AudioLines :size="26" /></span>
          <div>
            <h2>{{ t('ui.meeting.title') }}</h2>
            <p>{{ t('ui.meeting.subtitle') }}</p>
          </div>
        </header>

        <div class="hero-body">
          <!-- 左边的麦克风插画：纯装饰，窄窗口时收起 -->
          <div class="art" aria-hidden="true">
            <svg viewBox="0 0 240 300" class="art-svg">
              <defs>
                <linearGradient id="mt-body" x1="0" y1="0" x2="1" y2="1">
                  <stop offset="0" stop-color="var(--hero-a2)" />
                  <stop offset="1" stop-color="var(--hero-a1)" />
                </linearGradient>
                <linearGradient id="mt-metal" x1="0" y1="0" x2="1" y2="0">
                  <stop offset="0" stop-color="var(--hero-metal-1)" />
                  <stop offset="0.5" stop-color="var(--hero-metal-2)" />
                  <stop offset="1" stop-color="var(--hero-metal-1)" />
                </linearGradient>
                <radialGradient id="mt-glow" cx="0.5" cy="0.5" r="0.5">
                  <stop offset="0" stop-color="var(--hero-a1)" stop-opacity="0.45" />
                  <stop offset="1" stop-color="var(--hero-a1)" stop-opacity="0" />
                </radialGradient>
                <pattern id="mt-mesh" width="5" height="5" patternUnits="userSpaceOnUse">
                  <circle cx="2.5" cy="2.5" r="1" fill="var(--hero-mesh)" />
                </pattern>
              </defs>
              <circle cx="120" cy="150" r="118" fill="url(#mt-glow)" />
              <g class="art-bars" fill="var(--hero-a1)">
                <rect x="20" y="132" width="4" height="20" rx="2" />
                <rect x="30" y="122" width="4" height="40" rx="2" />
                <rect x="40" y="128" width="4" height="28" rx="2" />
                <rect x="50" y="114" width="4" height="56" rx="2" />
                <rect x="60" y="130" width="4" height="24" rx="2" />
                <rect x="176" y="130" width="4" height="24" rx="2" />
                <rect x="186" y="112" width="4" height="60" rx="2" />
                <rect x="196" y="126" width="4" height="32" rx="2" />
                <rect x="206" y="120" width="4" height="44" rx="2" />
                <rect x="216" y="134" width="4" height="16" rx="2" />
              </g>
              <ellipse cx="120" cy="262" rx="96" ry="22" fill="none" stroke="var(--hero-a1)" stroke-opacity="0.35" />
              <ellipse cx="120" cy="262" rx="70" ry="15" fill="none" stroke="var(--hero-a1)" stroke-opacity="0.5" />
              <ellipse cx="120" cy="256" rx="54" ry="12" fill="url(#mt-metal)" />
              <rect x="66" y="246" width="108" height="10" fill="url(#mt-metal)" />
              <ellipse cx="120" cy="246" rx="54" ry="12" fill="var(--hero-metal-2)" />
              <rect x="114" y="196" width="12" height="52" rx="4" fill="url(#mt-metal)" />
              <path d="M78 128 v22 a42 42 0 0 0 84 0 v-22" fill="none" stroke="url(#mt-metal)" stroke-width="8" stroke-linecap="round" />
              <rect x="88" y="52" width="64" height="128" rx="32" fill="url(#mt-body)" />
              <rect x="88" y="52" width="64" height="76" rx="32" fill="url(#mt-mesh)" opacity="0.9" />
              <rect x="88" y="124" width="64" height="8" fill="var(--hero-metal-2)" opacity="0.7" />
              <rect x="98" y="62" width="10" height="100" rx="5" fill="#fff" opacity="0.18" />
              <ellipse class="art-orbit" cx="120" cy="150" rx="104" ry="34" fill="none" stroke="var(--hero-a2)" stroke-width="2" transform="rotate(-18 120 150)" />
            </svg>
          </div>

          <div class="form">
            <div class="field">
              <span class="s-label">{{ t('ui.meeting.language') }}</span>
              <div class="pills" role="radiogroup">
                <button
                  v-for="l in langs"
                  :key="l.code"
                  type="button"
                  role="radio"
                  class="pill"
                  :aria-checked="language === l.code"
                  :class="{ on: language === l.code }"
                  @click="language = l.code"
                >
                  {{ l.label }}<Check v-if="language === l.code" :size="15" />
                </button>
              </div>
            </div>

            <div class="field">
              <span class="s-label">{{ t('ui.meeting.sources') }}</span>
              <div class="modes">
                <button type="button" class="mode" role="checkbox" :aria-checked="useSystem" :class="{ on: useSystem }" :disabled="!meeting.hasSystem" @click="useSystem = !useSystem">
                  <span class="mode-ico"><MonitorSpeaker :size="22" /></span>
                  <span class="mode-text">
                    <strong>{{ t('ui.meeting.system') }}</strong>
                    <small>{{ meeting.hasSystem ? t('ui.meeting.systemHint') : t('ui.meeting.noDevice') }}</small>
                  </span>
                  <span class="mode-tick"><Check v-if="useSystem" :size="13" :stroke-width="3" /></span>
                </button>
                <button type="button" class="mode" role="checkbox" :aria-checked="useMic" :class="{ on: useMic }" :disabled="!meeting.hasMic" @click="useMic = !useMic">
                  <span class="mode-ico"><Mic :size="22" /></span>
                  <span class="mode-text">
                    <strong>{{ t('ui.meeting.mic') }}</strong>
                    <small>{{ meeting.hasMic ? t('ui.meeting.micHint') : t('ui.meeting.noDevice') }}</small>
                  </span>
                  <span class="mode-tick"><Check v-if="useMic" :size="13" :stroke-width="3" /></span>
                </button>
              </div>
            </div>

            <div class="field">
              <span class="s-label">{{ t('ui.meeting.template') }}</span>
              <div class="pills" role="radiogroup">
                <button
                  v-for="k in TEMPLATES"
                  :key="k"
                  type="button"
                  role="radio"
                  class="pill tpl"
                  :aria-checked="meeting.template === k"
                  :class="{ on: meeting.template === k }"
                  @click="setMeetingTemplate(k)"
                >
                  <component :is="TEMPLATE_ICONS[k]" :size="15" /> {{ t(`ui.meeting.templates.${k}`) }}
                </button>
              </div>
              <p class="consent"><Info :size="15" /> {{ t('ui.meeting.consent') }}</p>
            </div>

            <button v-if="meeting.enabled" type="button" role="switch" class="reminder-row" :aria-checked="meeting.reminder" @click="setMeetingReminder(!meeting.reminder)">
              <span class="bell"><Bell :size="20" /></span>
              <span class="reminder-text">
                <strong>{{ t('ui.meeting.reminder') }}</strong>
                <small>{{ t('ui.meeting.reminderHint') }}</small>
              </span>
              <i class="tgl big" :class="{ on: meeting.reminder }" />
            </button>

            <footer class="start-row">
              <span class="meta">
                <span v-if="meeting.enabled && meeting.dailyMinutes" class="left"><Clock3 :size="13" /> {{ t('ui.meeting.left', { m: Math.floor(meeting.leftSeconds / 60) }) }}</span>
                <span v-if="meeting.enabled && hotkey" class="left"><kbd>{{ hotkey }}</kbd> {{ t('ui.meeting.hotkeyHint', { key: '' }).trim() }}</span>
              </span>
              <button type="button" class="start-btn" :disabled="!canStart" @click="start">
                <Loader2 v-if="meeting.busy === 'start'" :size="18" class="spin" />
                <Play v-else :size="18" fill="currentColor" />
                {{ meeting.busy === 'start' ? t('ui.meeting.starting') : t('ui.meeting.start') }}
              </button>
            </footer>
          </div>
        </div>
      </section>

      <section class="history">
        <h3><History :size="16" /> {{ t('ui.meeting.history') }}</h3>
        <p v-if="!meeting.history.length" class="empty-line">{{ t('ui.meeting.historyEmpty') }}</p>
        <article v-for="m in meeting.history" :key="m.id" class="row">
          <span class="row-ico"><AudioLines :size="17" /></span>
          <span class="row-text">
            <strong>{{ m.title || when(m.startedAt) }}</strong>
            <small>
              <span v-if="m.phone != null" class="phone-tag" :title="m.phone || ''"><Smartphone :size="12" /> {{ t('ui.meeting.fromPhone') }}</span>
              {{ when(m.startedAt) }} · {{ clock(m.durationMs) }} · {{ t('ui.meeting.chars', { n: m.chars }) }}
            </small>
          </span>
          <button type="button" class="row-btn" @click="openMeetingSummary(m)">
            <Sparkles :size="14" /> {{ m.conversationId ? t('ui.meeting.openSummary') : t('ui.meeting.makeSummary') }}
          </button>
          <button v-if="m.transcriptPath" type="button" class="icon-btn" :title="t('ui.meeting.openTranscript')" @click="bridge.openPath(m.transcriptPath!).catch(() => {})">
            <FileText :size="16" />
          </button>
          <button v-if="m.audioPath" type="button" class="icon-btn" :title="t('ui.meeting.openAudio')" @click="bridge.openPath(m.audioPath!).catch(() => {})">
            <FolderOpen :size="16" />
          </button>
        </article>
      </section>
    </div>
  </div>
</template>

<style scoped>
.meeting-page {
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  background: var(--loom);
}

/* ---------- 录音中 ---------- */
.live {
  flex: 1;
  min-height: 0;
  display: grid;
  grid-template-columns: minmax(0, 1fr) minmax(260px, 42%);
  gap: 14px;
  padding: 14px;
}
.transcript-col {
  position: relative;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.live-head {
  padding: 10px 18px 8px;
}
.live-head h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 650;
}
.status-row {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-top: 6px;
  font-size: var(--t-sm);
}
.status {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--indigo);
  font-weight: 550;
}
.status .dot {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--ink-faint);
}
.status.recording {
  color: var(--red);
}
.status.recording .dot {
  background: var(--red);
  animation: pulse 1.4s ease-in-out infinite;
}
.timer {
  font-variant-numeric: tabular-nums;
  color: var(--ink-soft);
}
.asr {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: var(--t-xs);
}
.asr.warn {
  color: var(--amber);
}
.segments {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 8px 18px;
}
.seg {
  margin-bottom: 14px;
  animation: rise 240ms ease-out both;
}
.seg .time {
  display: inline-block;
  margin-bottom: 3px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
  font-variant-numeric: tabular-nums;
}
.seg .who {
  margin-left: 8px;
  padding: 0 6px;
  border-radius: 999px;
  font-size: var(--t-xs);
  line-height: 18px;
  background: var(--cloth-sunk);
  color: var(--ink-soft);
}
.seg .who.me {
  background: color-mix(in srgb, var(--indigo) 14%, transparent);
  color: var(--indigo);
}
.seg .who.remote {
  background: color-mix(in srgb, #0f9d78 16%, transparent);
  color: #0b7a5e;
}
.seg .who.n1 {
  background: color-mix(in srgb, #c2410c 14%, transparent);
  color: #b45309;
}
.seg .who.n2 {
  background: color-mix(in srgb, #7c3aed 14%, transparent);
  color: #6d28d9;
}
:root[data-theme='dark'] .seg .who.remote {
  color: #34d399;
}
:root[data-theme='dark'] .seg .who.n1 {
  color: #fb923c;
}
:root[data-theme='dark'] .seg .who.n2 {
  color: #a78bfa;
}
.seg p.trans {
  margin-top: 2px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.spacer {
  flex: 1;
}
.pick {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--ink-soft);
}
.pick select {
  height: 26px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-xs);
  padding: 0 6px;
}
.seg p {
  margin: 0;
  font-size: calc(14.5px * var(--font-scale));
  line-height: 1.65;
  color: var(--ink);
}
.seg.partial p {
  color: var(--ink-faint);
}
.caret {
  display: inline-block;
  width: 2px;
  height: 1em;
  margin-left: 2px;
  vertical-align: -2px;
  background: var(--indigo);
  animation: blink 1s steps(2) infinite;
}
.pad {
  height: 80px;
}
.empty-line {
  margin: 24px 0;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.controls {
  position: absolute;
  left: 50%;
  bottom: 14px;
  transform: translateX(-50%);
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 10px 8px 14px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: color-mix(in srgb, var(--cloth) 92%, transparent);
  backdrop-filter: blur(8px);
  box-shadow: var(--shadow-pop);
  white-space: nowrap;
}
.wave {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  height: 18px;
}
.wave i {
  display: block;
  width: 3px;
  height: 100%;
  border-radius: 2px;
  background: var(--ink-faint);
  transition: transform 120ms ease-out;
}
.wave.on i {
  background: var(--red);
}
.ctl-status {
  min-width: 48px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.ctl {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 34px;
  padding: 0 16px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 550;
}
.ctl.primary {
  background: var(--indigo);
  color: #fff;
}
.ctl.icon {
  width: 34px;
  padding: 0;
  justify-content: center;
  background: transparent;
  color: var(--ink-soft);
}
.ctl.icon:hover {
  background: var(--chip);
}
.ctl:disabled {
  opacity: 0.6;
}
.sep {
  width: 1px;
  height: 20px;
  background: var(--line);
}
.src-wrap {
  position: relative;
}
.src-pop {
  position: absolute;
  right: 0;
  bottom: calc(100% + 10px);
  width: 200px;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.src-pop button {
  display: flex;
  align-items: center;
  gap: 9px;
  width: 100%;
  height: 36px;
  padding: 0 8px;
  border-radius: 8px;
  font-size: var(--t-sm);
  color: var(--ink);
}
.src-pop button:hover:not(:disabled) {
  background: var(--chip);
}
.src-pop button span {
  flex: 1;
  text-align: left;
}
.tgl {
  position: relative;
  width: 30px;
  height: 17px;
  border-radius: 9px;
  background: var(--line-strong);
  transition: background 150ms;
}
.tgl::after {
  content: '';
  position: absolute;
  top: 2px;
  left: 2px;
  width: 13px;
  height: 13px;
  border-radius: 50%;
  background: #fff;
  transition: transform 180ms;
}
.tgl.on {
  background: var(--indigo);
}
.tgl.on::after {
  transform: translateX(13px);
}
.notes-col {
  min-height: 0;
  display: flex;
  flex-direction: column;
  border-radius: 14px;
  background: var(--cloth);
  border: 1px solid var(--line);
}
.notes-col header {
  padding: 14px 16px 6px;
}
.notes-col h3 {
  margin: 0;
  font-size: var(--t-md);
  font-weight: 600;
}
.notes-col textarea {
  flex: 1;
  min-height: 0;
  margin: 0 6px 6px;
  padding: 8px 10px;
  border: 0;
  outline: 0;
  resize: none;
  background: transparent;
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
  line-height: 1.7;
}
.notes-col textarea:focus,
.notes-col textarea:focus-visible {
  box-shadow: none;
}

/* ---------- 没在录 ---------- */
.setup {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 22px 28px 28px;
  max-width: 1080px;
  margin: 0 auto;
  width: 100%;
}
.notice {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 14px;
  padding: 10px 14px;
  border-radius: 10px;
  background: var(--amber-wash);
  color: var(--amber);
  font-size: var(--t-sm);
}

/* 大卡片：自带一套配色，浅色是淡紫蓝玻璃，深色是参照图的深夜蓝 */
.hero {
  --hero-a1: #4f5df5;
  --hero-a2: #8b5cf6;
  --hero-grad: linear-gradient(110deg, #4f5df5, #7c5cf6 60%, #9b5cf6);
  --hero-bg: radial-gradient(120% 90% at 0% 100%, rgb(99 102 241 / 0.12), transparent 55%),
    linear-gradient(160deg, #fbfbff, #f3f4ff 55%, #f6f1ff);
  --hero-panel: rgb(255 255 255 / 0.72);
  --hero-panel-hover: #fff;
  --hero-line: rgb(79 93 245 / 0.14);
  --hero-line-strong: rgb(79 93 245 / 0.28);
  --hero-ink: var(--ink);
  --hero-soft: var(--ink-soft);
  --hero-faint: var(--ink-faint);
  --hero-tile: rgb(79 93 245 / 0.08);
  --hero-metal-1: #9aa3c7;
  --hero-metal-2: #e4e7f5;
  --hero-mesh: rgb(255 255 255 / 0.45);
  --hero-shadow: 0 24px 60px -30px rgb(79 93 245 / 0.45);
  container-type: inline-size;
  position: relative;
  overflow: hidden;
  border: 1px solid var(--hero-line);
  border-radius: 22px;
  background: var(--hero-bg);
  box-shadow: var(--hero-shadow);
  color: var(--hero-ink);
}
:root[data-theme='dark'] .hero {
  --hero-a1: #5b6cff;
  --hero-a2: #9d7bff;
  --hero-grad: linear-gradient(110deg, #4f5df5, #7c5cf6 60%, #a35cf6);
  --hero-bg: radial-gradient(110% 90% at 0% 100%, rgb(91 108 255 / 0.22), transparent 55%),
    radial-gradient(70% 60% at 100% 0%, rgb(157 123 255 / 0.12), transparent 60%), linear-gradient(160deg, #1b1e36, #15172b 60%, #1a1634);
  --hero-panel: rgb(255 255 255 / 0.035);
  --hero-panel-hover: rgb(255 255 255 / 0.07);
  --hero-line: rgb(255 255 255 / 0.09);
  --hero-line-strong: rgb(255 255 255 / 0.18);
  --hero-ink: #eceefa;
  --hero-soft: #b7bbd6;
  --hero-faint: #8a8fae;
  --hero-tile: rgb(255 255 255 / 0.06);
  --hero-metal-1: #4a5175;
  --hero-metal-2: #8f97c4;
  --hero-mesh: rgb(10 12 30 / 0.55);
  --hero-shadow: 0 30px 70px -30px rgb(0 0 0 / 0.7);
}
.hero-head {
  display: flex;
  align-items: center;
  gap: 16px;
  padding: 22px 28px;
  border-bottom: 1px solid var(--hero-line);
}
.badge {
  display: grid;
  place-items: center;
  flex: none;
  width: 54px;
  height: 54px;
  border-radius: 16px;
  background: var(--hero-grad);
  color: #fff;
  box-shadow: 0 10px 24px -10px var(--hero-a1);
}
.hero-head h2 {
  margin: 0;
  font-size: calc(22px * var(--font-scale, 1));
  font-weight: 700;
  letter-spacing: 0.01em;
}
.hero-head p {
  margin: 4px 0 0;
  font-size: var(--t-sm);
  color: var(--hero-faint);
}
.hero-body {
  display: grid;
  grid-template-columns: 230px minmax(0, 1fr);
}
.art {
  display: grid;
  place-items: center;
  padding: 8px 0 8px 10px;
}
.art-svg {
  width: 100%;
  max-width: 230px;
  filter: drop-shadow(0 18px 30px rgb(0 0 0 / 0.18));
}
.art-bars rect {
  opacity: 0.55;
  transform-box: fill-box;
  transform-origin: center;
  animation: eq 2.4s ease-in-out infinite;
}
.art-bars rect:nth-child(2n) {
  animation-delay: -0.6s;
}
.art-bars rect:nth-child(3n) {
  animation-delay: -1.3s;
}
.form {
  display: flex;
  flex-direction: column;
  gap: 22px;
  min-width: 0;
  padding: 24px 28px 24px 12px;
}
.field {
  display: flex;
  flex-direction: column;
  gap: 12px;
}
.s-label {
  display: inline-flex;
  align-items: center;
  gap: 9px;
  font-size: var(--t-md);
  font-weight: 650;
  color: var(--hero-ink);
}
.s-label::before {
  content: '';
  width: 3px;
  height: 15px;
  border-radius: 2px;
  background: var(--hero-grad);
}
.pills {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
}
.pill {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  height: 40px;
  padding: 0 20px;
  border: 1px solid var(--hero-line);
  border-radius: 999px;
  background: var(--hero-panel);
  color: var(--hero-soft);
  font-size: var(--t-sm);
  font-weight: 550;
  transition:
    background 160ms,
    border-color 160ms,
    color 160ms,
    box-shadow 160ms,
    transform 160ms;
}
.pill.tpl {
  padding: 0 16px;
}
.pill:hover:not(.on) {
  border-color: var(--hero-line-strong);
  background: var(--hero-panel-hover);
  color: var(--hero-ink);
}
.pill.on {
  border-color: transparent;
  background: var(--hero-grad);
  color: #fff;
  box-shadow:
    0 8px 20px -10px var(--hero-a1),
    inset 0 1px 0 rgb(255 255 255 / 0.25);
}
.modes {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
  gap: 14px;
}
.mode {
  position: relative;
  display: flex;
  align-items: center;
  gap: 16px;
  min-height: 92px;
  padding: 16px 44px 16px 16px;
  border: 1px solid var(--hero-line);
  border-radius: 16px;
  background: var(--hero-panel);
  text-align: left;
  transition:
    border-color 160ms,
    background 160ms,
    box-shadow 160ms;
}
.mode:hover:not(:disabled):not(.on) {
  border-color: var(--hero-line-strong);
  background: var(--hero-panel-hover);
}
.mode.on {
  border-color: var(--hero-a1);
  background: linear-gradient(135deg, color-mix(in srgb, var(--hero-a1) 14%, transparent), color-mix(in srgb, var(--hero-a2) 8%, transparent));
  box-shadow:
    0 0 0 1px var(--hero-a1),
    0 12px 30px -18px var(--hero-a1);
}
.mode:disabled {
  opacity: 0.5;
}
.mode-ico {
  display: grid;
  place-items: center;
  flex: none;
  width: 50px;
  height: 50px;
  border-radius: 14px;
  background: var(--hero-tile);
  color: var(--hero-soft);
}
.mode.on .mode-ico {
  color: var(--hero-a1);
  background: color-mix(in srgb, var(--hero-a1) 16%, transparent);
}
.mode-text {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
}
.mode-text strong {
  font-size: var(--t-md);
  font-weight: 650;
  color: var(--hero-ink);
}
.mode-text small {
  font-size: var(--t-xs);
  line-height: 1.5;
  color: var(--hero-faint);
}
.mode-tick {
  position: absolute;
  top: 12px;
  right: 12px;
  display: grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border: 1.5px solid var(--hero-line-strong);
  border-radius: 50%;
  color: #fff;
}
.mode.on .mode-tick {
  border-color: transparent;
  background: var(--hero-grad);
}
.consent {
  display: flex;
  align-items: flex-start;
  gap: 7px;
  margin: 2px 0 0;
  font-size: var(--t-xs);
  line-height: 1.55;
  color: var(--hero-faint);
}
.consent svg {
  flex: none;
  margin-top: 1px;
}
.reminder-row {
  display: flex;
  align-items: center;
  gap: 16px;
  width: 100%;
  padding: 16px 20px;
  border: 1px solid var(--hero-line);
  border-radius: 16px;
  background: var(--hero-panel);
  text-align: left;
  transition: background 160ms;
}
.reminder-row:hover {
  background: var(--hero-panel-hover);
}
.bell {
  display: grid;
  place-items: center;
  flex: none;
  width: 40px;
  height: 40px;
  border-radius: 12px;
  background: var(--hero-tile);
  color: var(--hero-a1);
}
.reminder-text {
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}
.reminder-text strong {
  font-size: var(--t-md);
  font-weight: 650;
  color: var(--hero-ink);
}
.reminder-text small {
  font-size: var(--t-xs);
  line-height: 1.5;
  color: var(--hero-faint);
}
.tgl.big {
  flex: none;
  width: 44px;
  height: 24px;
  border-radius: 12px;
  background: var(--hero-line-strong);
}
.tgl.big::after {
  top: 3px;
  left: 3px;
  width: 18px;
  height: 18px;
  box-shadow: 0 1px 3px rgb(0 0 0 / 0.25);
}
.tgl.big.on {
  background: var(--hero-grad);
}
.tgl.big.on::after {
  transform: translateX(20px);
}
.start-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 12px;
  padding-top: 20px;
  border-top: 1px solid var(--hero-line);
}
.meta {
  flex: 1;
  display: flex;
  flex-wrap: wrap;
  gap: 6px 16px;
  min-width: 0;
}
.left {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  font-size: var(--t-xs);
  color: var(--hero-faint, var(--ink-faint));
}
.left kbd {
  padding: 1px 6px;
  border: 1px solid var(--hero-line-strong);
  border-radius: 6px;
  background: var(--hero-panel);
  font-family: inherit;
  font-size: var(--t-xs);
  color: var(--hero-soft);
}
.spacer {
  flex: 1;
}
.start-btn {
  display: inline-flex;
  align-items: center;
  gap: 10px;
  height: 54px;
  padding: 0 34px;
  border-radius: 999px;
  background: linear-gradient(100deg, #7c5cf6, #4f6df5 55%, #3b9cf6);
  color: #fff;
  font-size: calc(17px * var(--font-scale, 1));
  font-weight: 650;
  letter-spacing: 0.04em;
  box-shadow:
    0 14px 30px -12px rgb(79 93 245 / 0.75),
    inset 0 1px 0 rgb(255 255 255 / 0.25);
  transition:
    transform 160ms,
    box-shadow 160ms,
    filter 160ms;
}
.start-btn:hover:not(:disabled) {
  transform: translateY(-1px);
  filter: brightness(1.06);
  box-shadow:
    0 18px 36px -12px rgb(79 93 245 / 0.85),
    inset 0 1px 0 rgb(255 255 255 / 0.25);
}
.start-btn:disabled {
  opacity: 0.45;
  box-shadow: none;
}
@container (max-width: 760px) {
  .hero-body {
    grid-template-columns: 1fr;
  }
  .art {
    display: none;
  }
  .form {
    padding: 22px;
  }
  .hero-head {
    padding: 18px 22px;
  }
}

.history {
  margin-top: 26px;
}
.history h3 {
  display: flex;
  align-items: center;
  gap: 7px;
  margin: 0 0 10px;
  font-size: var(--t-md);
  font-weight: 650;
  color: var(--ink);
}
.history h3 svg {
  color: var(--indigo);
}
.row {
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
    box-shadow 150ms;
}
.row:hover {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  box-shadow: 0 8px 22px -16px color-mix(in srgb, var(--indigo) 60%, transparent);
}
.row-ico {
  display: grid;
  place-items: center;
  flex: none;
  width: 38px;
  height: 38px;
  border-radius: 11px;
  background: linear-gradient(135deg, color-mix(in srgb, #4f5df5 16%, transparent), color-mix(in srgb, #8b5cf6 16%, transparent));
  color: var(--indigo);
}
.row-text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.row-text strong {
  font-size: var(--t-sm);
  font-weight: 600;
}
.row-text small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.phone-tag {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  margin-right: 6px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--indigo-wash, rgba(79, 70, 229, 0.1));
  color: var(--indigo, #4f46e5);
  font-weight: 600;
}
.row-btn {
  display: inline-flex;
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
.spin {
  animation: spin 900ms linear infinite;
}
.pop-enter-active,
.pop-leave-active {
  transition:
    opacity 140ms,
    transform 160ms;
}
.pop-enter-from,
.pop-leave-to {
  opacity: 0;
  transform: translateY(6px);
}
@keyframes eq {
  50% {
    transform: scaleY(0.55);
  }
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@keyframes pulse {
  50% {
    opacity: 0.35;
  }
}
@keyframes blink {
  50% {
    opacity: 0;
  }
}
@keyframes rise {
  from {
    opacity: 0;
    transform: translateY(4px);
  }
}
@media (max-width: 760px) {
  .live {
    grid-template-columns: 1fr;
    grid-template-rows: minmax(0, 1fr) 180px;
  }
}
@media (prefers-reduced-motion: reduce) {
  .seg,
  .status.recording .dot,
  .caret,
  .art-bars rect {
    animation: none;
  }
}
</style>
