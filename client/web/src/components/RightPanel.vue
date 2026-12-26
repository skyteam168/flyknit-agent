<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  Activity,
  AudioLines,
  Check,
  Eye,
  FilePen,
  Files,
  FileText,
  FolderTree,
  Globe,
  Info,
  ListChecks,
  Maximize2,
  MessageCircleQuestion,
  Minimize2,
  PanelBottom,
  PanelLeft,
  PanelRight,
  Plus,
  Rows2,
  SquareTerminal,
  Users,
  X,
} from '@lucide/vue'
import { closeRightPanel, MainMinWidth, rightPanelWide, setPanelWidth, setPreviewWidth, setRightRatio, setRightSplit, setRightTab2, state } from '../store'
import RightPaneBody from './RightPaneBody.vue'
import { panelWindow } from '../windowMode'
import { bridge } from '../bridge'
import Popover from './Popover.vue'
import { backgroundCount } from '../background'
import { displayKeys, keysFor } from '../shortcuts'
import { changeCount, closeTab, OpenableTabs, openPanel, panelActions, panels, panelTabs, tabBadge, setBottomHeight, setDock, tabAvailable, tabLabelKey, panelTabDef, type BuiltinPanelTab, type PanelDock, type PanelTab } from '../panels'

/**
 * 侧面板（参照 Claude Code 的面板）：文档、计划、预览、更改、浏览器、终端、文件、产出、侧边对话、后台任务、活动放在同一块地方，用标签切换。
 * - 有内容的标签自动出现；「+」可以随时打开任意一个（没内容时显示空状态）；每个标签都能单独关掉。
 * - 整块面板可以停在右边、下面或左边（「移动到」），可以铺满聊天区（展开），可以上下分成两格同时看两个标签。
 * - 只有一格时各标签保持自己的宽度；分屏、铺满时整块面板统一宽度；停在下面时拖上边缘调高度。
 */
const { t } = useI18n()

const icons: Record<BuiltinPanelTab, unknown> = {
  team: Users,
  meeting: AudioLines,
  document: FileText,
  plan: ListChecks,
  preview: Eye,
  changes: FilePen,
  browser: Globe,
  terminal: SquareTerminal,
  files: FolderTree,
  outputs: Files,
  sidechat: MessageCircleQuestion,
  background: Activity,
  session: Info,
}
function iconOf(tab: PanelTab): unknown {
  return panelTabDef(tab)?.icon ?? icons[tab as BuiltinPanelTab] ?? Info
}
/** 「+」菜单里每一项对应的快捷键命令（Core Settings/Shortcuts.cs） */
const shortcutOf: Partial<Record<PanelTab, string>> = {
  changes: 'panel.changes',
  browser: 'panel.browser',
  files: 'panel.files',
  terminal: 'panel.terminal',
  sidechat: 'panel.sideChat',
  session: 'panel.activity',
}

/** 标签状态的说明（屏幕阅读器读；panels.ts tabBadge） */
function badgeLabel(tab: PanelTab): string {
  const b = tabBadge(tab)
  if (!b) return ''
  if (b.tone === 'run') return t('ui.right.badgeRunning')
  if (b.tone === 'error') return t('ui.right.badgeError')
  return b.text ?? ''
}
const tabs = panelTabs
const active = computed<PanelTab>(() => (tabs.value.includes(state.rightTab as PanelTab) ? (state.rightTab as PanelTab) : tabs.value[0]))

/** 分屏：至少要有两个标签才分得开 */
const split = computed(() => state.rightLayout.split && tabs.value.length > 1)
/** 下面一格能选的标签：上面正在看的除外（同一个面板不同时开两份） */
const tabs2 = computed(() => tabs.value.filter((x) => x !== active.value))
const active2 = computed<PanelTab>(() => (tabs2.value.includes(state.rightTab2 as PanelTab) ? (state.rightTab2 as PanelTab) : tabs2.value[0] ?? 'session'))

// 新出现计划、打开了预览时自动切过去（只在面板本来没选中有效标签时）
watch(
  () => tabs.value.join(),
  () => {
    if (!tabs.value.includes(state.rightTab as PanelTab)) state.rightTab = tabs.value[0]
  },
)

/** 上面一格点了下面正在显示的标签：两格对调 */
function pickTop(tab: PanelTab) {
  if (split.value && tab === active2.value) setRightTab2(active.value)
  state.rightTab = tab
}

function toggleSplit() {
  setRightSplit(!state.rightLayout.split)
}

const addMenu = ref<InstanceType<typeof Popover>>()
function add(tab: PanelTab) {
  addMenu.value?.close()
  openPanel(tab)
}

const layoutMenu = ref<InstanceType<typeof Popover>>()
const docks: { dock: PanelDock; icon: unknown }[] = [
  { dock: 'left', icon: PanelLeft },
  { dock: 'right', icon: PanelRight },
  { dock: 'bottom', icon: PanelBottom },
]
function moveTo(dock: PanelDock) {
  layoutMenu.value?.close()
  setDock(dock)
}
function toggleMax() {
  layoutMenu.value?.close()
  state.rightMax = !state.rightMax
}

const bottom = computed(() => panels.dock === 'bottom')

// ---------- 上下两格之间的横条：拖动调高度 ----------
const panes = ref<HTMLElement>()
const draggingRow = ref(false)
function startRow(e: PointerEvent) {
  draggingRow.value = true
  ;(e.currentTarget as HTMLElement).setPointerCapture(e.pointerId)
  e.preventDefault()
}
function onRow(e: PointerEvent) {
  const box = panes.value?.getBoundingClientRect()
  if (draggingRow.value && box && box.height > 0) setRightRatio((e.clientY - box.top) / box.height)
}
function endRow(e: PointerEvent) {
  draggingRow.value = false
  ;(e.currentTarget as HTMLElement).releasePointerCapture?.(e.pointerId)
}
function onRowKey(e: KeyboardEvent) {
  if (e.key === 'ArrowUp') setRightRatio(state.rightLayout.ratio - 0.05)
  else if (e.key === 'ArrowDown') setRightRatio(state.rightLayout.ratio + 0.05)
}

// ---------- 面板边缘：停在右边拖左边缘、停在左边拖右边缘调宽度；停在下面拖上边缘调高度 ----------
/** 宽度一律由面板自己管：各标签内容再长也不会把面板撑宽，每个标签都能拖 */
const wide = computed(() => rightPanelWide(active.value, split.value))
const width = computed(() => (wide.value ? state.previewWidth : state.panelWidth))
function setWidth(px: number) {
  if (wide.value) setPreviewWidth(px)
  else setPanelWidth(px)
}
const draggingEdge = ref(false)
function startEdge(e: PointerEvent) {
  draggingEdge.value = true
  ;(e.currentTarget as HTMLElement).setPointerCapture(e.pointerId)
  e.preventDefault()
}
/** 拖到多宽为止：面板所在这一行的宽度减去给主区留的最小宽度（再宽主区就挤变形了） */
function edgeMax(el: HTMLElement) {
  const row = el.closest('.right')?.parentElement?.getBoundingClientRect().width ?? window.innerWidth
  return row - MainMinWidth
}
function onEdge(e: PointerEvent) {
  if (!draggingEdge.value) return
  const el = e.currentTarget as HTMLElement
  if (bottom.value) setBottomHeight(window.innerHeight - e.clientY)
  else if (panels.dock === 'left') {
    const box = el.parentElement?.getBoundingClientRect()
    setWidth(Math.min(e.clientX - (box?.left ?? 0), edgeMax(el)))
  } else setWidth(Math.min(window.innerWidth - e.clientX, edgeMax(el)))
}
function endEdge(e: PointerEvent) {
  draggingEdge.value = false
  ;(e.currentTarget as HTMLElement).releasePointerCapture?.(e.pointerId)
}
function onEdgeKey(e: KeyboardEvent) {
  if (bottom.value) {
    if (e.key === 'ArrowUp') setBottomHeight(panels.bottomHeight + 32)
    else if (e.key === 'ArrowDown') setBottomHeight(panels.bottomHeight - 32)
    return
  }
  const grow = panels.dock === 'left' ? 'ArrowRight' : 'ArrowLeft'
  const shrink = panels.dock === 'left' ? 'ArrowLeft' : 'ArrowRight'
  if (e.key === grow) setWidth(Math.min(width.value + 32, edgeMax(e.currentTarget as HTMLElement)))
  else if (e.key === shrink) setWidth(width.value - 32)
}

const size = computed(() => {
  if (state.rightMax) return undefined
  return bottom.value ? { height: panels.bottomHeight + 'px' } : { width: width.value + 'px', '--main-min': MainMinWidth + 'px' }
})
</script>

<template>
  <div
    class="right sized"
    :class="[`dock-${panels.dock}`, { max: state.rightMax, dragging: draggingEdge }]"
    :style="size"
    :aria-label="t('ui.right.title')"
  >
    <div
      v-if="!state.rightMax"
      class="edge-grip"
      :class="{ dragging: draggingEdge }"
      role="separator"
      :aria-orientation="bottom ? 'horizontal' : 'vertical'"
      tabindex="0"
      :aria-label="t('ui.preview.resize')"
      @pointerdown="startEdge"
      @pointermove="onEdge"
      @pointerup="endEdge"
      @pointercancel="endEdge"
      @keydown="onEdgeKey"
    />
    <nav class="tabs">
      <div class="tab-list" role="tablist">
        <div
          v-for="tab in tabs"
          :key="tab"
          class="tab"
          :class="{ on: tab === active, below: split && tab === active2 }"
        >
          <button type="button" role="tab" class="tab-main" :aria-selected="tab === active" :title="t(tabLabelKey(tab))" @click="pickTop(tab)">
            <component :is="iconOf(tab)" :size="14" />
            <span>{{ t(tabLabelKey(tab)) }}</span>
            <span v-if="tab === 'background' && backgroundCount" class="num">{{ backgroundCount }}</span>
            <span v-else-if="tabBadge(tab)" class="badge-mark" :class="tabBadge(tab)!.tone" :aria-label="badgeLabel(tab)">{{ tabBadge(tab)!.text }}</span>
          </button>
          <button type="button" class="tab-x" :title="t('ui.right.closeTab')" :aria-label="t('ui.right.closeTab')" @click.stop="closeTab(tab)">
            <X :size="11" />
          </button>
        </div>
      </div>
      <!-- 新建标签：随时打开任意一个面板 -->
      <Popover ref="addMenu" placement="down" align="start" :width="250">
        <template #trigger="{ toggle }">
          <button type="button" class="act add" :title="t('ui.right.newTab')" :aria-label="t('ui.right.newTab')" @click="toggle">
            <Plus :size="15" />
          </button>
        </template>
        <div class="menu">
          <button
            v-for="tab in OpenableTabs"
            :key="tab"
            type="button"
            class="item"
            :disabled="!tabAvailable(tab)"
            @click="add(tab)"
          >
            <component :is="iconOf(tab)" :size="15" />
            <span class="label">{{ t(tabLabelKey(tab)) }}</span>
            <span v-if="tab === 'changes' && changeCount" class="badge">{{ t('ui.right.changedFiles', { n: changeCount }) }}</span>
            <span v-if="shortcutOf[tab] && keysFor(shortcutOf[tab]!)" class="keys">{{ displayKeys(keysFor(shortcutOf[tab]!)) }}</span>
          </button>
        </div>
      </Popover>
      <span class="spacer" />
      <!-- 功能模块登记的顶栏按钮（跟随 AI、活动、分享……，panels.ts registerPanelAction） -->
      <component :is="a.component" v-for="a in panelActions" :key="a.id" />
      <button
        v-if="tabs.length > 1"
        type="button"
        class="act"
        :class="{ on: split }"
        :title="t(split ? 'ui.right.unsplit' : 'ui.right.split')"
        :aria-pressed="split"
        @click="toggleSplit"
      >
        <Rows2 :size="14" />
      </button>
      <!-- 移动到：右边 / 下面 / 左边；展开（铺满聊天区） -->
      <Popover v-if="!panelWindow" ref="layoutMenu" placement="down" align="end" :width="220">
        <template #trigger="{ toggle }">
          <button type="button" class="act" :class="{ on: state.rightMax }" :title="t('ui.right.layout')" :aria-label="t('ui.right.layout')" @click="toggle">
            <Minimize2 v-if="state.rightMax" :size="14" />
            <Maximize2 v-else :size="14" />
          </button>
        </template>
        <div class="menu">
          <p class="menu-title">{{ t('ui.right.moveTo') }}</p>
          <div class="docks">
            <button
              v-for="d in docks"
              :key="d.dock"
              type="button"
              class="dock"
              :class="{ on: panels.dock === d.dock }"
              :title="t(`ui.right.dock.${d.dock}`)"
              :aria-label="t(`ui.right.dock.${d.dock}`)"
              :aria-pressed="panels.dock === d.dock"
              @click="moveTo(d.dock)"
            >
              <component :is="d.icon" :size="16" />
            </button>
          </div>
          <hr />
          <button type="button" class="item" @click="toggleMax">
            <Minimize2 v-if="state.rightMax" :size="15" />
            <Maximize2 v-else :size="15" />
            <span class="label">{{ t(state.rightMax ? 'ui.right.restore' : 'ui.right.maximize') }}</span>
            <Check v-if="state.rightMax" :size="13" />
            <span v-if="keysFor('panel.expand')" class="keys">{{ displayKeys(keysFor('panel.expand')) }}</span>
          </button>
        </div>
      </Popover>
      <!-- 拆出去的面板窗口（task.md B5）：这个按钮是「放回主窗口」 -->
      <button
        v-if="panelWindow"
        type="button"
        class="act"
        :title="t('ui.panelWindow.attach')"
        :aria-label="t('ui.panelWindow.attach')"
        @click="bridge.closePanelWindow().catch(() => undefined)"
      >
        <X :size="14" />
      </button>
      <button v-else type="button" class="act" :title="t('ui.right.close')" :aria-label="t('ui.right.close')" @click="closeRightPanel">
        <X :size="14" />
      </button>
    </nav>

    <div v-if="!split" class="pane only">
      <RightPaneBody :tab="active" />
    </div>
    <div v-else ref="panes" class="panes">
      <div class="pane" :style="{ flexBasis: state.rightLayout.ratio * 100 + '%' }">
        <RightPaneBody :tab="active" />
      </div>
      <div
        class="row-grip"
        :class="{ dragging: draggingRow }"
        role="separator"
        aria-orientation="horizontal"
        tabindex="0"
        :aria-label="t('ui.right.resizePanes')"
        @pointerdown="startRow"
        @pointermove="onRow"
        @pointerup="endRow"
        @pointercancel="endRow"
        @keydown="onRowKey"
      />
      <nav class="tabs sub">
        <div class="tab-list" role="tablist" :aria-label="t('ui.right.lowerPane')">
          <button
            v-for="tab in tabs2"
            :key="tab"
            type="button"
            role="tab"
            class="tab tab-main"
            :class="{ on: tab === active2 }"
            :aria-selected="tab === active2"
            :title="t(tabLabelKey(tab))"
            @click="setRightTab2(tab)"
          >
            <component :is="iconOf(tab)" :size="14" />
            <span>{{ t(tabLabelKey(tab)) }}</span>
            <span v-if="tab === 'background' && backgroundCount" class="num">{{ backgroundCount }}</span>
            <span v-else-if="tabBadge(tab)" class="badge-mark" :class="tabBadge(tab)!.tone" :aria-label="badgeLabel(tab)">{{ tabBadge(tab)!.text }}</span>
          </button>
        </div>
        <span class="spacer" />
        <button type="button" class="act" :title="t('ui.right.closePane')" @click="setRightSplit(false)">
          <X :size="14" />
        </button>
      </nav>
      <div class="pane" :style="{ flexBasis: (1 - state.rightLayout.ratio) * 100 + '%' }">
        <RightPaneBody :tab="active2" />
      </div>
    </div>
  </div>
</template>

<style scoped>
.right {
  position: relative;
  display: flex;
  flex: none;
  flex-direction: column;
  min-height: 0;
  max-width: 70vw;
  /* 内容再长也只在面板里换行、滚动，不把面板撑宽 */
  min-width: 0;
}
/* 拖动时面板里的预览（iframe、WebView）别抢鼠标 */
.right.dragging :deep(iframe),
.right.dragging :deep(webview) {
  pointer-events: none;
}
.right.sized {
  min-width: 320px;
  /* 停在左右两边：给主区留够宽（--main-min），窗口缩小时面板跟着让，不挤首页 / 聊天区 */
  max-width: min(70vw, calc(100% - var(--main-min, 560px)));
  border-left: 1px solid var(--line);
  background: var(--cloth);
}
.right.dock-left {
  order: -1;
  border-left: 0;
  border-right: 1px solid var(--line);
}
.right.dock-bottom {
  min-width: 0;
  max-width: none;
  min-height: 160px;
  max-height: 75vh;
  border-left: 0;
  border-top: 1px solid var(--line);
}
.right.max {
  flex: 1;
  max-width: none;
  max-height: none;
}
.tabs {
  display: flex;
  flex: none;
  align-items: center;
  gap: 2px;
  padding: 6px 6px 0;
  border-bottom: 1px solid var(--line);
  background: var(--loom);
}
.tabs.sub {
  padding-top: 4px;
}
.tab-list {
  display: flex;
  flex: 0 1 auto;
  min-width: 0;
  gap: 2px;
  overflow-x: auto;
  scrollbar-width: none;
}
.tab {
  position: relative;
  display: inline-flex;
  flex: none;
  align-items: center;
  border-bottom: 2px solid transparent;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
}
.tab-main {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 5px 4px 7px 9px;
  color: inherit;
  font-size: var(--t-xs);
}
.tabs.sub .tab-main {
  padding-right: 9px;
}
.tab-x {
  display: grid;
  place-items: center;
  width: 16px;
  height: 16px;
  margin: 0 4px 2px 0;
  border-radius: 4px;
  color: var(--ink-faint);
  opacity: 0;
}
.tab:hover .tab-x,
.tab.on .tab-x,
.tab-x:focus-visible {
  opacity: 1;
}
.tab-x:hover {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.tab:hover {
  color: var(--ink-soft);
}
.tab.on {
  border-bottom-color: var(--indigo);
  color: var(--ink);
}
/* 在下面一格里显示着的标签：淡淡标一下 */
.tab.below {
  border-bottom-color: var(--line-strong, var(--line));
}
.num {
  padding: 0 5px;
  border-radius: 999px;
  background: var(--indigo);
  color: #fff;
  font-size: 10px;
  line-height: 15px;
}
.badge-mark {
  min-width: 15px;
  padding: 0 5px;
  border-radius: 999px;
  background: var(--cloth-sunk);
  color: var(--ink-soft);
  font-size: 10px;
  font-variant-numeric: tabular-nums;
  line-height: 15px;
  text-align: center;
}
.badge-mark.done {
  background: var(--thread-wash);
  color: var(--thread);
}
/* 只有状态没有数字：一个小圆点（在跑的会呼吸） */
.badge-mark.run:empty,
.badge-mark.error:empty {
  min-width: 0;
  width: 7px;
  height: 7px;
  padding: 0;
}
.badge-mark.run {
  background: var(--thread-wash);
  color: var(--thread);
}
.badge-mark.run:empty {
  background: var(--thread);
  animation: badge-pulse 1.2s ease-in-out infinite;
}
.badge-mark.error {
  background: var(--red-wash);
  color: var(--red);
}
.badge-mark.error:empty {
  background: var(--red);
}
@keyframes badge-pulse {
  50% {
    opacity: 0.35;
  }
}
@media (prefers-reduced-motion: reduce) {
  .badge-mark.run:empty {
    animation: none;
  }
}
.spacer {
  flex: 1;
}
.act {
  display: grid;
  flex: none;
  place-items: center;
  width: 24px;
  height: 24px;
  margin-bottom: 4px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.act:hover,
.act.on {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.act.add {
  margin-left: 2px;
}
.menu {
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.menu-title {
  margin: 2px 8px 6px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.menu hr {
  margin: 6px 4px;
  border: 0;
  border-top: 1px solid var(--line);
}
.item {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 8px;
  border-radius: var(--r-sm);
  color: var(--ink);
  font-size: var(--t-sm);
  text-align: left;
}
.item:hover:not(:disabled) {
  background: var(--cloth-sunk);
}
.item:disabled {
  opacity: 0.45;
  cursor: default;
}
.item .label {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.badge {
  color: var(--indigo);
  font-size: var(--t-xs);
}
.keys {
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
}
.docks {
  display: flex;
  gap: 6px;
  padding: 0 6px;
}
.dock {
  display: grid;
  place-items: center;
  width: 36px;
  height: 30px;
  border: 1px solid var(--line);
  border-radius: var(--r-sm);
  color: var(--ink-soft);
}
.dock:hover {
  background: var(--cloth-sunk);
}
.dock.on {
  border-color: var(--indigo);
  color: var(--indigo);
}
.pane {
  display: flex;
  min-height: 0;
}
.pane.only {
  flex: 1;
}
.panes {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-height: 0;
}
.panes .pane {
  flex-grow: 1;
  flex-shrink: 1;
  overflow: hidden;
}
/* 各标签不再用自己的宽度，统一撑满面板；它们自己的拖拽条交给面板（边缘那一条） */
.sized :deep(.body) {
  width: auto !important;
  max-width: none !important;
  min-width: 0 !important;
  border-left: 0 !important;
}
.sized :deep(.grip) {
  display: none;
}
.edge-grip {
  position: absolute;
  z-index: 3;
  top: 0;
  bottom: 0;
  left: -3px;
  width: 6px;
  cursor: col-resize;
}
.dock-left .edge-grip {
  left: auto;
  right: -3px;
}
.dock-bottom .edge-grip {
  top: -3px;
  bottom: auto;
  left: 0;
  right: 0;
  width: auto;
  height: 6px;
  cursor: row-resize;
}
.row-grip {
  flex: none;
  height: 6px;
  margin: -3px 0;
  z-index: 2;
  cursor: row-resize;
}
.edge-grip:hover,
.edge-grip.dragging,
.row-grip:hover,
.row-grip.dragging,
.edge-grip:focus-visible,
.row-grip:focus-visible {
  background: var(--indigo);
  opacity: 0.35;
  outline: none;
}
</style>
