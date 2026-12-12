<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch, watchEffect } from 'vue'
import { useI18n } from 'vue-i18n'
import { FilePlus2 } from '@lucide/vue'
import Sidebar from './components/Sidebar.vue'
import TopBar from './components/TopBar.vue'
import Home from './components/Home.vue'
import SearchPalette from './features/search/SearchPalette.vue'
import FindBar from './components/FindBar.vue'
import { closeFind, findUi, openFind } from './findInChat'
import MeetingPage from './features/meeting/MeetingPage.vue'
import VoiceOverlay from './features/voice/VoiceOverlay.vue'
import { voice } from './features/voice/store'
import { openSearch, searchUi } from './features/search/store'
import SkillsPage from './components/SkillsPage.vue'
import ConnectorsPage from './components/ConnectorsPage.vue'
import MemoryDialog from './components/MemoryDialog.vue'
import ResizeEdges from './components/ResizeEdges.vue'
import UsageDialog from './components/UsageDialog.vue'
import CommandInfoDialog from './components/CommandInfoDialog.vue'
import FeedbackDialog from './components/FeedbackDialog.vue'
import SchedulesPage from './components/SchedulesPage.vue'
import MessageList from './components/MessageList.vue'
import Composer from './components/Composer.vue'
import UpdateBar from './components/UpdateBar.vue'
import RightPanel from './components/RightPanel.vue'
import TraceDialog from './components/TraceDialog.vue'
import ExpertTaskDialog from './components/ExpertTaskDialog.vue'
import TextViewDialog from './components/TextViewDialog.vue'
import ImageViewer from './components/ImageViewer.vue'
import SettingsDialog from './components/SettingsDialog.vue'
import LibraryPage from './components/LibraryPage.vue'
import ExpertsPage from './components/ExpertsPage.vue'
import TeamsPage from './features/teams/TeamsPage.vue'
import NoticesPage from './features/notices/NoticesPage.vue'
import NoticePopup from './features/notices/NoticePopup.vue'
import TeamBar from './features/teams/TeamBar.vue'
import TasksPage from './components/TasksPage.vue'
import GroupCard from './components/GroupCard.vue'
import PluginsPage from './components/PluginsPage.vue'
import ChangesDialog from './components/ChangesDialog.vue'
import SideChatPanel from './components/SideChatPanel.vue'
import ExpertAvatar from './components/ExpertAvatar.vue'
import ExpertDetail from './components/ExpertDetail.vue'
import BrandLoader from './components/BrandLoader.vue'
import { uploadDropped } from './library'
import CodeWorkspace from './features/code/CodeWorkspace.vue'
import AgentTabs from './features/code/AgentTabs.vue'
import ProjectsPage from './features/projects/ProjectsPage.vue'
// 「我的」页面、存为我的模板（features/assets，IT 没开时不出现）
import AssetsPage from './features/assets/AssetsPage.vue'
import SaveTemplateDialog from './features/assets/SaveTemplateDialog.vue'
import { assets } from './features/assets/store'
// 演示一遍，AI 学会（features/demo，IT 没开时不出现）
import DemoPage from './features/demo/DemoPage.vue'
import SharesPage from './features/share/SharesPage.vue'
import ShareLayer from './features/share/ShareLayer.vue'
import IdeWelcome from './features/code/IdeWelcome.vue'
import { ide, ideActive, ideWelcome, toggleExplorer } from './features/code/store'
import IdeStatusBar from './features/code/IdeStatusBar.vue'
import { safeMode } from './render/useRichBlocks'
import { closeFilesViewer, convFiles } from './conversationFiles'
import QuickOpen from './components/QuickOpen.vue'
import { closeTab, openPanel, panels, panelWanted, sideChatDocked, togglePanel } from './panels'
import { quickOpen } from './quickOpen'
import {
  addFiles,
  backTrace,
  closePreview,
  current,
  regenerate,
  draftMode,
  currentExpert,
  currentState,
  expertWithdrawn,
  init,
  newConversation,
  openConversation,
  openPreview,
  setFontScale,
  state,
  stepFontScale,
  toggleMaximize,
  toggleSideChat,
  stop,
  toast, openSchedules, openSkills, rightPanelWide,
} from './store'
import { loadShortcuts, registerShortcut, startShortcuts } from './shortcuts'

const { t } = useI18n()
const composer = ref<InstanceType<typeof Composer>>()
const home = ref<InstanceType<typeof Home>>()
const sidebarHidden = ref(false)

/**
 * 侧栏收起时把它浮出来看一眼（参照 WorkBuddy）：鼠标移到左上角的侧栏按钮上就出来，移进浮出来的侧栏里保持，
 * 移开一会儿收回；点了里面的菜单也收回。不改变「收起」的状态。
 */
const peeking = ref(false)
let peekTimer = 0
function peekSidebar(on: boolean) {
  clearTimeout(peekTimer)
  if (on) peeking.value = true
  else peekTimer = window.setTimeout(() => (peeking.value = false), 220)
}
const width = ref(window.innerWidth)
const drawer = ref(false)
const dragging = ref(0)
const ready = ref(false)
const initError = ref('')
const reload = () => window.location.reload()

// 侧边栏宽度调整
const SIDEBAR_MIN = 240
const SIDEBAR_MAX = 330
const SIDEBAR_DEFAULT = 272
const sidebarWidth = ref(parseInt(localStorage.getItem('flyknit-sidebar-w') || String(SIDEBAR_DEFAULT)))
const resizingSidebar = ref(false)

function startSidebarResize(e: MouseEvent) {
  if (e.button !== 0) return
  e.preventDefault()
  resizingSidebar.value = true
  document.addEventListener('mousemove', onSidebarResize)
  document.addEventListener('mouseup', stopSidebarResize)
}
function onSidebarResize(e: MouseEvent) {
  if (!resizingSidebar.value) return
  const newWidth = Math.min(SIDEBAR_MAX, Math.max(SIDEBAR_MIN, e.clientX))
  sidebarWidth.value = newWidth
}
function stopSidebarResize() {
  resizingSidebar.value = false
  document.removeEventListener('mousemove', onSidebarResize)
  document.removeEventListener('mouseup', stopSidebarResize)
  localStorage.setItem('flyknit-sidebar-w', String(sidebarWidth.value))
}

/** 窄窗口（迷你模式）：侧栏改为抽屉 */
const narrow = computed(() => width.value < 760)

/**
 * 侧面板（components/RightPanel.vue + panels.ts）：打开了预览、活动或员工用「+」/ 快捷键开过标签就显示；
 * 有计划（窗口够宽）、AI 浏览器、后台命令、文档、团队、纪要时自动显示（员工关掉后不再自动弹）。
 */
const showRight = computed(() => state.view === 'chat' && !!current.value && !narrow.value && panelWanted.value)
watchEffect(() => {
  panels.shown = showRight.value && !ideActive.value
})
/** 面板停在下面：聊天区和面板上下排 */
const dockBottom = computed(() => showRight.value && !ideActive.value && !state.rightMax && panels.dock === 'bottom')
/** 有当前对话时显示对话视图，否则显示新任务首页 */
/**
 * 还没说过话的空任务（编码模式里新开的、带着工作区建好的）回到普通界面时：显示和首页一样的布局，不留一大片空白。
 * 首页的输入框发出去就发到这个任务里（send 用的是 currentId），不会再多出一个空任务；选模式也改的是这个任务。
 * 专家、团队任务有自己的界面，不算。
 */
const blankConversation = computed(() => {
  const c = current.value
  if (!c || ideActive.value || c.expertId || c.teamId) return false
  const s = state.byId[c.id]
  if (!s || !s.loaded || s.busy || s.draft) return false
  return s.messages.length === 0 && (c.messageCount ?? 0) === 0
})
const inConversation = computed(() => current.value !== null && !blankConversation.value)
// 首页的模式按钮、示例看的是 draftMode.mode：对上这个空任务的模式
watch(blankConversation, (blank) => {
  const c = current.value
  if (!blank || !c) return
  draftMode.mode = c.mode
  if (c.translateTo) draftMode.translateTo = c.translateTo
})

/** 
 * 响应式布局：当预览区域打开且聊天区域太窄时，自动收起侧边栏
 * 聊天区域最小宽度 = 400px，低于此值自动收起侧边栏
 */
const CHAT_MIN_WIDTH = 400
const autoCollapseSidebar = computed(() => {
  if (narrow.value) return false // 窄窗口模式下不自动收起（已经是抽屉模式）
  // 编码模式（AI IDE）：左边项目栏 + 编辑器 + 对话，主侧栏收起腾地方
  if (ideActive.value && inConversation.value) return true
  if (!showRight.value || state.rightMax) return false
  // 计算聊天区域宽度 = 窗口宽度 - 侧边栏宽度 - 右侧面板宽度（预览、文稿、分屏用宽的那个，其余标签用窄的那个）
  const panel = rightPanelWide(state.rightTab, state.rightLayout.split) ? state.previewWidth : state.panelWidth
  const chatWidth = width.value - sidebarWidth.value - panel
  return chatWidth < CHAT_MIN_WIDTH
})

/**
 * 把命令表里的 id 接到实际动作上。
 * 加一条快捷键时在这里补一行即可——按键本身、冲突检测、改键界面都已经是现成的。
 */
function wireShortcuts() {
  registerShortcut('conversation.new', () => void newConversation())
  registerShortcut('conversation.prev', () => moveConversation(-1))
  registerShortcut('conversation.next', () => moveConversation(1))
  // 这四个以前在命令表里有、改键界面也能改，但没接到动作上，按了没反应（Windows、Mac 都是）
  // 重命名、删除走侧栏 / 标题栏现成的流程：删除照样先弹确认框
  registerShortcut('conversation.rename', () => {
    if (state.view === 'chat' && current.value) window.dispatchEvent(new CustomEvent('flyknit:rename-current'))
  })
  registerShortcut('conversation.delete', () => {
    if (state.view === 'chat' && current.value) window.dispatchEvent(new CustomEvent('flyknit:delete-current', { detail: current.value.id }))
  })
  registerShortcut('chat.search', () => {
    if (state.view === 'chat' && current.value) openFind()
  })
  registerShortcut('chat.regenerate', () => {
    if (state.view === 'chat' && current.value) void regenerate()
  })
  registerShortcut('chat.stop', () => {
    if (findUi.open) closeFind()
    else if (state.imageView) state.imageView = null
    else if (convFiles.viewing) closeFilesViewer()
    else if (state.settingsOpen) state.settingsOpen = false
    else if (state.trace) backTrace()
    else if (state.subtaskDetail) state.subtaskDetail = null
    else if (state.preview) closePreview()
    // 主区域的页面（连接器详情之类）先关自己的：Esc 是这个全局快捷键，事件到不了页面里
    else if (!window.dispatchEvent(new CustomEvent('flyknit:escape', { cancelable: true }))) return
    // 不在对话页面时不停任务：看不见的那个对话不该被一个 Esc 停掉
    else if (state.view === 'chat' && currentState.value?.busy) void stop()
  })
  registerShortcut('chat.focusInput', () => composer.value?.focusInput())
  // 编码模式里 Ctrl+B 收起 / 打开文件目录（主侧栏在编码模式里本来就收着，和 VS Code 一样）；其他时候切换主侧栏
  registerShortcut('sidebar.toggle', () => (ideActive.value && inConversation.value ? toggleExplorer() : toggleSidebar()))
  registerShortcut('preview.toggle', togglePreview)
  registerShortcut('font.increase', () => stepFontScale(1))
  registerShortcut('font.decrease', () => stepFontScale(-1))
  registerShortcut('font.reset', () => void setFontScale(1))
  registerShortcut('search.open', openSearch)
  registerShortcut('settings.open', () => (state.settingsOpen = true))
  registerShortcut('skills.open', openSkills)
  registerShortcut('memory.open', () => (state.memoryOpen = true))
  registerShortcut('schedules.open', openSchedules)
  registerShortcut('usage.open', () => (state.usageOpen = true))
  registerShortcut('window.fullscreen', () => void toggleMaximize())
  // 侧面板（参照 Claude Code）：显示 / 隐藏、直接打开某个标签、展开、转到文件
  const inChat = () => state.view === 'chat' && !!current.value
  registerShortcut('panel.toggle', () => inChat() && togglePanel(showRight.value))
  registerShortcut('panel.activity', () => inChat() && openPanel('session'))
  registerShortcut('panel.changes', () => inChat() && openPanel('changes'))
  registerShortcut('panel.browser', () => inChat() && openPanel('browser'))
  registerShortcut('panel.files', () => inChat() && openPanel('files'))
  registerShortcut('panel.terminal', () => inChat() && openPanel('terminal'))
  // 侧边对话（顺便问一句）：放在面板里时关掉那个标签，否则在输入框上面打开 / 收起
  registerShortcut('panel.sideChat', () => {
    if (!inChat() || current.value?.mode === 'translate') return
    if (sideChatDocked.value) closeTab('sidechat')
    else toggleSideChat()
  })
  registerShortcut('panel.expand', () => {
    if (!inChat()) return
    if (!showRight.value) togglePanel(false)
    state.rightMax = !state.rightMax
  })
  registerShortcut('files.goto', () => inChat() && quickOpen.open())
}

/** 上一个 / 下一个任务 */
function moveConversation(step: number) {
  const list = state.conversations
  if (list.length === 0) return
  const i = list.findIndex((c) => c.id === state.currentId)
  const next = list[Math.min(Math.max((i < 0 ? 0 : i) + step, 0), list.length - 1)]
  if (next) void openConversation(next.id)
}

/** 右侧分屏：有内容就收起，没有就打开最近一次任务产出的第一个可预览文件 */
function togglePreview() {
  if (state.preview) {
    closePreview()
    return
  }
  const messages = currentState.value?.messages ?? []
  for (let i = messages.length - 1; i >= 0; i--) {
    const file = (messages[i].outputs ?? []).find((f) => f.previewable && f.exists)
    if (file) {
      void openPreview(file)
      return
    }
  }
}

function toggleSidebar() {
  if (narrow.value) {
    drawer.value = !drawer.value
  } else {
    // 如果侧边栏被自动收起（因为预览区域占用空间），点击展开时关闭预览区域
    if (autoCollapseSidebar.value && !sidebarHidden.value) {
      closePreview()
    } else {
      sidebarHidden.value = !sidebarHidden.value
    }
  }
}

/** 连接器详情里点了「试试这样用」的例子：回到对话，放进输入框，用户看一眼再发 */
async function useExample(text: string) {
  state.view = 'chat'
  await nextTick() // 输入框要等对话区域重新挂上
  if (inConversation.value) composer.value?.fill(text)
  else home.value?.fill(text)
}

async function useSkill(name: string) {
  state.view = 'chat'
  await nextTick()
  if (inConversation.value) composer.value?.useSkill(name)
  else home.value?.useSkill(name)
}

const onResize = () => (width.value = window.innerWidth)

function onKey(e: KeyboardEvent) {
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'n') {
    e.preventDefault()
    newConversation()
    window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
  }
  if (e.key === 'Escape' && drawer.value) drawer.value = false
}

// 拖拽文件到窗口任意位置
function hasFiles(e: DragEvent) {
  return [...(e.dataTransfer?.types ?? [])].includes('Files')
}
function onDragEnter(e: DragEvent) {
  if (hasFiles(e)) dragging.value++
}
function onDragLeave(e: DragEvent) {
  if (hasFiles(e)) dragging.value = Math.max(0, dragging.value - 1)
}
function onDrop(e: DragEvent) {
  e.preventDefault()
  dragging.value = 0
  const files = [...(e.dataTransfer?.files ?? [])]
  // 在资料库页面拖进来的文件放进资料库，其他时候作为附件
  if (state.view === 'library') void uploadDropped(files)
  else void addFiles(files)
}

onMounted(async () => {
  if (safeMode) toast(t('ui.render.recovered'))
  window.addEventListener('resize', onResize)
  window.addEventListener('keydown', onKey)
  try {
    await init()
    wireShortcuts()
    await loadShortcuts()
    startShortcuts()
    ready.value = true
  } catch (e) {
    initError.value = e instanceof Error ? e.message : String(e)
  }
})
onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  window.removeEventListener('keydown', onKey)
})
</script>

<template>
  <div v-if="initError" class="init-error">
    <strong>FlyknitBuddy</strong>
    <p>{{ initError }}</p>
    <button type="button" class="btn primary" @click="reload">{{ t('ui.common.reload') }}</button>
  </div>
  <div v-else-if="!ready" class="boot">
    <div class="boot-card">
      <BrandLoader size="lg" :text="t('ui.loading.title').replace(/[.…]+$/, '')" :sub="t('ui.loading.subtitle')" />
    </div>
  </div>
  <div
    v-else
    class="shell"
    :class="{ narrow }"
    @dragenter.prevent="onDragEnter"
    @dragover.prevent
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <div v-if="narrow && drawer" class="drawer-scrim" @click="drawer = false" />
    <Sidebar
      v-show="narrow ? drawer : (!sidebarHidden && !autoCollapseSidebar) || peeking"
      class="side"
      :class="{ drawer: narrow, peek: !narrow && peeking && (sidebarHidden || autoCollapseSidebar) }"
      :style="narrow ? undefined : { width: sidebarWidth + 'px' }"
      @navigate="(drawer = false), (peeking = false)"
      @mouseenter="peeking && peekSidebar(true)"
      @mouseleave="peeking && peekSidebar(false)"
    />
    <div
      v-if="!narrow && !sidebarHidden && !autoCollapseSidebar"
      class="sidebar-resizer"
      :class="{ active: resizingSidebar }"
      @mousedown="startSidebarResize"
    />

    <!-- 侧边栏收起（或窄窗口抽屉没打开）时，更新提示浮在左下角 -->
    <UpdateBar v-if="narrow ? !drawer : sidebarHidden || autoCollapseSidebar" floating />
    <main class="main">
      <TopBar :narrow="narrow" :sidebar-hidden="narrow || sidebarHidden || autoCollapseSidebar" @toggle-sidebar="(peeking = false), toggleSidebar()" @peek-sidebar="peekSidebar" />
      <div class="body" :class="{ 'dock-bottom': dockBottom }">
        <LibraryPage v-if="state.view === 'library'" />
        <ExpertsPage v-else-if="state.view === 'experts'" />
        <TeamsPage v-else-if="state.view === 'teams'" />
        <NoticesPage v-else-if="state.view === 'notices'" />
        <TasksPage v-else-if="state.view === 'tasks'" />
        <PluginsPage v-else-if="state.view === 'plugins'" />
        <ConnectorsPage v-else-if="state.view === 'connectors'" @use="useExample" />
        <SkillsPage v-else-if="state.view === 'skills'" @use="useSkill" />
        <SchedulesPage v-else-if="state.view === 'schedules'" />
        <!-- 左侧「项目」（features/projects） -->
        <ProjectsPage v-else-if="state.view === 'projects'" />
        <AssetsPage v-else-if="state.view === 'assets'" />
        <DemoPage v-else-if="state.view === 'demo'" />
        <SharesPage v-else-if="state.view === 'shares'" />
        <!-- 录音纪要（features/meeting） -->
        <MeetingPage v-else-if="state.view === 'meeting'" />
        <div
          v-else-if="inConversation"
          v-show="!(state.rightMax && showRight && !ideActive)"
          class="conversation"
          :class="{ 'ide-agent': ideActive }"
          :style="ideActive ? { width: ide.agentWidth + 'px' } : undefined"
        >
          <!-- 编码模式：右边 AI Agent 顶上的任务标签、新建任务、历史（features/code） -->
          <AgentTabs v-if="ideActive" />
          <!-- 专家对话：顶部标出是哪位专家；专家被下线了说一声 -->
          <!-- 团队对话：顶部团队条（团队名、成员、返回团队列表） -->
          <TeamBar v-if="current?.teamId" />
          <div v-if="current?.expertId" class="expert-bar" :class="{ withdrawn: expertWithdrawn }">
            <template v-if="currentExpert">
              <ExpertAvatar :avatar="currentExpert.avatar" :name="currentExpert.name" :id="currentExpert.id" :size="22" />
              <strong>{{ currentExpert.name }}</strong>
              <span class="badge">{{ t('ui.experts.badge') }}</span>
              <span v-if="currentExpert.readOnly" class="badge muted">{{ t('ui.experts.readOnly') }}</span>
              <span v-if="currentExpert.tagline" class="tagline">{{ currentExpert.tagline }}</span>
            </template>
            <span v-else>{{ t('ui.experts.withdrawn') }}</span>
          </div>
          <!-- 编码模式里还没说话的新任务：欢迎页（标志、新对话、带过来的交接摘要），不留一大片空白 -->
          <IdeWelcome v-if="ideWelcome" @fill="useExample" />
          <MessageList v-else />
          <!-- 一句话拆开的几件事：进度汇总 + 合并确认（docs/c2-router.md 3.3） -->
          <GroupCard />
          <SideChatPanel v-if="state.sideChat.open && !sideChatDocked && current && current.mode !== 'translate'" />
          <Composer ref="composer" />
        </div>
        <Home v-else ref="home" />
        <!-- 编码模式（AI IDE，features/code）：左边项目 / 技能 / MCP / 知识，中间 Monaco，底部终端 / 日志 / Trace；
             右边就是上面的对话（.ide-agent 用 order 排到最右） -->
        <CodeWorkspace v-if="ideActive && inConversation" class="ide-main" @use-skill="useSkill" @use-text="useExample" @insert-text="(x: string) => composer?.appendBlock(x)" />
        <!-- 右侧面板：计划 / 预览 / 改动 / 浏览器 / 会话信息，用标签切换 -->
        <RightPanel v-if="showRight && !ideActive" />
      </div>
      <!-- 编码模式最下面的状态栏（分支、报错个数、语言服务、光标、终端），参照 VS Code -->
      <IdeStatusBar v-if="ideActive && inConversation" />
    </main>

    <div v-if="dragging > 0" class="dropzone" aria-hidden="true">
      <div><FilePlus2 :size="30" /><span>{{ t('input.drop') }}</span></div>
    </div>

    <!-- 专家任务详情在链路弹窗下面：从详情里点「查看执行记录」时链路盖在上面 -->
    <ExpertTaskDialog v-if="state.subtaskDetail" />
    <TextViewDialog v-if="state.textView" :key="state.textView.localPath" />
    <ImageViewer />
    <ChangesDialog v-if="state.changesView" />
    <TraceDialog v-if="state.trace" />
    <SettingsDialog v-if="state.settingsOpen" />
    <!-- 搜索面板（features/search，Ctrl+K） -->
    <SearchPalette v-if="searchUi.open" />
    <FindBar />
    <QuickOpen v-if="quickOpen.visible" />
    <NoticePopup />
    <!-- 语音对话（features/voice，Ctrl+Alt+V） -->
    <VoiceOverlay v-if="voice.open" />
    <ShareLayer />
    <MemoryDialog v-if="state.memoryOpen" />
    <UsageDialog v-if="state.usageOpen" />
    <CommandInfoDialog v-if="state.commandInfo" />
    <FeedbackDialog v-if="state.feedbackOpen" :prefill="state.feedbackPrefill" @close="state.feedbackOpen = false" />
    <ExpertDetail v-if="state.expertDetail" />
    <SaveTemplateDialog v-if="assets.saving" />
    <div v-if="state.toast" class="toast" role="status">{{ state.toast }}</div>
    <ResizeEdges />
  </div>
</template>

<style scoped>
.init-error {
  display: grid;
  place-content: center;
  gap: 10px;
  height: 100%;
  text-align: center;
  color: var(--ink-soft);
}
/* 启动卡片：始终浅色，与 index.html / 宿主 WPF 加载卡一致；不跟 data-theme=dark 变字色 */
.boot {
  position: fixed;
  inset: 0;
  display: grid;
  place-items: center;
  background: #f4f6f9;
  color: #1f2330;
  color-scheme: light;
}
.boot-card {
  width: 380px;
  max-width: calc(100vw - 32px);
  padding: 32px 36px;
  border-radius: 16px;
  border: 1px solid #e6e8ee;
  background: #fff;
  box-shadow: 0 12px 32px -10px rgba(27, 36, 64, 0.18);
  text-align: center;
  color: #1f2330;
}
.shell {
  display: flex;
  height: 100%;
  position: relative;
}
.side {
  width: var(--sidebar-w);
  flex: none;
}
.sidebar-resizer {
  position: relative;
  flex: none;
  width: 4px;
  margin-left: -2px;
  cursor: col-resize;
  z-index: 10;
}
.sidebar-resizer::after {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  left: 1px;
  width: 2px;
  background: transparent;
  transition: background 0.15s;
}
.sidebar-resizer:hover::after,
.sidebar-resizer.active::after {
  background: var(--indigo);
}
.side.drawer {
  position: absolute;
  z-index: 40;
  top: 0;
  bottom: 0;
  left: 0;
  box-shadow: var(--shadow-pop);
  animation: slide 180ms ease-out;
}
/* 收起时浮出来看一眼：盖在内容上面，圆角卡片（参照 WorkBuddy） */
.side.peek {
  position: absolute;
  z-index: 45;
  top: 48px;
  bottom: 10px;
  left: 8px;
  height: auto;
  overflow: hidden;
  border: 1px solid var(--line);
  border-radius: 14px;
  box-shadow: var(--shadow-pop);
  animation: slide 160ms ease-out;
}
.drawer-scrim {
  position: absolute;
  inset: 0;
  z-index: 39;
  background: color-mix(in srgb, var(--ink) 20%, transparent);
}
.main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
}
.body {
  flex: 1;
  min-height: 0;
  display: flex;
}
/* 侧面板停在下面：聊天区在上、面板在下 */
.body.dock-bottom {
  flex-direction: column;
}
.conversation {
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
/* 编码模式：对话放到最右边，固定宽度（拖动 IDE 右边缘调） */
.conversation.ide-agent {
  flex: none;
  order: 2;
  min-width: 320px;
  background: var(--loom);
}
.ide-main {
  order: 1;
}
.expert-bar {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  margin: 0 auto;
  width: 100%;
  max-width: var(--column);
  padding: 8px 24px 4px;
  font-size: var(--t-sm);
}
.expert-bar strong {
  flex: none;
  font-weight: 600;
}
.expert-bar .badge {
  flex: none;
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: var(--t-xs);
}
.expert-bar .badge.muted {
  background: var(--chip);
  color: var(--ink-soft);
}
.expert-bar .tagline {
  min-width: 0;
  overflow: hidden;
  color: var(--ink-faint);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.expert-bar.withdrawn {
  color: var(--amber);
}

.dropzone {
  position: absolute;
  inset: 10px;
  z-index: 70;
  display: grid;
  place-items: center;
  border: 2px dashed var(--indigo);
  border-radius: var(--r-lg);
  background: color-mix(in srgb, var(--indigo-wash) 88%, transparent);
  pointer-events: none;
}
.dropzone div {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 10px;
  color: var(--indigo);
  font-weight: 600;
  font-size: var(--t-lg);
}
.toast {
  position: absolute;
  left: 50%;
  bottom: 96px;
  z-index: 80;
  transform: translateX(-50%);
  max-width: min(520px, calc(100% - 32px));
  padding: 10px 16px;
  border-radius: var(--r-md);
  background: var(--ink);
  color: var(--loom);
  font-size: var(--t-sm);
  box-shadow: var(--shadow-pop);
}
@keyframes slide {
  from {
    transform: translateX(-24px);
    opacity: 0;
  }
}
</style>
