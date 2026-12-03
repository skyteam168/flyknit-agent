<script setup lang="ts">
/**
 * 录音纪要页（参照千问「录音纪要」）：
 * - 没在录：选会议语言、录哪几路声音（电脑声音 / 麦克风），开始录音；下面是以前的录音纪要；
 * - 录音中：左边实时转写（时间 + 文字，正在说的那句淡色显示），右边笔记，底部浮动控制条（音量、暂停 / 继续、结束、声音来源）；
 * - 结束：宿主收尾后自动开一个整理纪要的任务（features/meeting/store.ts finishMeeting）。
 */
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  AudioLines,
  Bell,
  Check,
  FileText,
  FolderOpen,
  Languages,
  Loader2,
  Mic,
  MonitorSpeaker,
  Pause,
  Play,
  Settings2,
  Sparkles,
  Square,
  LayoutTemplate,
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
      <header class="top">
        <span class="badge"><AudioLines :size="20" /></span>
        <div>
          <h2>{{ t('ui.meeting.title') }}</h2>
          <p>{{ t('ui.meeting.subtitle') }}</p>
        </div>
      </header>

      <div v-if="meeting.loaded && !meeting.enabled" class="notice"><TriangleAlert :size="16" /> {{ meeting.supported ? t('ui.meeting.disabled') : t('ui.meeting.unsupported') }}</div>
      <div v-else-if="meeting.loaded && !meeting.configured" class="notice"><TriangleAlert :size="16" /> {{ t('ui.meeting.notConfigured') }}</div>

      <section class="start-card">
        <div class="field">
          <span class="label">{{ t('ui.meeting.language') }}</span>
          <div class="seg-btns" role="radiogroup">
            <button v-for="l in langs" :key="l.code" type="button" role="radio" :aria-checked="language === l.code" :class="{ on: language === l.code }" @click="language = l.code">
              {{ l.label }}
            </button>
          </div>
        </div>
        <div class="field">
          <span class="label">{{ t('ui.meeting.sources') }}</span>
          <div class="sources">
            <button type="button" class="source" :class="{ on: useSystem }" :disabled="!meeting.hasSystem" @click="useSystem = !useSystem">
              <MonitorSpeaker :size="18" />
              <span><strong>{{ t('ui.meeting.system') }}</strong><small>{{ meeting.hasSystem ? t('ui.meeting.systemHint') : t('ui.meeting.noDevice') }}</small></span>
              <Check v-if="useSystem" :size="16" class="tick" />
            </button>
            <button type="button" class="source" :class="{ on: useMic }" :disabled="!meeting.hasMic" @click="useMic = !useMic">
              <Mic :size="18" />
              <span><strong>{{ t('ui.meeting.mic') }}</strong><small>{{ meeting.hasMic ? t('ui.meeting.micHint') : t('ui.meeting.noDevice') }}</small></span>
              <Check v-if="useMic" :size="16" class="tick" />
            </button>
          </div>
        </div>
        <div class="field">
          <span class="label"><LayoutTemplate :size="13" /> {{ t('ui.meeting.template') }}</span>
          <div class="chips" role="radiogroup">
            <button
              v-for="k in TEMPLATES"
              :key="k"
              type="button"
              role="radio"
              class="chip"
              :aria-checked="meeting.template === k"
              :class="{ on: meeting.template === k }"
              @click="setMeetingTemplate(k)"
            >
              {{ t(`ui.meeting.templates.${k}`) }}
            </button>
          </div>
        </div>
        <p class="consent"><TriangleAlert :size="14" /> {{ t('ui.meeting.consent') }}</p>
        <div class="start-row">
          <span v-if="meeting.enabled && meeting.dailyMinutes" class="left">{{ t('ui.meeting.left', { m: Math.floor(meeting.leftSeconds / 60) }) }}</span>
          <span v-if="meeting.enabled && hotkey" class="left"><kbd>{{ hotkey }}</kbd> {{ t('ui.meeting.hotkeyHint', { key: '' }).trim() }}</span>
          <span class="spacer" />
          <button type="button" class="start-btn" :disabled="!canStart" @click="start">
            <Loader2 v-if="meeting.busy === 'start'" :size="16" class="spin" />
            <span v-else class="rec-dot" />
            {{ meeting.busy === 'start' ? t('ui.meeting.starting') : t('ui.meeting.start') }}
          </button>
        </div>
      </section>

      <section v-if="meeting.enabled" class="reminder">
        <button type="button" role="switch" class="reminder-row" :aria-checked="meeting.reminder" @click="setMeetingReminder(!meeting.reminder)">
          <Bell :size="16" />
          <span>
            <strong>{{ t('ui.meeting.reminder') }}</strong>
            <small>{{ t('ui.meeting.reminderHint') }}</small>
          </span>
          <i class="tgl" :class="{ on: meeting.reminder }" />
        </button>
      </section>

      <section class="history">
        <h3>{{ t('ui.meeting.history') }}</h3>
        <p v-if="!meeting.history.length" class="empty-line">{{ t('ui.meeting.historyEmpty') }}</p>
        <article v-for="m in meeting.history" :key="m.id" class="row">
          <span class="row-ico"><AudioLines :size="16" /></span>
          <span class="row-text">
            <strong>{{ m.title || when(m.startedAt) }}</strong>
            <small>{{ when(m.startedAt) }} · {{ clock(m.durationMs) }} · {{ t('ui.meeting.chars', { n: m.chars }) }}</small>
          </span>
          <button type="button" class="btn small" @click="openMeetingSummary(m)">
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
:global(:root[data-theme='dark']) .seg .who.remote {
  color: #34d399;
}
:global(:root[data-theme='dark']) .seg .who.n1 {
  color: #fb923c;
}
:global(:root[data-theme='dark']) .seg .who.n2 {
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
.chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.chip {
  height: 30px;
  padding: 0 12px;
  border: 1px solid var(--line);
  border-radius: 999px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
  background: var(--cloth);
}
.chip:hover {
  border-color: var(--line-strong, var(--line));
  color: var(--ink);
}
.chip.on {
  border-color: var(--indigo);
  color: var(--indigo);
  background: color-mix(in srgb, var(--indigo) 8%, var(--cloth));
  font-weight: 550;
}
.label svg {
  vertical-align: -2px;
}
.reminder {
  margin-top: 14px;
}
.reminder-row {
  display: flex;
  align-items: center;
  gap: 12px;
  width: 100%;
  padding: 12px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  text-align: left;
  color: var(--ink-soft);
}
.reminder-row span {
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.reminder-row strong {
  color: var(--ink);
  font-weight: 550;
  font-size: var(--t-sm);
}
.reminder-row small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.left kbd {
  padding: 0 5px;
  border: 1px solid var(--line);
  border-radius: 5px;
  font-family: inherit;
  font-size: var(--t-xs);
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
  max-width: 860px;
  margin: 0 auto;
  width: 100%;
}
.top {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-bottom: 16px;
}
.badge {
  display: grid;
  place-items: center;
  width: 40px;
  height: 40px;
  border-radius: 12px;
  background: linear-gradient(135deg, var(--red), color-mix(in srgb, var(--red) 50%, var(--indigo)));
  color: #fff;
}
.top h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 650;
}
.top p {
  margin: 2px 0 0;
  font-size: var(--t-xs);
  color: var(--ink-faint);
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
.start-card {
  padding: 18px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
}
.field {
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin-bottom: 16px;
}
.label {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.seg-btns {
  display: inline-flex;
  gap: 4px;
  width: fit-content;
  padding: 3px;
  border-radius: 10px;
  background: var(--cloth-sunk);
}
.seg-btns button {
  height: 30px;
  padding: 0 14px;
  border-radius: 8px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.seg-btns button.on {
  background: var(--cloth);
  color: var(--ink);
  font-weight: 550;
  box-shadow: var(--seg-shadow);
}
.sources {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 10px;
}
.source {
  position: relative;
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 12px;
  text-align: left;
  color: var(--ink-soft);
  transition:
    border-color 150ms,
    background 150ms;
}
.source span {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.source strong {
  font-size: var(--t-sm);
  color: var(--ink);
  font-weight: 550;
}
.source small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.source.on {
  border-color: var(--indigo);
  background: var(--indigo-wash);
  color: var(--indigo);
}
.source:disabled {
  opacity: 0.5;
}
.tick {
  margin-left: auto;
  color: var(--indigo);
}
.consent {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  margin: 0 0 14px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
  line-height: 1.5;
}
.consent svg {
  flex: none;
  margin-top: 2px;
}
.start-row {
  display: flex;
  align-items: center;
  gap: 10px;
}
.left {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.spacer {
  flex: 1;
}
.start-btn {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  height: 40px;
  padding: 0 22px;
  border-radius: 999px;
  background: var(--red);
  color: #fff;
  font-size: var(--t-md);
  font-weight: 600;
  box-shadow: 0 6px 18px -8px var(--red);
  transition: transform 150ms;
}
.start-btn:hover:not(:disabled) {
  transform: translateY(-1px);
}
.start-btn:disabled {
  opacity: 0.45;
  box-shadow: none;
}
.rec-dot {
  width: 10px;
  height: 10px;
  border-radius: 50%;
  background: #fff;
}
.history {
  margin-top: 22px;
}
.history h3 {
  margin: 0 0 8px;
  font-size: var(--t-sm);
  font-weight: 600;
  color: var(--ink-soft);
}
.row {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 10px 12px;
  border-radius: 10px;
}
.row:hover {
  background: color-mix(in srgb, var(--ink) 5%, transparent);
}
.row-ico {
  display: grid;
  place-items: center;
  width: 32px;
  height: 32px;
  border-radius: 9px;
  background: var(--chip);
  color: var(--ink-soft);
}
.row-text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.row-text strong {
  font-size: var(--t-sm);
  font-weight: 550;
}
.row-text small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.btn.small {
  height: 28px;
  font-size: var(--t-xs);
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
  .caret {
    animation: none;
  }
}
</style>
