<script setup lang="ts">
/**
 * 右侧「会议」面板（录音纪要第二期，docs/meeting-minutes.md）：打开某场的纪要任务时出现。
 * - 上面是录音播放器：播放 / 暂停、前后跳 15 秒、进度、倍速；
 * - 下面四个标签：转写（点一句跳到那里，标着谁说的、可带译文）、AI 纪要（这个任务里最新的回答）、
 *   章节（纪要最后「章节」一节里的 [时间] 标题，点了跳过去）、笔记（录音时记的）。
 * - 换模板：重写转写稿开头的整理要求，再发进这个任务重新整理。
 * - 编辑（参照千问）：标题旁的笔改标题；右上角的笔进编辑模式——笔记可改、可加附件，
 *   AI 纪要变成富文本编辑（撤销 / 重做、正文和标题、列表、引用、加粗 / 斜体 / 删除线），点 ✓ 保存。
 *   改过的纪要存成 Markdown（documents.ts 的 htmlToMarkdown），章节也按改过的来；换模板重新整理时让位给新版本。
 */
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  Bold,
  Check,
  ChevronDown,
  Download,
  FileText,
  Italic,
  Languages,
  List,
  ListOrdered,
  ListTree,
  Loader2,
  NotebookPen,
  Paperclip,
  Pause,
  Pencil,
  Play,
  Quote,
  Redo2,
  RotateCcw,
  RotateCw,
  Sparkles,
  Strikethrough,
  Undo2,
  X,
} from '@lucide/vue'
import { bridge } from '../../bridge'
import { htmlToMarkdown, markdownToDocModel, renderDocument } from '../../documents'
import { renderMarkdown, stripToolMarkup } from '../../markdown'
import { current, currentState, toast } from '../../store'
import {
  TEMPLATES,
  TRANSLATE_TARGETS,
  attachToMeeting,
  detachFromMeeting,
  loadMeetingDetail,
  meeting,
  meetingOf,
  retemplateMeeting,
  setTranslateTo,
  updateMeeting,
} from './store'
import type { MeetingSegment } from './types'
import { exportMarkdown, markdownToPlain, parseChapters, speakerClass, speakerKey } from './util'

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
/** 纪要正文：员工改过就用改过的，否则用 AI 最新的回答；手机录的还没有回答时用领回来后后台整理的 */
const summaryText = computed(() => detail.value?.summary?.trim() || latestAnswer.value || detail.value?.aiSummary?.trim() || '')
const summaryHtml = computed(() => renderMarkdown(summaryText.value))
const chapters = computed(() => parseChapters(summaryText.value))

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

// ---------- 编辑：标题 ----------
const renaming = ref(false)
const titleDraft = ref('')
const titleInput = ref<HTMLInputElement | null>(null)
async function startRename() {
  if (!detail.value) return
  titleDraft.value = detail.value.title
  renaming.value = true
  await nextTick()
  titleInput.value?.select()
}
async function commitRename() {
  if (!renaming.value) return
  renaming.value = false
  const title = titleDraft.value.trim()
  if (title && title !== detail.value?.title) await updateMeeting({ title })
}

// ---------- 编辑模式：笔记 + 附件 + 富文本纪要 ----------
const editing = ref(false)
const saving = ref(false)
const notesDraft = ref('')
const editor = ref<HTMLElement | null>(null)
/** 纪要编辑器被动过才存（没动过就继续跟着 AI 的回答走） */
const summaryDirty = ref(false)
const menu = ref<'' | 'block' | 'list' | 'export'>('')
const block = ref('p')
/** 编辑中切到别的标签时，纪要编辑器里的内容先收在这里 */
let summaryDraft = ''

async function startEdit() {
  if (!detail.value || detail.value.live) return
  notesDraft.value = detail.value.notes
  summaryDirty.value = false
  editing.value = true
  if (tab.value !== 'summary') tab.value = 'notes'
  await fillEditor()
}

/** 切到 AI 纪要标签时把正文放进编辑器（v-if 每次重新创建） */
async function fillEditor() {
  await nextTick()
  if (editor.value && !editor.value.dataset.filled) {
    editor.value.innerHTML = renderDocument(summaryDirty.value ? summaryDraft : summaryText.value)
    editor.value.dataset.filled = '1'
  }
}
watch(tab, (v) => {
  // 编辑器离开时内容收进 summaryDraft（下面那个 watch），回来再放回去
  if (editing.value && v === 'summary') void fillEditor()
})
watch(
  () => editor.value,
  (_, old) => {
    if (old && summaryDirty.value) summaryDraft = htmlToMarkdown(old)
  },
)

function currentSummary() {
  if (editor.value && summaryDirty.value) return htmlToMarkdown(editor.value)
  return summaryDraft
}

async function finishEdit() {
  if (!editing.value || !detail.value) return
  const fields: { notes?: string; summary?: string } = {}
  if (notesDraft.value !== detail.value.notes) fields.notes = notesDraft.value
  if (summaryDirty.value) fields.summary = currentSummary()
  saving.value = true
  try {
    if (Object.keys(fields).length && !(await updateMeeting(fields))) return
  } finally {
    saving.value = false
  }
  if (Object.keys(fields).length) toast(t('ui.meeting.panel.saved'))
  editing.value = false
  summaryDirty.value = false
  summaryDraft = ''
  menu.value = ''
}

async function restoreAi() {
  if (!window.confirm(t('ui.meeting.panel.restoreConfirm'))) return
  await updateMeeting({ summary: '' })
}

// 换了一场 / 面板关掉：没保存的照样存
watch(
  () => summary.value?.id,
  (_, old) => {
    if (old && editing.value) void finishEdit()
    renaming.value = false
  },
)
onBeforeUnmount(() => {
  if (editing.value) void finishEdit()
})

function onEditorInput() {
  summaryDirty.value = true
}

function exec(command: string, value?: string) {
  editor.value?.focus()
  document.execCommand(command, false, value)
  summaryDirty.value = true
  menu.value = ''
  syncBlock()
}

const BLOCKS = [
  { tag: 'p', key: 'paragraph' },
  { tag: 'h1', key: 'h1' },
  { tag: 'h2', key: 'h2' },
  { tag: 'h3', key: 'h3' },
] as const
const blockLabel = computed(() => t(`ui.meeting.panel.${BLOCKS.find((b) => b.tag === block.value)?.key ?? 'paragraph'}`))

/** 光标所在段落是正文还是标题（工具栏上显示） */
function syncBlock() {
  const el = editor.value
  const sel = document.getSelection()
  if (!el || !sel?.anchorNode || !el.contains(sel.anchorNode)) return
  const v = String(document.queryCommandValue('formatBlock') || 'p').toLowerCase()
  block.value = BLOCKS.some((b) => b.tag === v) ? v : 'p'
}

/** 粘贴只要纯文字：别处带来的样式存回 Markdown 只会变乱 */
function onPaste(e: ClipboardEvent) {
  const text = e.clipboardData?.getData('text/plain')
  if (text == null) return
  e.preventDefault()
  document.execCommand('insertText', false, text)
}

// ---------- 导出：AI 纪要连同笔记 ----------
const exporting = ref(false)
async function exportAs(format: 'docx' | 'txt') {
  menu.value = ''
  const d = detail.value
  if (!d || exporting.value) return
  // 编辑中没点「完成」的也算：导出员工眼前看到的
  const summary = editing.value ? currentSummary() : summaryText.value
  const notes = editing.value ? notesDraft.value : d.notes
  const files = (d.attachments ?? []).map((a) => a.name)
  if (!summary.trim() && !notes.trim()) {
    toast(t('ui.meeting.panel.exportEmpty'))
    return
  }
  const when = new Date(d.startedAt)
  const meta = `${when.toLocaleString()} · ${clock(d.durationMs)}`
  const text = exportMarkdown(d.title, summary, notes, files, {
    meta,
    summary: t('ui.meeting.panel.summary'),
    notes: t('ui.meeting.panel.exportNotes'),
    attachments: t('ui.meeting.panel.exportAttachments'),
  })
  exporting.value = true
  try {
    const r =
      format === 'docx'
        ? await bridge.meetingExport(d.id, 'docx', { doc: markdownToDocModel(text, d.title) })
        : await bridge.meetingExport(d.id, 'txt', { text: markdownToPlain(text) })
    if (r.ok) toast(t('ui.meeting.panel.exported', { path: r.path }))
    else if (!r.cancelled) toast(t('ui.meeting.panel.exportFailed', { message: r.message }))
  } catch (e) {
    toast(t('ui.meeting.panel.exportFailed', { message: String(e) }))
  } finally {
    exporting.value = false
  }
}

function closeMenu(e: MouseEvent) {
  if (!(e.target as HTMLElement).closest?.('.dd')) menu.value = ''
}
onMounted(() => {
  document.addEventListener('selectionchange', syncBlock)
  document.addEventListener('mousedown', closeMenu)
})
onBeforeUnmount(() => {
  document.removeEventListener('selectionchange', syncBlock)
  document.removeEventListener('mousedown', closeMenu)
})

function fileSize(n: number) {
  if (n < 1024) return `${n} B`
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`
  return `${(n / 1024 / 1024).toFixed(1)} MB`
}
function openAttachment(path: string | null) {
  if (path) void bridge.openPath(path)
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
        <div class="title-row">
          <input
            v-if="renaming"
            ref="titleInput"
            v-model="titleDraft"
            class="title-input"
            maxlength="100"
            :aria-label="t('ui.meeting.panel.titleLabel')"
            @keydown.enter.prevent="commitRename"
            @keydown.esc.prevent="renaming = false"
            @blur="commitRename"
          />
          <template v-else>
            <strong :title="detail.title">{{ detail.title }}</strong>
            <button type="button" class="ibtn small" :title="t('ui.meeting.panel.rename')" @click="startRename"><Pencil :size="13" /></button>
          </template>
          <span class="spacer" />
          <div class="dd">
            <button
              type="button"
              class="ibtn"
              :disabled="exporting"
              :title="t('ui.meeting.panel.exportHint')"
              :aria-label="t('ui.meeting.panel.export')"
              :aria-expanded="menu === 'export'"
              @click="menu = menu === 'export' ? '' : 'export'"
            >
              <Loader2 v-if="exporting" :size="16" class="spin" /><Download v-else :size="16" />
            </button>
            <div v-if="menu === 'export'" class="menu right" role="menu">
              <button type="button" role="menuitem" class="mi" @click="exportAs('docx')"><FileText :size="14" /> {{ t('ui.meeting.panel.exportWord') }}</button>
              <button type="button" role="menuitem" class="mi" @click="exportAs('txt')"><FileText :size="14" /> {{ t('ui.meeting.panel.exportTxt') }}</button>
            </div>
          </div>
          <button
            v-if="!editing"
            type="button"
            class="ibtn"
            :disabled="!!detail.live"
            :title="detail.live ? t('ui.meeting.panel.liveNoEdit') : t('ui.meeting.panel.edit')"
            @click="startEdit"
          >
            <NotebookPen :size="16" />
          </button>
          <button v-else type="button" class="done" :disabled="saving" :title="t('ui.meeting.panel.done')" @click="finishEdit">
            <Loader2 v-if="saving" :size="14" class="spin" /><Check v-else :size="15" /> {{ t('ui.meeting.panel.done') }}
          </button>
        </div>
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
          <div v-if="!editing" class="tools">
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
          <template v-if="editing">
            <div class="toolbar" role="toolbar" :aria-label="t('ui.meeting.panel.toolbar')">
              <button type="button" class="tool" :title="t('ui.meeting.panel.undo')" @mousedown.prevent @click="exec('undo')"><Undo2 :size="15" /></button>
              <button type="button" class="tool" :title="t('ui.meeting.panel.redo')" @mousedown.prevent @click="exec('redo')"><Redo2 :size="15" /></button>
              <span class="sep" />
              <div class="dd">
                <button type="button" class="tool wide" :aria-expanded="menu === 'block'" @mousedown.prevent @click="menu = menu === 'block' ? '' : 'block'">
                  {{ blockLabel }} <ChevronDown :size="13" />
                </button>
                <div v-if="menu === 'block'" class="menu" role="menu">
                  <button
                    v-for="b in BLOCKS"
                    :key="b.tag"
                    type="button"
                    role="menuitem"
                    :class="['mi', b.tag, { on: block === b.tag }]"
                    @mousedown.prevent
                    @click="exec('formatBlock', b.tag)"
                  >
                    {{ t(`ui.meeting.panel.${b.key}`) }}
                  </button>
                </div>
              </div>
              <div class="dd">
                <button type="button" class="tool wide" :title="t('ui.meeting.panel.list')" :aria-expanded="menu === 'list'" @mousedown.prevent @click="menu = menu === 'list' ? '' : 'list'">
                  <List :size="15" /> <ChevronDown :size="13" />
                </button>
                <div v-if="menu === 'list'" class="menu" role="menu">
                  <button type="button" role="menuitem" class="mi" @mousedown.prevent @click="exec('insertUnorderedList')">
                    <List :size="14" /> {{ t('ui.meeting.panel.bullets') }}
                  </button>
                  <button type="button" role="menuitem" class="mi" @mousedown.prevent @click="exec('insertOrderedList')">
                    <ListOrdered :size="14" /> {{ t('ui.meeting.panel.numbers') }}
                  </button>
                </div>
              </div>
              <button type="button" class="tool" :title="t('ui.meeting.panel.quote')" @mousedown.prevent @click="exec('formatBlock', 'blockquote')"><Quote :size="15" /></button>
              <span class="sep" />
              <button type="button" class="tool" :title="t('ui.meeting.panel.bold')" @mousedown.prevent @click="exec('bold')"><Bold :size="15" /></button>
              <button type="button" class="tool" :title="t('ui.meeting.panel.italic')" @mousedown.prevent @click="exec('italic')"><Italic :size="15" /></button>
              <button type="button" class="tool" :title="t('ui.meeting.panel.strike')" @mousedown.prevent @click="exec('strikeThrough')"><Strikethrough :size="15" /></button>
            </div>
            <div
              ref="editor"
              class="prose editor"
              contenteditable="true"
              spellcheck="false"
              :aria-label="t('ui.meeting.panel.summary')"
              @input="onEditorInput"
              @paste="onPaste"
            />
          </template>
          <template v-else-if="summaryText">
            <p v-if="detail.summary?.trim()" class="edited">
              <span>{{ t('ui.meeting.panel.edited') }}</span>
              <button type="button" class="link" @click="restoreAi">{{ t('ui.meeting.panel.restoreAi') }}</button>
            </p>
            <div class="prose md" v-html="summaryHtml" />
          </template>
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
          <textarea
            v-if="editing"
            v-model="notesDraft"
            class="notes-edit"
            :placeholder="t('ui.meeting.panel.notesPlaceholder')"
            :aria-label="t('ui.meeting.notes')"
          />
          <template v-else>
            <p v-if="!detail.notes.trim() && !detail.attachments?.length" class="hint">{{ t('ui.meeting.panel.noNotes') }}</p>
            <pre v-else-if="detail.notes.trim()" class="notes">{{ detail.notes }}</pre>
          </template>
          <div v-if="detail.attachments?.length" class="files">
            <div v-for="a in detail.attachments" :key="a.name" class="file">
              <button type="button" class="file-main" :title="t('ui.meeting.panel.openAttachment')" @click="openAttachment(a.path)">
                <span class="file-icon"><FileText :size="18" /></span>
                <span class="file-text">
                  <span class="file-name" :title="a.name">{{ a.name }}</span>
                  <small>{{ t('ui.meeting.panel.uploaded') }} · {{ fileSize(a.size) }}</small>
                </span>
              </button>
              <button v-if="editing" type="button" class="ibtn small" :title="t('ui.meeting.panel.removeAttachment')" @click="detachFromMeeting(a.name)">
                <X :size="14" />
              </button>
            </div>
          </div>
          <template v-if="editing">
            <button type="button" class="attach" @click="attachToMeeting"><Paperclip :size="14" /> {{ t('ui.meeting.panel.addAttachment') }}</button>
            <small class="hint inline">{{ t('ui.meeting.panel.attachHint') }}</small>
          </template>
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
.title-row {
  display: flex;
  align-items: center;
  gap: 4px;
  min-width: 0;
}
.title-row strong {
  min-width: 0;
}
.title-input {
  flex: 1;
  min-width: 0;
  height: 28px;
  padding: 0 8px;
  border: 1px solid var(--indigo);
  border-radius: 7px;
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-md);
  font-weight: 600;
}
.spacer {
  flex: 1;
}
.ibtn {
  display: grid;
  place-items: center;
  flex: none;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  color: var(--ink-soft);
}
.ibtn.small {
  width: 22px;
  height: 22px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.ibtn:hover:not(:disabled) {
  background: var(--hover);
  color: var(--ink);
}
.ibtn:disabled {
  opacity: 0.45;
  cursor: default;
}
.done {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  height: 28px;
  padding: 0 10px;
  border-radius: 8px;
  background: var(--indigo);
  color: #fff;
  font-size: var(--t-sm);
}
.done:hover:not(:disabled) {
  filter: brightness(1.08);
}
.toolbar {
  position: sticky;
  top: -8px;
  z-index: 2;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 2px;
  margin: -8px -12px 8px;
  padding: 6px 10px;
  padding-top: 8px;
  border-bottom: 1px solid var(--line);
  background: var(--cloth);
}
.tool {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 2px;
  min-width: 28px;
  height: 28px;
  padding: 0 4px;
  border-radius: 7px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.tool.wide {
  padding: 0 6px;
}
.tool:hover {
  background: var(--hover);
  color: var(--ink);
}
.sep {
  width: 1px;
  height: 16px;
  margin: 0 4px;
  background: var(--line);
}
.dd {
  position: relative;
}
.menu {
  position: absolute;
  top: 32px;
  left: 0;
  z-index: 5;
  display: flex;
  flex-direction: column;
  min-width: 130px;
  padding: 4px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth);
  box-shadow: 0 8px 24px rgb(0 0 0 / 0.12);
}
.menu.right {
  left: auto;
  right: 0;
  min-width: 150px;
}
.mi {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 6px 10px;
  border-radius: 7px;
  text-align: left;
  font-size: var(--t-sm);
  color: var(--ink);
}
.mi:hover,
.mi.on {
  background: var(--hover);
}
.mi.h1 {
  font-size: var(--t-lg, 17px);
  font-weight: 650;
}
.mi.h2 {
  font-size: var(--t-md);
  font-weight: 650;
}
.mi.h3 {
  font-weight: 650;
}
.editor :deep(pre) {
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  font-size: var(--t-xs);
}
.editor {
  min-height: 240px;
  padding: 4px 2px;
  outline: none;
}
.editor :deep(blockquote),
.prose :deep(blockquote) {
  margin: 8px 0;
  padding-left: 10px;
  border-left: 3px solid var(--line);
  color: var(--ink-soft);
}
.editor :deep(h1) {
  font-size: var(--t-lg, 17px);
}
.edited {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0 0 6px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.link {
  color: var(--indigo);
  font-size: var(--t-xs);
}
.link:hover {
  text-decoration: underline;
}
.notes-edit {
  width: 100%;
  min-height: 180px;
  padding: 8px 10px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth);
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
  line-height: 1.65;
  resize: vertical;
}
.notes-edit:focus {
  outline: none;
  border-color: var(--indigo);
}
.files {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-top: 10px;
}
.file {
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 6px 8px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth-sunk);
}
.file-main {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  min-width: 0;
  text-align: left;
}
.file-icon {
  display: grid;
  place-items: center;
  flex: none;
  width: 32px;
  height: 32px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--indigo) 12%, transparent);
  color: var(--indigo);
}
.file-text {
  display: flex;
  flex-direction: column;
  min-width: 0;
}
.file-name {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: var(--t-sm);
  color: var(--ink);
}
.file-text small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.attach {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  margin: 10px 0 4px;
  height: 30px;
  padding: 0 12px;
  border: 1px dashed var(--line);
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.attach:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
.attach + .hint {
  display: block;
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
:root[data-theme='dark'] .who.remote {
  color: #34d399;
}
:root[data-theme='dark'] .who.n1 {
  color: #fb923c;
}
:root[data-theme='dark'] .who.n2 {
  color: #a78bfa;
}
</style>
