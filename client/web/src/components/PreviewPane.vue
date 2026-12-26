<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import BrandLoader from './BrandLoader.vue'
import { Check, Code2, Copy, Download, ExternalLink, FileCode, FolderOpen, FolderTree, ListTree, PenLine, X } from '@lucide/vue'
import { renderMarkdown } from '../markdown'
import { closePreview, current as currentConv, launchFile, openDocument, revealFile, setPreviewWidth, state, toast } from '../store'
import { bridge } from '../bridge'
import { useRichBlocks } from '../render/useRichBlocks'
import PdfView from './PdfView.vue'
import { encodeBlockCode, hasBlockRenderer } from '../render/blocks'
import HtmlFrame from './HtmlFrame.vue'
import SlideView from './SlideView.vue'
import { highlightCode } from '../highlight'
import Popover from './Popover.vue'
import FilesTab from './FilesTab.vue'
import OutlineRail from './OutlineRail.vue'
import { closePreviewTab, previewTabs, switchPreviewTab } from '../previewTabs'

// 右侧分屏：按宿主给的 kind 渲染，不在这里二次判断扩展名
// 编码模式里放在编辑器右边（CodeWorkspace），传 openInEditor：文本类文件可以转到编辑器里改，代替文档画布（编码模式不显示画布）
const props = defineProps<{ ide?: boolean; openInEditor?: (path: string) => void }>()
const { t } = useI18n()

const preview = computed(() => state.preview)
const doc = computed(() => state.preview?.doc ?? null)
const activeSection = ref(0)
/** 视频 / 音频放不了（编码 WebView2 不支持，比如 H.265 的 mov）：改成「用默认应用打开」 */
const mediaFailed = ref(false)

watch(
  () => state.preview?.file.path,
  () => {
    activeSection.value = 0
    mediaFailed.value = false
  },
)

const sections = computed(() => doc.value?.sections ?? [])
/** Markdown 文稿可以转到文档画布里直接改 */
const editable = computed(() => !props.ide && !!currentConv.value && /\.(md|markdown)$/i.test(state.preview?.file.path ?? ''))
const toEditor = computed(() => !!props.openInEditor && ['text', 'markdown', 'html', 'diagram'].includes(doc.value?.kind ?? ''))
const current = computed(() => sections.value[activeSection.value] ?? null)

// 流程图源码（.mmd / .dot）直接渲染成图，渲染不了再退回源码
const body = ref<HTMLElement>()
const diagramLang = computed(() => doc.value?.language ?? '')
const canDrawDiagram = computed(() => doc.value?.kind === 'diagram' && hasBlockRenderer(diagramLang.value))
const diagramHtml = computed(() =>
  canDrawDiagram.value
    ? `<pre class="rich-block" data-lang="${diagramLang.value}" data-code="${encodeBlockCode(doc.value?.text ?? '')}"></pre>`
    : '',
)

// 代码和网页源码按宿主给的语言高亮
const codeHtml = computed(() => highlightCode(doc.value?.text ?? '', doc.value?.language))

// markdown 里也可能有图表和流程图（比如 Word 转出来的，或者 .md 产出文件）
useRichBlocks(body, () => [state.preview?.file.path, doc.value?.kind, doc.value?.text?.length])

// ---------- 路径：在工作区里的显示相对路径（task.md B2） ----------
const shownPath = computed(() => {
  const p = state.preview?.file.path ?? ''
  const ws = (currentConv.value?.workspace ?? '').replace(/[\\/]+$/, '')
  if (ws && p.toLowerCase().startsWith(ws.toLowerCase()) && /[\\/]/.test(p.charAt(ws.length))) return p.slice(ws.length + 1)
  return p
})

// ---------- 大纲：按标题跳（Markdown、Word 转出来的文稿） ----------
interface OutlineItem {
  level: number
  text: string
  el: HTMLElement
}
const outline = ref<OutlineItem[]>([])
function collectOutline() {
  const root = body.value?.querySelector('.prose')
  outline.value = root
    ? [...root.querySelectorAll<HTMLElement>('h1, h2, h3, h4')]
        .map((el) => ({ level: Number(el.tagName.slice(1)), text: (el.textContent ?? '').trim(), el }))
        .filter((x) => x.text)
    : []
}
watch(
  () => [state.preview?.file.path, doc.value?.kind, doc.value?.text, state.preview?.loading],
  () => void nextTick(collectOutline),
  { immediate: true },
)
/** 大纲最浅一级（有的文稿从 h2 开始），缩进按它算 */
const outlineTop = computed(() => Math.min(...outline.value.map((x) => x.level), 6))
const outlineMenu = ref<InstanceType<typeof Popover>>()
function jump(item: OutlineItem) {
  outlineMenu.value?.close()
  item.el.scrollIntoView({ behavior: 'smooth', block: 'start' })
}

// ---------- 文件树并排（有工作区的办事对话；编码模式左边已经有文件树） ----------
const TreeKey = 'flyknit.preview.tree'
const treeOpen = ref(localStorage.getItem(TreeKey) === '1')
const canTree = computed(() => !props.ide && currentConv.value?.mode === 'agent' && !!currentConv.value.workspace)
function toggleTree() {
  treeOpen.value = !treeOpen.value
  localStorage.setItem(TreeKey, treeOpen.value ? '1' : '0')
}

// ---------- 预览 / 源码切换、复制、下载（task.md B4） ----------
/** 看源码：Markdown、流程图源码（网页自带「源码」切换，不在这里） */
const showSource = ref(false)
const canSource = computed(() => ['markdown', 'diagram'].includes(doc.value?.kind ?? '') && !!doc.value?.text)
watch(() => state.preview?.file.path, () => (showSource.value = false))
// 切到源码时排版后的标题不在了，细线导航跟着收起；切回来再收集
watch(showSource, () => void nextTick(collectOutline))
const sourceHtml = computed(() => highlightCode(doc.value?.text ?? '', doc.value?.kind === 'markdown' ? 'markdown' : doc.value?.language))

const copied = ref(false)
let copiedTimer: ReturnType<typeof setTimeout> | undefined
/** 复制：有文字内容（文本、Markdown、代码、网页源码）复制内容，否则复制文件路径 */
async function copyContent() {
  const text = doc.value?.text
  const value = text || state.preview?.file.path || ''
  if (!value) return
  try {
    await navigator.clipboard.writeText(value)
    copied.value = true
    clearTimeout(copiedTimer)
    copiedTimer = setTimeout(() => (copied.value = false), 1500)
    toast(t(text ? 'ui.preview.copiedText' : 'ui.preview.copiedPath'))
  } catch {
    toast(t('ui.preview.copyFailed'))
  }
}

/** 下载：在保存框里选位置复制一份（原文件不动） */
async function saveCopy() {
  const f = state.preview?.file
  if (!f) return
  try {
    const r = await bridge.saveFileCopy(f.path)
    if (r.ok) toast(t('ui.preview.saved', { path: r.path }))
    else if (!r.cancelled) toast(r.message || t('ui.preview.saveFailed'))
  } catch (e) {
    toast(String(e))
  }
}

// ---------- 拖拽调整宽度 ----------
const dragging = ref(false)
const pane = ref<HTMLElement>()

function startDrag(e: PointerEvent) {
  dragging.value = true
  const target = e.currentTarget as HTMLElement
  target.setPointerCapture(e.pointerId)
  e.preventDefault()
}

function onDrag(e: PointerEvent) {
  if (!dragging.value) return
  // 宽度 = 分屏右边缘到鼠标的距离（普通界面右边缘就是窗口边；编码模式右边还有对话区）
  setPreviewWidth((pane.value?.getBoundingClientRect().right ?? window.innerWidth) - e.clientX)
}

function endDrag(e: PointerEvent) {
  dragging.value = false
  ;(e.currentTarget as HTMLElement).releasePointerCapture?.(e.pointerId)
}

function onKeyResize(e: KeyboardEvent) {
  if (e.key === 'ArrowLeft') setPreviewWidth(state.previewWidth + 32)
  else if (e.key === 'ArrowRight') setPreviewWidth(state.previewWidth - 32)
}
</script>

<template>
  <aside v-if="preview" ref="pane" class="preview" :style="{ width: state.previewWidth + 'px' }">
    <div
      class="grip"
      :class="{ dragging }"
      role="separator"
      aria-orientation="vertical"
      tabindex="0"
      :aria-label="t('ui.preview.resize')"
      @pointerdown="startDrag"
      @pointermove="onDrag"
      @pointerup="endDrag"
      @pointercancel="endDrag"
      @keydown="onKeyResize"
    />

    <!-- 一次开多个文件：打开过的排成标签 -->
    <div v-if="previewTabs.files.length > 1" class="file-tabs" role="tablist">
      <div v-for="f in previewTabs.files" :key="f.path" class="file-tab" :class="{ on: f.path === preview.file.path }" :title="f.path">
        <button type="button" role="tab" :aria-selected="f.path === preview.file.path" class="file-tab-main" @click="switchPreviewTab(f)">{{ f.name }}</button>
        <button type="button" class="file-tab-x" :title="t('ui.preview.closeTab')" :aria-label="t('ui.preview.closeTab')" @click="closePreviewTab(f.path)"><X :size="11" /></button>
      </div>
    </div>

    <header>
      <button v-if="canTree" type="button" class="ico" :class="{ on: treeOpen }" :aria-pressed="treeOpen" :title="t(treeOpen ? 'ui.preview.hideTree' : 'ui.preview.showTree')" @click="toggleTree">
        <FolderTree :size="15" />
      </button>
      <span class="title">
        <span class="name" :title="preview.file.path">{{ preview.file.name }}</span>
        <span v-if="shownPath !== preview.file.name" class="path" :title="preview.file.path">{{ shownPath }}</span>
      </span>
      <Popover v-if="outline.length > 1" ref="outlineMenu" placement="down" align="end" :width="280">
        <template #trigger="{ toggle }">
          <button type="button" class="ico" :title="t('ui.preview.outline')" :aria-label="t('ui.preview.outline')" @click="toggle">
            <ListTree :size="15" />
          </button>
        </template>
        <div class="outline">
          <button
            v-for="(o, i) in outline"
            :key="i"
            type="button"
            class="outline-item"
            :class="`lv${o.level - outlineTop}`"
            :style="{ paddingLeft: 10 + (o.level - outlineTop) * 14 + 'px' }"
            @click="jump(o)"
          >
            {{ o.text }}
          </button>
        </div>
      </Popover>
      <button v-if="editable" type="button" class="ico" :title="t('ui.doc.openInCanvas')" @click="openDocument(currentConv!.id, preview.file.path)">
        <PenLine :size="15" />
      </button>
      <button v-if="toEditor" type="button" class="ico" :title="t('ui.preview.openInEditor')" @click="props.openInEditor!(preview.file.path)">
        <Code2 :size="15" />
      </button>
      <button v-if="canSource" type="button" class="ico" :class="{ on: showSource }" :aria-pressed="showSource" :title="t(showSource ? 'ui.preview.showRendered' : 'ui.preview.showSource')" @click="showSource = !showSource">
        <FileCode :size="15" />
      </button>
      <button type="button" class="ico" :title="t(doc?.text ? 'ui.preview.copyText' : 'ui.preview.copyPath')" @click="copyContent">
        <component :is="copied ? Check : Copy" :size="15" />
      </button>
      <button type="button" class="ico" :title="t('ui.preview.download')" @click="saveCopy">
        <Download :size="15" />
      </button>
      <button type="button" class="ico" :title="t('ui.outputs.openWithDefault')" @click="launchFile(preview.file)">
        <ExternalLink :size="15" />
      </button>
      <button type="button" class="ico" :title="t('ui.outputs.reveal')" @click="revealFile(preview.file)">
        <FolderOpen :size="15" />
      </button>
      <button type="button" class="ico" :title="t('ui.preview.close')" @click="closePreview()">
        <X :size="15" />
      </button>
    </header>

    <div class="split">
    <FilesTab v-if="canTree && treeOpen" compact :active-path="preview.file.path" class="tree" />
    <div class="col">
    <nav v-if="sections.length > 1 && doc?.kind !== 'slides'" class="tabs">
      <button
        v-for="(s, i) in sections"
        :key="i"
        type="button"
        :class="{ on: i === activeSection }"
        @click="activeSection = i"
      >
        {{ s.title }}
      </button>
    </nav>

    <div class="body-wrap">
    <!-- 文章节点导航：标题够多（3 个以上）才显示细线 -->
    <OutlineRail v-if="outline.length > 2 && !preview.loading" :items="outline" :container="body" />
    <div ref="body" class="body" :class="{ railed: outline.length > 2 && !preview.loading }">
      <BrandLoader v-if="preview.loading" class="loader" :text="t('ui.preview.loading').replace(/[.…]+$/, '')" />

      <template v-else-if="doc">
        <p v-if="doc.notice" class="notice">{{ doc.notice }}</p>

        <!-- 看源码（Markdown、流程图源码） -->
        <pre v-if="showSource && canSource" class="code"><code class="hljs" v-html="sourceHtml" /></pre>

        <img v-else-if="doc.kind === 'image'" :src="doc.dataUrl ?? ''" :alt="preview.file.name" class="image" />

        <div v-else-if="(doc.kind === 'video' || doc.kind === 'audio') && mediaFailed" class="fallback">
          <p>{{ t('ui.preview.mediaError') }}</p>
          <button type="button" class="open" @click="launchFile(preview.file)">
            <ExternalLink :size="15" /> {{ t('ui.outputs.openWithDefault') }}
          </button>
        </div>
        <video
          v-else-if="doc.kind === 'video'"
          :key="doc.url ?? ''"
          :src="doc.url ?? ''"
          controls
          preload="metadata"
          class="video"
          @error="mediaFailed = true"
        />
        <audio
          v-else-if="doc.kind === 'audio'"
          :key="doc.url ?? ''"
          :src="doc.url ?? ''"
          controls
          preload="metadata"
          class="audio"
          @error="mediaFailed = true"
        />

        <PdfView v-else-if="doc.kind === 'pdf'" :src="doc.dataUrl || doc.url || ''" :name="preview.file.name" class="pdf" />

        <div v-else-if="doc.kind === 'markdown'" class="prose" v-html="renderMarkdown(doc.text ?? '')" />

        <pre v-else-if="doc.kind === 'text'" class="code"><code class="hljs" v-html="codeHtml" /></pre>

        <HtmlFrame v-else-if="doc.kind === 'html'" :key="preview.file.path" :html="doc.text ?? ''" :title="preview.file.name">
          <template #source><pre class="code"><code class="hljs" v-html="codeHtml" /></pre></template>
        </HtmlFrame>

        <div v-else-if="canDrawDiagram" class="diagram" v-html="diagramHtml" />

        <pre v-else-if="doc.kind === 'diagram'" class="code"><code>{{ doc.text }}</code></pre>

        <SlideView v-else-if="doc.kind === 'slides'" v-model="activeSection" :sections="sections" :aspect="doc.aspect" :images="doc.images" />

        <div v-else-if="doc.kind === 'sections'" class="sections">
          <article v-if="current">
            <h3>{{ current.title }}</h3>
            <p v-if="current.text" class="text">{{ current.text }}</p>
            <p v-else class="hint">{{ t('ui.preview.emptySection') }}</p>
          </article>
        </div>

        <div v-else-if="doc.kind === 'table' || doc.kind === 'listing'" class="tableWrap">
          <table v-if="current?.rows?.length">
            <tbody>
              <tr v-for="(row, ri) in current.rows" :key="ri">
                <td v-for="(cell, ci) in row" :key="ci" :class="{ head: ri === 0 }">{{ cell }}</td>
              </tr>
            </tbody>
          </table>
          <p v-else class="hint">{{ t('ui.preview.emptySection') }}</p>
        </div>

        <div v-else class="fallback">
          <p>{{ doc.error ?? t('ui.preview.unsupported') }}</p>
          <button type="button" class="open" @click="launchFile(preview.file)">
            <ExternalLink :size="15" /> {{ t('ui.outputs.openWithDefault') }}
          </button>
        </div>
      </template>

      <p v-else class="hint">{{ preview.error || t('ui.preview.unsupported') }}</p>
    </div>
    </div>
    </div>
    </div>
  </aside>
</template>

<style scoped>
.preview {
  position: relative;
  display: flex;
  flex: none;
  flex-direction: column;
  min-width: 0;
  border-left: 1px solid var(--line);
  background: var(--cloth);
}
.grip {
  position: absolute;
  top: 0;
  left: -3px;
  bottom: 0;
  z-index: 5;
  width: 7px;
  cursor: col-resize;
  touch-action: none;
}
.grip:hover::after,
.grip.dragging::after,
.grip:focus-visible::after {
  position: absolute;
  top: 0;
  bottom: 0;
  left: 3px;
  width: 1px;
  background: var(--indigo);
  content: '';
}
header {
  display: flex;
  gap: 4px;
  align-items: center;
  padding: 10px 12px;
  border-bottom: 1px solid var(--line);
}
.title {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
.path {
  overflow: hidden;
  color: var(--ink-faint);
  font-family: var(--font-code);
  font-size: calc(11.5px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
  direction: rtl;
  text-align: left;
}
.ico.on {
  background: var(--thread-wash);
  color: var(--thread);
}
.file-tabs {
  display: flex;
  gap: 2px;
  overflow-x: auto;
  padding: 6px 8px 0;
  border-bottom: 1px solid var(--line);
  scrollbar-width: thin;
}
.file-tab {
  display: flex;
  flex: none;
  align-items: center;
  max-width: 180px;
  border: 1px solid transparent;
  border-bottom: 0;
  border-radius: 7px 7px 0 0;
  color: var(--ink-soft);
}
.file-tab.on {
  border-color: var(--line);
  background: var(--cloth-sunk);
  color: var(--ink);
}
.file-tab-main {
  overflow: hidden;
  padding: 5px 4px 5px 10px;
  border: 0;
  background: transparent;
  color: inherit;
  font-size: calc(12.5px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
  cursor: pointer;
}
.file-tab-x {
  display: grid;
  place-items: center;
  width: 18px;
  height: 18px;
  margin-right: 4px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-faint);
  cursor: pointer;
}
.file-tab-x:hover {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
  color: var(--ink);
}
.split {
  display: flex;
  flex: 1;
  min-height: 0;
}
.split > .tree {
  width: 220px;
  flex: none;
  border-left: 0;
  border-right: 1px solid var(--line);
}
.col {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
.outline {
  display: flex;
  flex-direction: column;
  max-height: 60vh;
  overflow-y: auto;
  padding: 4px;
}
.outline-item {
  overflow: hidden;
  padding: 6px 10px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink);
  font-size: calc(13px * var(--font-scale));
  text-align: left;
  text-overflow: ellipsis;
  white-space: nowrap;
  cursor: pointer;
}
.outline-item.lv0 {
  font-weight: 600;
}
.outline-item:not(.lv0) {
  color: var(--ink-soft);
}
.outline-item:hover {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.name {
  overflow: hidden;
  font-size: calc(13.5px * var(--font-scale));
  font-weight: 600;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  border: 0;
  border-radius: 7px;
  background: transparent;
  color: var(--ink-soft);
  cursor: pointer;
}
.ico:hover {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
  color: var(--ink);
}
.tabs {
  display: flex;
  gap: 4px;
  overflow-x: auto;
  padding: 8px 10px;
  border-bottom: 1px solid var(--line);
}
.tabs button {
  flex: none;
  max-width: 180px;
  overflow: hidden;
  padding: 4px 10px;
  border: 1px solid transparent;
  border-radius: 999px;
  background: transparent;
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
  cursor: pointer;
}
.tabs button.on {
  border-color: var(--line);
  background: var(--cloth-soft, var(--paper, var(--cloth)));
  color: var(--ink);
}
.body-wrap {
  position: relative;
  display: flex;
  flex: 1;
  flex-direction: column;
  min-height: 0;
}
.body {
  flex: 1;
  overflow: auto;
  padding: 14px;
}
.body.railed {
  padding-left: 36px;
}
.hint,
.notice {
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
}
.notice {
  margin-bottom: 10px;
  padding: 6px 10px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--ink) 5%, transparent);
}
.image {
  max-width: 100%;
  border-radius: 8px;
}
.video {
  display: block;
  width: 100%;
  max-height: calc(100vh - 160px);
  border-radius: 8px;
  background: #000;
}
.audio {
  width: 100%;
  margin-top: 8px;
}
.pdf {
  width: 100%;
  height: calc(100vh - 160px);
  border: 0;
  border-radius: 8px;
}
.code {
  margin: 0;
  overflow-x: auto;
  font-size: calc(12.5px * var(--font-scale));
  line-height: 1.65;
  white-space: pre;
}
.prose {
  font-size: calc(14px * var(--font-scale));
  line-height: 1.75;
}
.prose :deep(h1),
.prose :deep(h2),
.prose :deep(h3) {
  margin: 1.1em 0 0.5em;
}
.prose :deep(table) {
  border-collapse: collapse;
}
.prose :deep(td),
.prose :deep(th) {
  padding: 4px 8px;
  border: 1px solid var(--line);
}
.sections .text {
  font-size: calc(14px * var(--font-scale));
  line-height: 1.8;
  white-space: pre-wrap;
}
.sections h3 {
  margin: 0 0 10px;
  font-size: calc(15px * var(--font-scale));
}
.prose :deep(pre.rich-block),
.diagram :deep(pre.rich-block) {
  display: grid;
  place-items: center;
  margin: 10px 0;
  padding: 10px;
  overflow: auto;
  border: 1px solid var(--line);
  border-radius: var(--r-lg);
  background: var(--cloth);
}
.prose :deep(pre.rich-block.ui-block) {
  display: block;
  padding: 0;
  overflow: visible;
  border: 0;
  background: transparent;
  font-family: inherit;
  white-space: normal;
}
.prose :deep(pre.rich-block svg),
.diagram :deep(pre.rich-block svg) {
  max-width: 100%;
  height: auto;
}
.diagram {
  display: grid;
  place-items: center;
  overflow: auto;
}
.diagram :deep(svg) {
  max-width: 100%;
  height: auto;
}
.tableWrap {
  overflow: auto;
}
table {
  border-collapse: collapse;
  font-size: calc(12.5px * var(--font-scale));
}
td {
  max-width: 320px;
  overflow: hidden;
  padding: 5px 9px;
  border: 1px solid var(--line);
  text-overflow: ellipsis;
  white-space: nowrap;
}
td.head {
  position: sticky;
  top: 0;
  background: var(--cloth-soft, var(--cloth));
  font-weight: 600;
}
.fallback {
  display: flex;
  flex-direction: column;
  gap: 12px;
  align-items: flex-start;
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
}
.open {
  display: inline-flex;
  gap: 6px;
  align-items: center;
  padding: 7px 14px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--cloth);
  color: inherit;
  cursor: pointer;
}
.open:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
</style>
