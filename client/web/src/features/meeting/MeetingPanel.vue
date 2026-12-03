<script setup lang="ts">
/**
 * 右侧「会议」面板（录音纪要第二期，docs/meeting-minutes.md）：打开某场的纪要任务时出现。
 * - 上面是录音播放器：播放 / 暂停、前后跳 15 秒、进度、倍速；
 * - 下面四个标签：转写（点一句跳到那里，标着谁说的、可带译文）、AI 纪要（这个任务里最新的回答）、
 *   章节（纪要最后「章节」一节里的 [时间] 标题，点了跳过去）、笔记（录音时记的）。
 * - 换模板：重写转写稿开头的整理要求，再发进这个任务重新整理。
 */
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { FileText, Languages, ListTree, Loader2, NotebookPen, Pause, Play, RotateCcw, RotateCw, Sparkles } from '@lucide/vue'
import { bridge } from '../../bridge'
import { renderMarkdown, stripToolMarkup } from '../../markdown'
import { current, currentState } from '../../store'
import { TEMPLATES, TRANSLATE_TARGETS, loadMeetingDetail, meeting, meetingOf, retemplateMeeting, setTranslateTo } from './store'
import type { MeetingSegment } from './types'
import { parseChapters, speakerClass, speakerKey } from './util'

const { t } = useI18n()

const summary = computed(() => meetingOf(current.value?.id))
const detail = computed(() => (summary.value && meeting.detail?.id === summary.value.id ? meeting.detail : null))
const tab = ref<'transcript' | 'summary' | 'chapters' | 'notes'>('transcript')
const loading = ref(false)

watch(
  () => summary.value?.id,
  async (id) => {
    if (!id) return
    loading.value = true
    try {
      await loadMeetingDetail(id)
    } finally {
      loading.value = false
    }
  },
  { immediate: true },
)

// ---------- 播放器 ----------
const audio = ref<HTMLAudioElement | null>(null)
const audioUrl = ref('')
const playing = ref(false)
const position = ref(0)
const duration = ref(0)
const speed = ref(1)
const SPEEDS = [0.75, 1, 1.25, 1.5, 2]

watch(
  () => detail.value?.audioPath,
  async (path) => {
    audioUrl.value = ''
    playing.value = false
    position.value = 0
    if (!path) return
    const doc = await bridge.previewFile(path).catch(() => null)
    audioUrl.value = doc?.url ?? ''
  },
  { immediate: true },
)

function toggle() {
  const el = audio.value
  if (!el) return
  if (el.paused) void el.play().catch(() => {})
  else el.pause()
}
function seek(ms: number) {
  const el = audio.value
  if (!el) return
  el.currentTime = Math.max(0, Math.min(ms / 1000, el.duration || ms / 1000))
  if (el.paused) void el.play().catch(() => {})
}
function jump(sec: number) {
  if (audio.value) seek((audio.value.currentTime + sec) * 1000)
}
function setSpeed(v: number) {
  speed.value = v
  if (audio.value) audio.value.playbackRate = v
}
function onTime() {
  position.value = (audio.value?.currentTime ?? 0) * 1000
}
function onMeta() {
  duration.value = (audio.value?.duration ?? 0) * 1000
  if (audio.value) audio.value.playbackRate = speed.value
}
onBeforeUnmount(() => audio.value?.pause())

/** 正在播的那一句（高亮） */
const playingIndex = computed(() => {
  const segs = detail.value?.segments ?? []
  if (!playing.value && position.value === 0) return -1
  let found = -1
  for (let i = 0; i < segs.length; i++) {
    if (segs[i].begin <= position.value) found = i
    else break
  }
  return found
})

function clock(ms: number) {
  const s = Math.max(0, Math.floor(ms / 1000))
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  const pad = (n: number) => String(n).padStart(2, '0')
  return h ? `${h}:${pad(m)}:${pad(s % 60)}` : `${pad(m)}:${pad(s % 60)}`
}

function who(s: MeetingSegment) {
  const k = speakerKey(s.speaker)
  return k ? t(`ui.meeting.speaker.${k.key}`, { n: k.n }) : ''
}

// ---------- AI 纪要 / 章节 ----------
const latestAnswer = computed(() => {
  const st = currentState.value
  if (!st) return ''
  if (st.busy && st.draft?.content) return st.draft.content
  const last = [...st.messages].reverse().find((m) => m.role === 'assistant' && m.content.trim())
  return last ? stripToolMarkup(last.content) : ''
})
const summaryHtml = computed(() => renderMarkdown(latestAnswer.value))
const chapters = computed(() => parseChapters(latestAnswer.value))

const retemplating = ref(false)
async function changeTemplate(e: Event) {
  const key = (e.target as HTMLSelectElement).value
  if (!detail.value || key === detail.value.template) return
  retemplating.value = true
  try {
    await retemplateMeeting(key)
    tab.value = 'summary'
  } finally {
    retemplating.value = false
  }
}
</script>

<template>
  <div class="meeting-panel">
    <div v-if="!detail" class="empty">
      <Loader2 v-if="loading" :size="18" class="spin" />
      <span v-else>{{ t('ui.meeting.panel.missing') }}</span>
    </div>
    <template v-else>
      <header class="head">
        <strong :title="detail.title">{{ detail.title }}</strong>
        <small>{{ clock(detail.durationMs) }} · {{ t(`ui.meeting.templates.${detail.template}`) }}</small>
      </header>

      <!-- 播放器 -->
      <div v-if="detail.audioPath" class="player">
        <audio
          ref="audio"
          :src="audioUrl"
          preload="metadata"
          @play="playing = true"
          @pause="playing = false"
          @timeupdate="onTime"
          @loadedmetadata="onMeta"
        />
        <button type="button" class="pbtn" :title="t('ui.meeting.panel.back15')" @click="jump(-15)"><RotateCcw :size="15" /></button>
        <button type="button" class="pbtn main" :disabled="!audioUrl" :title="playing ? t('ui.meeting.pause') : t('ui.meeting.panel.play')" @click="toggle">
          <Pause v-if="playing" :size="16" /><Play v-else :size="16" />
        </button>
        <button type="button" class="pbtn" :title="t('ui.meeting.panel.fwd15')" @click="jump(15)"><RotateCw :size="15" /></button>
        <span class="ptime">{{ clock(position) }}</span>
        <input
          class="range"
          type="range"
          min="0"
          :max="Math.max(1, duration || detail.durationMs)"
          :value="position"
          :aria-label="t('ui.meeting.panel.progress')"
          @input="seek(Number(($event.target as HTMLInputElement).value))"
        />
        <span class="ptime">{{ clock(duration || detail.durationMs) }}</span>
        <select class="speed" :value="speed" :aria-label="t('ui.meeting.panel.speed')" @change="setSpeed(Number(($event.target as HTMLSelectElement).value))">
          <option v-for="v in SPEEDS" :key="v" :value="v">{{ v }}×</option>
        </select>
      </div>

      <nav class="tabs" role="tablist">
        <button type="button" role="tab" :aria-selected="tab === 'transcript'" :class="{ on: tab === 'transcript' }" @click="tab = 'transcript'">
          <FileText :size="14" /> {{ t('ui.meeting.panel.transcript') }}
        </button>
        <button type="button" role="tab" :aria-selected="tab === 'summary'" :class="{ on: tab === 'summary' }" @click="tab = 'summary'">
          <Sparkles :size="14" /> {{ t('ui.meeting.panel.summary') }}
        </button>
        <button type="button" role="tab" :aria-selected="tab === 'chapters'" :class="{ on: tab === 'chapters' }" @click="tab = 'chapters'">
          <ListTree :size="14" /> {{ t('ui.meeting.panel.chapters') }}
        </button>
        <button type="button" role="tab" :aria-selected="tab === 'notes'" :class="{ on: tab === 'notes' }" @click="tab = 'notes'">
          <NotebookPen :size="14" /> {{ t('ui.meeting.notes') }}
        </button>
      </nav>

      <div class="body">
        <!-- 转写 -->
        <template v-if="tab === 'transcript'">
          <div class="tools">
            <label class="pick">
              <Languages :size="14" />
              <select :value="meeting.translateTo" :aria-label="t('ui.meeting.translate')" @change="setTranslateTo(($event.target as HTMLSelectElement).value)">
                <option value="">{{ t('ui.meeting.translateOff') }}</option>
                <option v-for="code in TRANSLATE_TARGETS" :key="code" :value="code">{{ t(`ui.meeting.langs.${code.replace('-', '_')}`) }}</option>
              </select>
            </label>
          </div>
          <p v-if="!detail.segments.length" class="hint">{{ t('ui.meeting.panel.noTranscript') }}</p>
          <button
            v-for="(s, i) in detail.segments"
            :key="i"
            type="button"
            class="line"
            :class="{ now: i === playingIndex }"
            :disabled="!detail.audioPath"
            @click="seek(s.begin)"
          >
            <span class="meta">
              <span class="time">{{ clock(s.begin) }}</span>
              <span v-if="who(s)" class="who" :class="speakerClass(s.speaker)">{{ who(s) }}</span>
            </span>
            <span class="text">{{ s.text }}</span>
            <span v-if="meeting.translateTo && s.translations?.[meeting.translateTo]" class="trans">{{ s.translations[meeting.translateTo] }}</span>
          </button>
        </template>

        <!-- AI 纪要 -->
        <template v-else-if="tab === 'summary'">
          <div class="tools">
            <label class="pick">
              <Sparkles :size="14" />
              <select
                :value="detail.template"
                :disabled="retemplating || !!currentState?.busy || !detail.transcriptPath"
                :aria-label="t('ui.meeting.template')"
                @change="changeTemplate"
              >
                <option v-for="k in TEMPLATES" :key="k" :value="k">{{ t(`ui.meeting.templates.${k}`) }}</option>
              </select>
            </label>
            <small class="hint inline">{{ t('ui.meeting.panel.retemplateHint') }}</small>
          </div>
          <div v-if="latestAnswer" class="prose md" v-html="summaryHtml" />
          <p v-else class="hint">{{ currentState?.busy ? t('ui.meeting.summarizing') : t('ui.meeting.panel.noSummary') }}</p>
        </template>

        <!-- 章节 -->
        <template v-else-if="tab === 'chapters'">
          <p v-if="!chapters.length" class="hint">{{ t('ui.meeting.panel.noChapters') }}</p>
          <button v-for="(c, i) in chapters" :key="i" type="button" class="chapter" :disabled="!detail.audioPath" @click="seek(c.ms)">
            <span class="time">{{ clock(c.ms) }}</span>
            <span class="text">{{ c.title }}</span>
          </button>
        </template>

        <!-- 笔记 -->
        <template v-else>
          <p v-if="!detail.notes.trim()" class="hint">{{ t('ui.meeting.panel.noNotes') }}</p>
          <pre v-else class="notes">{{ detail.notes }}</pre>
        </template>
      </div>
    </template>
  </div>
</template>

<style scoped>
.meeting-panel {
  display: flex;
  flex-direction: column;
  min-height: 0;
  background: var(--cloth);
}
.empty {
  flex: 1;
  display: grid;
  place-items: center;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.head {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding: 12px 14px 6px;
}
.head strong {
  font-size: var(--t-md);
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.head small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.player {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 6px 12px 8px;
  padding: 8px 10px;
  border-radius: 12px;
  background: var(--cloth-sunk);
}
.pbtn {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  color: var(--ink-soft);
}
.pbtn:hover:not(:disabled) {
  background: var(--hover);
  color: var(--ink);
}
.pbtn.main {
  width: 32px;
  height: 32px;
  border-radius: 50%;
  background: var(--indigo);
  color: #fff;
}
.pbtn.main:hover:not(:disabled) {
  background: var(--indigo);
  filter: brightness(1.08);
  color: #fff;
}
.ptime {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  font-variant-numeric: tabular-nums;
}
.range {
  flex: 1;
  min-width: 40px;
  accent-color: var(--indigo);
}
.speed {
  height: 26px;
  border: 1px solid var(--line);
  border-radius: 7px;
  background: var(--cloth);
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.tabs {
  display: flex;
  gap: 2px;
  padding: 0 10px;
  border-bottom: 1px solid var(--line);
}
.tabs button {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 32px;
  padding: 0 10px;
  border-bottom: 2px solid transparent;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.tabs button.on {
  color: var(--ink);
  border-bottom-color: var(--indigo);
  font-weight: 550;
}
.body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 8px 12px 16px;
}
.tools {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 8px;
}
.pick {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--ink-soft);
}
.pick select {
  height: 28px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-sm);
  padding: 0 6px;
}
.hint {
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.hint.inline {
  font-size: var(--t-xs);
}
.line,
.chapter {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;
  width: 100%;
  padding: 7px 8px;
  border-radius: 8px;
  text-align: left;
}
.line:hover:not(:disabled),
.chapter:hover:not(:disabled) {
  background: var(--hover);
}
.line:disabled,
.chapter:disabled {
  cursor: default;
}
.line.now {
  background: var(--indigo-soft, var(--hover));
}
.meta {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.time {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  font-variant-numeric: tabular-nums;
}
.who {
  padding: 0 6px;
  border-radius: 999px;
  font-size: var(--t-xs);
  line-height: 18px;
  background: var(--cloth-sunk);
  color: var(--ink-soft);
}
.who.me {
  background: color-mix(in srgb, var(--indigo) 14%, transparent);
  color: var(--indigo);
}
.who.remote {
  background: color-mix(in srgb, #0f9d78 16%, transparent);
  color: #0b7a5e;
}
.who.n1 {
  background: color-mix(in srgb, #c2410c 14%, transparent);
  color: #b45309;
}
.who.n2 {
  background: color-mix(in srgb, #7c3aed 14%, transparent);
  color: #6d28d9;
}
.text {
  font-size: var(--t-sm);
  line-height: 1.6;
  color: var(--ink);
}
.trans {
  font-size: var(--t-sm);
  line-height: 1.55;
  color: var(--ink-soft);
}
.chapter {
  flex-direction: row;
  align-items: baseline;
  gap: 10px;
}
.notes {
  margin: 0;
  white-space: pre-wrap;
  font-family: inherit;
  font-size: var(--t-sm);
  line-height: 1.65;
  color: var(--ink);
}
.prose {
  font-size: var(--t-sm);
  line-height: 1.7;
  color: var(--ink);
  overflow-wrap: anywhere;
}
.prose :deep(h1),
.prose :deep(h2),
.prose :deep(h3) {
  margin: 14px 0 6px;
  font-size: var(--t-md);
  font-weight: 650;
}
.prose :deep(ul),
.prose :deep(ol) {
  padding-left: 20px;
}
.prose :deep(pre.code) {
  margin: 8px 0;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth-sunk);
  overflow-x: auto;
}
.prose :deep(.code-head) {
  display: flex;
  justify-content: space-between;
  padding: 4px 10px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.prose :deep(.code-copy) {
  display: none;
}
.prose :deep(pre.code code) {
  display: block;
  padding: 6px 10px 10px;
  font-size: var(--t-xs);
}
.prose :deep(table) {
  border-collapse: collapse;
  font-size: var(--t-xs);
}
.prose :deep(th),
.prose :deep(td) {
  padding: 4px 8px;
  border: 1px solid var(--line);
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
:global(:root[data-theme='dark']) .who.remote {
  color: #34d399;
}
:global(:root[data-theme='dark']) .who.n1 {
  color: #fb923c;
}
:global(:root[data-theme='dark']) .who.n2 {
  color: #a78bfa;
}
</style>
