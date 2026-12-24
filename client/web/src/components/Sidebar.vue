<script setup lang="ts">
import { openSearch as openSearchUi } from '../features/search/store'
import { displayKeys, isMacHost } from '../shortcuts'
import { meeting, openMeeting } from '../features/meeting/store'
import UserMenu from '../features/usermenu/UserMenu.vue'
import { openProjects } from '../features/projects/store'
// 「我的」（features/assets）：IT 打开「个人资产」才显示
import { openAssets } from '../features/assets/store'
// 演示一遍，AI 学会（features/demo）：IT 打开 demonstrations 才显示；正在录时显示红点
import { demo, openDemo } from '../features/demo/store'
import { home } from '../features/home/store'
import { share, unseenCount } from '../features/share/store'
import UpdateBar from './UpdateBar.vue'
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  ArrowLeft,
  BookMarked,
  Clapperboard,
  Brain,
  CalendarClock,
  ChartColumn,
  Check,
  ChevronRight,
  ExternalLink,
  Folder,
  FolderOpen,
  FolderPlus,
  Hand,
  LayoutGrid,
  LibraryBig,
  UsersRound, Users,
  Languages,
  LoaderCircle,
  Clock,
  MessageSquare,
  MessageSquarePlus,
  MoreHorizontal,
  Pencil,
  Pin,
  PinOff,
  Plus,
  Plug,
  Blocks,
  Puzzle,
  RotateCcw,
  Search,
  AudioLines,
  SlidersHorizontal,
  Trash2,
  Share2,
  Wrench,
  X,
  ListChecks,
  FolderKanban,
} from '@lucide/vue'
import KnitMark from './KnitMark.vue'
import ConfirmDialog from './ConfirmDialog.vue'
import ExpertAvatar from './ExpertAvatar.vue'
import Popover from './Popover.vue'
import { openLibrary } from '../library'
import { openTeams } from '../features/teams/store'
import NoticeBell from '../features/notices/NoticeBell.vue'
import NavCustomize from '../features/navmenu/NavCustomize.vue'
import { groupNav, navLayout, navUi, type NavId } from '../features/navmenu/store'
import type { Component } from 'vue'
import { notices } from '../features/notices/store'
import { addWorkspace, deleteConversation, draftMode, moveToWorkspace, newConversation, newConversationIn, openConnectors, openExperts, openPath, openPlugins, openSchedules, openSkills, openTask, openTasks, purgeConversation, refreshList, removeWorkspace, renameConversation, reorderConversations, reorderWorkspaces, restoreConversation, runStatus, selectedWorkspace, state, toast, togglePin } from '../store'

/** 一句话拆开、还没轮到的那几件：侧栏标「排队中」（不在跑、但不是没人管） */
const isQueued = (id: string) => runStatus(id) === 'idle' && !!state.queued[id]
import type { Conversation, Mode } from '../types'

const emit = defineEmits<{ navigate: [] }>()
const { t } = useI18n()

/** 专家对话在列表里用专家头像（专家下线了就回到模式图标） */
const expertOf = (c: Conversation) => (c.expertId ? state.experts.find((e) => e.id === c.expertId) : undefined)

const editingId = ref<string | null>(null)
const editText = ref('')
const menuFor = ref<string | null>(null)
const menuPos = ref({ x: 0, y: 0 })
const confirm = ref<{ id: string; purge: boolean } | null>(null)
const editInput = ref<HTMLInputElement[]>([])
const now = ref(Date.now())
/** 正在跑的任务数：界面上在跑的，和宿主报来的（含钉钉、手机、定时任务）取大的 */
// ---------- 左侧菜单：哪些在一级菜单、哪些收进「更多」由员工自己排（features/navmenu） ----------
interface NavItem {
  icon: Component
  label: string
  on: boolean
  run: () => void
  /** 不显示（比如团队模式没开） */
  hidden?: boolean
  /** 右边的「+」（项目：直接新建） */
  add?: { title: string; run: () => void }
  badge?: { text: string | number; warn?: boolean } | null
}
const navItems = computed<Record<NavId, NavItem>>(() => ({
  experts: {
    icon: UsersRound,
    label: t('ui.nav.experts'),
    on: state.view === 'experts' || (state.view === 'chat' && state.currentId === null && !!draftMode.expertId),
    run: () => openExperts(),
  },
  teams: { icon: Users, label: t('ui.nav.teams'), on: state.view === 'teams', run: () => openTeams(), hidden: !state.app?.teams },
  projects: {
    icon: FolderKanban,
    label: t('ui.nav.projects'),
    on: state.view === 'projects',
    run: () => openProjects(),
    add: { title: t('ui.projects.new'), run: () => openProjects({ create: true }) },
  },
  tasks: {
    icon: ListChecks,
    label: t('ui.nav.taskCenter'),
    on: state.view === 'tasks',
    run: () => openTasks(),
    badge: runningCount.value || state.runs.interrupted.length
      ? { text: runningCount.value || state.runs.interrupted.length, warn: !!state.runs.interrupted.length && !runningCount.value }
      : null,
  },
  library: { icon: LibraryBig, label: t('ui.nav.library'), on: state.view === 'library', run: () => openLibrary() },
  assets: { icon: BookMarked, label: t('ui.nav.assets'), on: state.view === 'assets', run: () => openAssets(), hidden: !home.personalAssets },
  demo: {
    icon: Clapperboard,
    label: t('ui.nav.demo'),
    on: state.view === 'demo',
    run: () => openDemo(),
    hidden: !demo.allowed && demo.phase !== 'recording',
    badge: demo.phase === 'recording' ? { text: '●', warn: true } : null,
  },
  skills: { icon: Puzzle, label: t('ui.nav.skills'), on: state.view === 'skills', run: () => openSkills() },
  connectors: { icon: Plug, label: t('ui.nav.connectors'), on: state.view === 'connectors', run: () => openConnectors() },
  plugins: { icon: Blocks, label: t('ui.nav.plugins'), on: state.view === 'plugins', run: () => openPlugins() },
  schedules: { icon: CalendarClock, label: t('ui.nav.schedules'), on: state.view === 'schedules', run: () => openSchedules() },
  memory: { icon: Brain, label: t('ui.nav.memory'), on: false, run: () => (state.memoryOpen = true) },
  usage: { icon: ChartColumn, label: t('ui.nav.usage'), on: false, run: () => (state.usageOpen = true) },
  trash: { icon: Trash2, label: t('ui.nav.trash'), on: state.showTrash, run: () => void toggleTrash() },
  // 录音纪要（features/meeting）：IT 没开就不显示；正在录时显示一个红点
  meeting: {
    icon: AudioLines,
    label: t('ui.nav.meeting'),
    on: state.view === 'meeting',
    run: () => openMeeting(),
    hidden: !meeting.enabled && !meeting.live,
    badge: meeting.live ? { text: meeting.live.status === 'paused' ? '❚❚' : '●', warn: true } : null,
  },
  // 分享对话（features/share）：IT 没开就不显示；分享给我的里没打开过的显示个数
  shares: {
    icon: Share2,
    label: t('ui.nav.shares'),
    on: state.view === 'shares',
    run: () => (state.view = 'shares'),
    hidden: !share.allowed && !share.inbox.length,
    badge: unseenCount() ? { text: unseenCount() } : null,
  },
}))
const mainNav = computed(() => navLayout.main.filter((id) => !navItems.value[id].hidden))
const moreNav = computed(() => navLayout.more.filter((id) => !navItems.value[id].hidden))
const mainGroups = computed(() => groupNav(mainNav.value))
function runNav(id: NavId) {
  navItems.value[id].run()
  // 打开的是弹窗（记忆、用量）不算离开当前页面；其余的在窄窗口里收起抽屉
  if (id !== 'memory' && id !== 'usage') emit('navigate')
}

const runningCount = computed(() => Math.max(Object.values(state.byId).filter((x) => x.busy).length, state.runs.running.length))
let clock: number | undefined

const modeIcon: Record<Mode, unknown> = { chat: MessageSquare, translate: Languages, agent: Wrench }
const filters: ('all' | Mode)[] = ['all', 'agent', 'chat', 'translate']

let searchTimer: number | undefined
watch(
  () => state.query,
  () => {
    clearTimeout(searchTimer)
    searchTimer = window.setTimeout(refreshList, 200)
  },
)

// ---------- 视图选项：分组、排序、折叠（记在本机） ----------
const VIEW_KEY = 'flyknit-sidebar-view'
function readView() {
  try {
    const v = JSON.parse(localStorage.getItem(VIEW_KEY) || '{}')
    return {
      group: v.group === 'flat' ? 'flat' : 'workspace',
      sort: v.sort === 'manual' ? 'manual' : 'recent',
      collapsed: Array.isArray(v.collapsed) ? (v.collapsed as string[]) : [],
    }
  } catch {
    return { group: 'workspace', sort: 'recent', collapsed: [] as string[] }
  }
}
const view = reactive(readView() as { group: 'workspace' | 'flat'; sort: 'manual' | 'recent'; collapsed: string[] })
watch(view, () => {
  try {
    localStorage.setItem(VIEW_KEY, JSON.stringify(view))
  } catch {
    /* 存不了就只在这次有效 */
  }
})

const keyOf = (path: string) => path.toLowerCase()
const isCollapsed = (path: string) => view.collapsed.includes(keyOf(path))
function toggleGroup(path: string) {
  const k = keyOf(path)
  const i = view.collapsed.indexOf(k)
  if (i >= 0) view.collapsed.splice(i, 1)
  else view.collapsed.push(k)
}

const defaultPath = computed(() => state.workspaces.find((w) => w.isDefault)?.path ?? state.app?.defaultWorkspace ?? '')
/** 没记工作区的老对话算在默认工作区里 */
const workspaceOf = (c: Conversation) => c.workspace || defaultPath.value
const baseName = (path: string) => path.split(/[\\/]/).filter(Boolean).pop() || path

const visible = computed(() => state.conversations.filter((c) => state.filter === 'all' || c.mode === state.filter))

function sortItems(list: Conversation[]) {
  const time = (c: Conversation) => new Date(c.updatedAt).getTime()
  return [...list].sort((a, b) => {
    if (a.pinned !== b.pinned) return a.pinned ? -1 : 1
    if (view.sort === 'manual') {
      // 没拖过的（新对话）排在拖过的前面
      const ao = a.sortOrder ?? -1
      const bo = b.sortOrder ?? -1
      if (ao !== bo) return ao - bo
    }
    return time(b) - time(a)
  })
}

interface Group {
  path: string
  name: string
  exists: boolean
  isDefault: boolean
  items: Conversation[]
  latest: number
}

const groups = computed<Group[]>(() => {
  const map = new Map<string, Group>()
  for (const w of state.workspaces) map.set(keyOf(w.path), { ...w, items: [], latest: 0 })
  for (const c of visible.value) {
    const path = workspaceOf(c)
    let g = map.get(keyOf(path))
    if (!g) {
      // 工作区已从列表里移除，但还有对话在那里：照样分一组
      g = { path, name: baseName(path), exists: true, isDefault: false, items: [], latest: 0 }
      map.set(keyOf(path), g)
    }
    g.items.push(c)
    g.latest = Math.max(g.latest, new Date(c.updatedAt).getTime())
  }
  let list = [...map.values()].map((g) => ({ ...g, items: sortItems(g.items) }))
  // 搜索时只留有结果的组
  if (state.query) list = list.filter((g) => g.items.length > 0)
  if (view.sort === 'recent') list.sort((a, b) => b.latest - a.latest)
  return list
})

const flatItems = computed(() => sortItems(visible.value))
const isSelected = (path: string) => keyOf(path) === keyOf(selectedWorkspace.value || '')

// 打开某个对话时，它所在的组自动展开
watch(
  () => state.currentId,
  (id) => {
    const c = state.conversations.find((x) => x.id === id)
    if (!c) return
    const i = view.collapsed.indexOf(keyOf(workspaceOf(c)))
    if (i >= 0) view.collapsed.splice(i, 1)
  },
)

// ---------- 搜索（点放大镜才出来） ----------
const searching = ref(!!state.query)
const searchInput = ref<HTMLInputElement>()
async function openSearch() {
  searching.value = true
  await nextTick()
  searchInput.value?.focus()
}
function closeSearch() {
  state.query = ''
  searching.value = false
}

function ago(iso: string) {
  const diff = Math.max(0, now.value - new Date(iso).getTime())
  const m = Math.floor(diff / 60000)
  if (m < 1) return t('ui.time.now')
  if (m < 60) return t('ui.time.minutes', { n: m })
  const h = Math.floor(m / 60)
  if (h < 24) return t('ui.time.hours', { n: h })
  return t('ui.time.days', { n: Math.floor(h / 24) })
}

const initial = computed(() => (state.app?.userName ?? '?').trim().charAt(0).toUpperCase() || '?')

function select(c: Conversation) {
  if (editingId.value === c.id) return
  void openTask(c.id)
  emit('navigate')
}

function startNew() {
  newConversation()
  state.showTrash = false
  emit('navigate')
  window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
}

async function startNewIn(path: string) {
  state.showTrash = false
  const i = view.collapsed.indexOf(keyOf(path))
  if (i >= 0) view.collapsed.splice(i, 1)
  await newConversationIn(path)
  emit('navigate')
}

/** 添加工作区：选好文件夹后直接在里面开一个新对话 */
async function onAddWorkspace() {
  // 先开新对话再切工作区：不能把正打开的那个对话挪到新文件夹里
  if (await addWorkspace({ newConversation: true })) {
    emit('navigate')
    window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
  }
}

async function startRename(c: Conversation) {
  menuFor.value = null
  editingId.value = c.id
  editText.value = c.title || t('sidebar.untitled')
  await nextTick()
  editInput.value[0]?.focus()
  editInput.value[0]?.select()
}

async function commitRename(c: Conversation) {
  if (editingId.value !== c.id) return
  editingId.value = null
  await renameConversation(c.id, editText.value)
}

function openMenu(c: Conversation, e: MouseEvent) {
  const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
  wsMenu.value = null
  menuPos.value = { x: Math.min(rect.left, window.innerWidth - 196), y: Math.min(rect.bottom + 4, window.innerHeight - 140) }
  menuFor.value = menuFor.value === c.id ? null : c.id
}

function onContext(c: Conversation, e: MouseEvent) {
  e.preventDefault()
  wsMenu.value = null
  menuPos.value = { x: Math.min(e.clientX, window.innerWidth - 196), y: Math.min(e.clientY, window.innerHeight - 140) }
  menuFor.value = c.id
}

const menuConversation = computed(() => [...state.conversations, ...state.trash].find((c) => c.id === menuFor.value) ?? null)

// ---------- 工作区的「…」菜单 ----------
const wsMenu = ref<{ group: Group; x: number; y: number } | null>(null)
function openWsMenu(g: Group, e: MouseEvent) {
  const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
  menuFor.value = null
  wsMenu.value = wsMenu.value?.group.path === g.path ? null : { group: g, x: Math.min(rect.left, window.innerWidth - 216), y: Math.min(rect.bottom + 4, window.innerHeight - 120) }
}
async function removeGroup(g: Group) {
  wsMenu.value = null
  await removeWorkspace(g.path)
}

async function toggleTrash() {
  state.showTrash = !state.showTrash
  await refreshList()
}

async function onConfirm() {
  if (!confirm.value) return
  const { id, purge } = confirm.value
  confirm.value = null
  if (purge) await purgeConversation(id)
  else await deleteConversation(id)
}

// ---------- 「更多」：鼠标移上去弹出卡片 ----------
const moreOpen = ref(false)
const moreBtn = ref<HTMLElement>()
const morePos = ref({ x: 0, y: 0 })
let moreTimer: number | undefined
const moreActive = computed(() => moreNav.value.some((id) => navItems.value[id].on))

function showMore() {
  clearTimeout(moreTimer)
  const rect = moreBtn.value?.getBoundingClientRect()
  if (rect) {
    // 先按条目数估一个高度放好位置（原来写死 3 行，条目一多在小屏幕上就超出窗口底部被裁掉），
    // 渲染出来后再按真实高度校正一次；实在放不下时卡片自己滚动（CSS max-height）
    const height = (Math.max(moreNav.value.length, 1) + 1) * 42 + 26
    morePos.value = {
      x: Math.min(rect.right + 6, window.innerWidth - 230),
      y: Math.max(8, Math.min(rect.top - 8, window.innerHeight - height - 8)),
    }
    void nextTick(fitMoreCard)
  }
  moreOpen.value = true
}
const moreCard = ref<HTMLElement>()
function fitMoreCard() {
  const el = moreCard.value
  if (!el) return
  const h = el.offsetHeight
  const y = Math.max(8, Math.min(morePos.value.y, window.innerHeight - h - 8))
  if (y !== morePos.value.y) morePos.value = { ...morePos.value, y }
}
function hideMoreSoon() {
  clearTimeout(moreTimer)
  moreTimer = window.setTimeout(() => (moreOpen.value = false), 180)
}
function toggleMore() {
  if (moreOpen.value) moreOpen.value = false
  else showMore()
}
function moreAction(fn: () => void) {
  moreOpen.value = false
  fn()
  emit('navigate')
}

// ---------- 拖动：手动排序、拖到别的工作区 ----------
const drag = ref<{ kind: 'conv' | 'ws'; id: string } | null>(null)
const dropAt = ref<{ kind: 'item' | 'group'; id: string; after: boolean } | null>(null)

function onDragStart(kind: 'conv' | 'ws', id: string, e: DragEvent) {
  drag.value = { kind, id }
  if (e.dataTransfer) {
    e.dataTransfer.effectAllowed = 'move'
    e.dataTransfer.setData('text/plain', id)
  }
}
function onDragEnd() {
  drag.value = null
  dropAt.value = null
}
function onItemDragOver(c: Conversation, e: DragEvent) {
  if (drag.value?.kind !== 'conv' || drag.value.id === c.id) return
  // 只有手动排序时才能在列表里挪位置；拖到别的组的对话上 = 挪到那个工作区
  const sameGroup = view.group === 'flat' || keyOf(workspaceOf(c)) === keyOf(workspaceOf(byId(drag.value.id)!))
  if (sameGroup && view.sort !== 'manual') return
  e.preventDefault()
  const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
  dropAt.value = { kind: 'item', id: c.id, after: e.clientY > rect.top + rect.height / 2 }
}
function onGroupDragOver(g: Group, e: DragEvent) {
  if (!drag.value) return
  if (drag.value.kind === 'ws') {
    if (view.sort !== 'manual' || keyOf(drag.value.id) === keyOf(g.path)) return
    e.preventDefault()
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
    dropAt.value = { kind: 'group', id: g.path, after: e.clientY > rect.top + rect.height / 2 }
    return
  }
  const c = byId(drag.value.id)
  if (!c || keyOf(workspaceOf(c)) === keyOf(g.path) || !g.exists) return
  e.preventDefault()
  dropAt.value = { kind: 'group', id: g.path, after: false }
}
const byId = (id: string) => state.conversations.find((c) => c.id === id)

async function onDrop() {
  const d = drag.value
  const at = dropAt.value
  onDragEnd()
  if (!d || !at) return
  if (d.kind === 'ws' && at.kind === 'group') {
    const paths = groups.value.map((g) => g.path).filter((p) => keyOf(p) !== keyOf(d.id))
    const i = paths.findIndex((p) => keyOf(p) === keyOf(at.id))
    paths.splice(i + (at.after ? 1 : 0), 0, d.id)
    await reorderWorkspaces(paths)
    return
  }
  const c = byId(d.id)
  if (!c) return
  if (at.kind === 'group') {
    await moveToWorkspace(c.id, at.id)
    toast(t('ui.workspace.moved', { name: baseName(at.id) }))
    return
  }
  const target = byId(at.id)
  if (!target) return
  const targetPath = workspaceOf(target)
  if (view.group === 'workspace' && keyOf(targetPath) !== keyOf(workspaceOf(c))) {
    await moveToWorkspace(c.id, targetPath)
    toast(t('ui.workspace.moved', { name: baseName(targetPath) }))
    if (view.sort !== 'manual') return
  }
  const list = (view.group === 'flat' ? flatItems.value : groups.value.find((g) => keyOf(g.path) === keyOf(targetPath))?.items ?? [])
    .map((x) => x.id)
    .filter((id) => id !== c.id)
  const i = list.indexOf(target.id)
  list.splice(i + (at.after ? 1 : 0), 0, c.id)
  await reorderConversations(list)
}

const closeMenu = (e: MouseEvent) => {
  if (!(e.target as HTMLElement).closest('.menu, .more, .ws-more')) {
    menuFor.value = null
    wsMenu.value = null
  }
}
// 快捷键删除当前对话（conversation.delete）：和菜单里点「删除」一样先弹确认框
function onDeleteCurrent(e: Event) {
  const id = (e as CustomEvent<string>).detail
  if (id) confirm.value = { id, purge: false }
}

onMounted(() => {
  window.addEventListener('flyknit:delete-current', onDeleteCurrent)
  document.addEventListener('mousedown', closeMenu)
  clock = window.setInterval(() => (now.value = Date.now()), 60000)
})
onBeforeUnmount(() => {
  window.removeEventListener('flyknit:delete-current', onDeleteCurrent)
  document.removeEventListener('mousedown', closeMenu)
  clearInterval(clock)
  clearTimeout(moreTimer)
})
const userMenuOpen = ref(false)
const macLights = isMacHost()
const searchKeys = computed(() => displayKeys(state.shortcuts.find((s) => s.id === 'search.open')?.binding || (isMacHost() ? 'Meta+K' : 'Ctrl+K')))
function openSearchPalette() {
  openSearchUi()
  emit('navigate')
}
</script>

<template>
  <aside class="sidebar">
    <!-- Mac 版：窗口的红绿灯落在这一行（标题栏透明，见 Mac/MacTitleBar.cs），和右边的顶栏一样高；按住能拖窗口。
         全屏时红绿灯藏进系统顶栏，这一行收起，产品名顶上去和顶栏对齐 -->
    <div v-if="macLights && !state.fullscreen" class="mac-lights" />
    <header class="brand">
      <KnitMark :size="28" />
      <span class="brand-text">
        <strong :title="`v${state.app?.version ?? ''}`">{{ t('app.short') }}</strong>
        <small>{{ t('app.tagline') }}</small>
      </span>
      <span
        class="conn"
        :class="{ off: !state.app?.connected }"
        :title="state.app?.connected ? t('status.connected', { model: state.app?.modelName }) : state.app?.serverMessage || t('status.offline')"
      />
    </header>

    <template v-if="!state.showTrash">
      <button class="new-task" type="button" :class="{ on: state.currentId === null && state.view === 'chat' && !draftMode.expertId }" @click="startNew">
        <Plus :size="16" />
        <span>{{ t('sidebar.newChat') }}</span>
        <kbd>Ctrl N</kbd>
      </button>
      <!-- 搜索（参照 Claude 桌面端）：点了弹出搜索面板，也可以按 Ctrl+K -->
      <button class="new-task search-row" type="button" @click="openSearchPalette">
        <Search :size="16" />
        <span>{{ t('ui.search.title') }}</span>
        <kbd>{{ searchKeys }}</kbd>
      </button>

      <nav class="nav">
        <template v-for="g in mainGroups" :key="g.group">
        <p class="nav-group">{{ t(`ui.nav.group.${g.group}`) }}</p>
        <template v-for="id in g.ids" :key="id">
          <!-- 带「+」的（项目）：悬停时右边一个「+」直接新建 -->
          <div v-if="navItems[id].add" class="nav-row" :class="{ on: navItems[id].on }">
            <button type="button" :class="{ on: navItems[id].on }" @click="runNav(id)">
              <component :is="navItems[id].icon" :size="18" :stroke-width="1.9" /> {{ navItems[id].label }}
            </button>
            <button type="button" class="nav-add" :title="navItems[id].add!.title" :aria-label="navItems[id].add!.title" @click="(navItems[id].add!.run(), emit('navigate'))">
              <Plus :size="15" />
            </button>
          </div>
          <button v-else type="button" :class="{ on: navItems[id].on }" @click="runNav(id)">
            <component :is="navItems[id].icon" :size="18" :stroke-width="1.9" /> {{ navItems[id].label }}
            <span v-if="navItems[id].badge" class="nav-badge" :class="{ warn: navItems[id].badge!.warn }">{{ navItems[id].badge!.text }}</span>
          </button>
        </template>
        </template>
        <button
          ref="moreBtn"
          type="button"
          class="more-nav"
          :class="{ on: moreActive, open: moreOpen }"
          aria-haspopup="menu"
          :aria-expanded="moreOpen"
          @mouseenter="showMore"
          @mouseleave="hideMoreSoon"
          @click="toggleMore"
        >
          <LayoutGrid :size="18" :stroke-width="1.9" /> {{ t('ui.nav.more') }}
          <ChevronRight :size="15" class="end" />
        </button>
      </nav>

      <div class="ws-head">
        <h3>{{ view.group === 'workspace' ? t('ui.workspace.title') : state.filter === 'all' ? t('ui.nav.tasks') : t(`ui.filter.${state.filter}`) }}</h3>
        <button type="button" class="head-btn" :class="{ on: searching }" :title="t('ui.workspace.search')" @click="searching ? closeSearch() : openSearch()">
          <Search :size="15" />
        </button>
        <Popover placement="down" align="end" :width="200">
          <template #trigger="{ toggle, open }">
            <button
              type="button"
              class="head-btn"
              :class="{ on: open || state.filter !== 'all' }"
              :title="t('ui.workspace.view')"
              @click="toggle"
            >
              <SlidersHorizontal :size="15" />
            </button>
          </template>
          <template #default>
            <p class="opt-head">{{ t('ui.workspace.groupBy') }}</p>
            <button type="button" class="filter-opt" @click="view.group = 'workspace'">
              <span>{{ t('ui.workspace.byWorkspace') }}</span><Check v-if="view.group === 'workspace'" :size="14" />
            </button>
            <button type="button" class="filter-opt" @click="view.group = 'flat'">
              <span>{{ t('ui.workspace.flat') }}</span><Check v-if="view.group === 'flat'" :size="14" />
            </button>
            <div class="opt-sep" />
            <p class="opt-head">{{ t('ui.workspace.sortBy') }}</p>
            <button type="button" class="filter-opt" :title="t('ui.workspace.dragHint')" @click="view.sort = 'manual'">
              <span>{{ t('ui.workspace.manual') }}</span><Check v-if="view.sort === 'manual'" :size="14" />
            </button>
            <button type="button" class="filter-opt" @click="view.sort = 'recent'">
              <span>{{ t('ui.workspace.recent') }}</span><Check v-if="view.sort === 'recent'" :size="14" />
            </button>
            <div class="opt-sep" />
            <p class="opt-head">{{ t('ui.workspace.show') }}</p>
            <button v-for="f in filters" :key="f" type="button" class="filter-opt" @click="state.filter = f">
              <span>{{ t(`ui.filter.${f}`) }}</span><Check v-if="state.filter === f" :size="14" />
            </button>
          </template>
        </Popover>
        <button type="button" class="head-btn" :title="t('ui.workspace.addShort')" @click="onAddWorkspace">
          <FolderPlus :size="15" />
        </button>
      </div>

      <label v-if="searching" class="search">
        <Search :size="14" />
        <input
          ref="searchInput"
          v-model="state.query"
          type="search"
          :placeholder="t('ui.workspace.search')"
          @keydown.esc.prevent="closeSearch"
        />
        <button type="button" class="clear" :aria-label="t('menu.delete')" @click="closeSearch"><X :size="14" /></button>
      </label>

      <div class="list" role="list" @dragover.prevent @drop.prevent="onDrop">
        <!-- 按工作区分组 -->
        <template v-if="view.group === 'workspace'">
          <p v-if="state.query && groups.length === 0" class="empty">{{ t('sidebar.noResults') }}</p>
          <div v-for="g in groups" :key="g.path" class="group">
            <div
              class="ws-row"
              :class="{
                selected: isSelected(g.path),
                missing: !g.exists,
                'drop-in': dropAt?.kind === 'group' && dropAt.id === g.path && drag?.kind === 'conv',
                'drop-before': dropAt?.kind === 'group' && dropAt.id === g.path && drag?.kind === 'ws' && !dropAt.after,
                'drop-after': dropAt?.kind === 'group' && dropAt.id === g.path && drag?.kind === 'ws' && dropAt.after,
                menuOpen: wsMenu?.group.path === g.path,
              }"
              :title="g.exists ? g.path : t('ui.workspace.missing')"
              :draggable="view.sort === 'manual' && !state.query"
              @click="toggleGroup(g.path)"
              @dragstart="onDragStart('ws', g.path, $event)"
              @dragend="onDragEnd"
              @dragover="onGroupDragOver(g, $event)"
            >
              <ChevronRight :size="13" class="caret" :class="{ open: !isCollapsed(g.path) }" />
              <component :is="isCollapsed(g.path) ? Folder : FolderOpen" :size="16" class="folder" />
              <span class="ws-name">{{ g.name }}</span>
              <span class="ws-actions">
                <button
                  v-if="g.exists"
                  type="button"
                  class="ws-btn"
                  :title="t('ui.workspace.newHere')"
                  @click.stop="startNewIn(g.path)"
                >
                  <MessageSquarePlus :size="15" />
                </button>
                <button type="button" class="ws-btn ws-more" :aria-label="t('ui.workspace.title')" @click.stop="openWsMenu(g, $event)">
                  <MoreHorizontal :size="15" />
                </button>
              </span>
            </div>
            <template v-if="!isCollapsed(g.path)">
              <p v-if="g.items.length === 0" class="empty in-group">{{ t('ui.workspace.empty') }}</p>
              <div
                v-for="c in g.items"
                :key="c.id"
                class="item nested"
                role="listitem"
                tabindex="0"
                :draggable="editingId !== c.id"
                :class="{
                  active: c.id === state.currentId && state.view === 'chat',
                  menuOpen: menuFor === c.id,
                  dragging: drag?.kind === 'conv' && drag.id === c.id,
                  'drop-before': dropAt?.kind === 'item' && dropAt.id === c.id && !dropAt.after,
                  'drop-after': dropAt?.kind === 'item' && dropAt.id === c.id && dropAt.after,
                }"
                @click="select(c)"
                @keydown.enter="select(c)"
                @keydown.f2.prevent="startRename(c)"
                @dblclick="startRename(c)"
                @contextmenu="onContext(c, $event)"
                @dragstart="onDragStart('conv', c.id, $event)"
                @dragend="onDragEnd"
                @dragover="onItemDragOver(c, $event)"
              >
                <span class="status" :class="[runStatus(c.id), { queued: isQueued(c.id) }]">
                  <LoaderCircle v-if="runStatus(c.id) === 'running'" :size="15" class="spin" />
                  <Clock v-else-if="isQueued(c.id)" :size="15" />
                  <Hand v-else-if="runStatus(c.id) === 'waiting'" :size="15" />
                  <ExpertAvatar v-else-if="expertOf(c)" :avatar="expertOf(c)!.avatar" :name="expertOf(c)!.name" :id="expertOf(c)!.id" :size="17" />
                  <component :is="modeIcon[c.mode]" v-else :size="15" />
                </span>
                <input
                  v-if="editingId === c.id"
                  ref="editInput"
                  v-model="editText"
                  class="rename"
                  maxlength="100"
                  @click.stop
                  @keydown.enter.prevent="commitRename(c)"
                  @keydown.esc.prevent="editingId = null"
                  @blur="commitRename(c)"
                />
                <span v-else class="title" :title="`${c.title || t('sidebar.untitled')} · ${ago(c.updatedAt)}`">{{ c.title || t('sidebar.untitled') }}</span>
                <Pin v-if="c.pinned && editingId !== c.id" :size="12" class="pin-mark" />
                <span v-if="editingId !== c.id" class="time" :class="{ quiet: runStatus(c.id) !== 'waiting' && !isQueued(c.id) }">
                  {{ runStatus(c.id) === 'waiting' ? t('ui.status.waiting') : isQueued(c.id) ? t('ui.router.queued') : ago(c.updatedAt) }}
                </span>
                <button type="button" class="more" :aria-label="t('menu.rename')" @click.stop="openMenu(c, $event)">
                  <MoreHorizontal :size="16" />
                </button>
              </div>
            </template>
          </div>
        </template>

        <!-- 单列表 -->
        <template v-else>
          <p v-if="flatItems.length === 0" class="empty">{{ state.query ? t('sidebar.noResults') : t('sidebar.empty') }}</p>
          <div
            v-for="c in flatItems"
            :key="c.id"
            class="item"
            role="listitem"
            tabindex="0"
            :draggable="editingId !== c.id && view.sort === 'manual'"
            :class="{
              active: c.id === state.currentId && state.view === 'chat',
              menuOpen: menuFor === c.id,
              dragging: drag?.kind === 'conv' && drag.id === c.id,
              'drop-before': dropAt?.kind === 'item' && dropAt.id === c.id && !dropAt.after,
              'drop-after': dropAt?.kind === 'item' && dropAt.id === c.id && dropAt.after,
            }"
            @click="select(c)"
            @keydown.enter="select(c)"
            @keydown.f2.prevent="startRename(c)"
            @dblclick="startRename(c)"
            @contextmenu="onContext(c, $event)"
            @dragstart="onDragStart('conv', c.id, $event)"
            @dragend="onDragEnd"
            @dragover="onItemDragOver(c, $event)"
          >
            <span class="status" :class="[runStatus(c.id), { queued: isQueued(c.id) }]">
              <LoaderCircle v-if="runStatus(c.id) === 'running'" :size="15" class="spin" />
                  <Clock v-else-if="isQueued(c.id)" :size="15" />
              <Hand v-else-if="runStatus(c.id) === 'waiting'" :size="15" />
              <ExpertAvatar v-else-if="expertOf(c)" :avatar="expertOf(c)!.avatar" :name="expertOf(c)!.name" :id="expertOf(c)!.id" :size="17" />
              <component :is="modeIcon[c.mode]" v-else :size="15" />
            </span>
            <input
              v-if="editingId === c.id"
              ref="editInput"
              v-model="editText"
              class="rename"
              maxlength="100"
              @click.stop
              @keydown.enter.prevent="commitRename(c)"
              @keydown.esc.prevent="editingId = null"
              @blur="commitRename(c)"
            />
            <span v-else class="title" :title="`${c.title || t('sidebar.untitled')} · ${ago(c.updatedAt)}`">{{ c.title || t('sidebar.untitled') }}</span>
            <Pin v-if="c.pinned && editingId !== c.id" :size="12" class="pin-mark" />
            <span v-if="editingId !== c.id" class="time" :class="{ quiet: runStatus(c.id) !== 'waiting' && !isQueued(c.id) }">
              {{ runStatus(c.id) === 'waiting' ? t('ui.status.waiting') : isQueued(c.id) ? t('ui.router.queued') : ago(c.updatedAt) }}
            </span>
            <button type="button" class="more" :aria-label="t('menu.rename')" @click.stop="openMenu(c, $event)">
              <MoreHorizontal :size="16" />
            </button>
          </div>
        </template>
      </div>
    </template>

    <template v-else>
      <button class="back" type="button" @click="toggleTrash"><ArrowLeft :size="16" /> {{ t('sidebar.backToList') }}</button>
      <p class="trash-hint">{{ t('sidebar.trashHint') }}</p>
      <div class="list">
        <p v-if="state.trash.length === 0" class="empty">{{ t('sidebar.empty') }}</p>
        <div v-for="c in state.trash" :key="c.id" class="item trash-item" @contextmenu="onContext(c, $event)">
          <span class="status"><component :is="modeIcon[c.mode]" :size="15" /></span>
          <span class="title">{{ c.title || t('sidebar.untitled') }}</span>
          <button type="button" class="icon-btn small" :title="t('menu.restore')" @click="restoreConversation(c.id)"><RotateCcw :size="15" /></button>
          <button type="button" class="icon-btn small danger" :title="t('menu.purge')" @click="confirm = { id: c.id, purge: true }"><Trash2 :size="15" /></button>
        </div>
      </div>
    </template>

    <UpdateBar />
    <div class="user-wrap">
      <!-- 点用户卡片先弹小菜单（features/usermenu），里面点「设置」才打开完整设置 -->
      <UserMenu v-if="userMenuOpen" @close="userMenuOpen = false" />
      <button
        type="button"
        class="user"
        :class="{ 'with-bell': notices.supported, open: userMenuOpen }"
        aria-haspopup="menu"
        :aria-expanded="userMenuOpen"
        @click="userMenuOpen = !userMenuOpen"
      >
        <span class="avatar">{{ initial }}</span>
        <span class="who">
          <strong>{{ state.app?.userName }}</strong>
          <small>{{ state.app?.department || state.app?.machineName }}</small>
        </span>
        <ChevronRight :size="16" class="go" :class="{ up: userMenuOpen }" />
      </button>
      <!-- 消息通知（features/notices）：铃铛叠在用户卡片上，不嵌在按钮里 -->
      <NoticeBell class="user-bell" @open="emit('navigate')" />
    </div>

    <NavCustomize v-if="navUi.customizing" :items="navItems" @close="navUi.customizing = false" />
    <Teleport to="body">
      <div
        v-if="moreOpen"
        ref="moreCard"
        class="more-card"
        role="menu"
        :style="{ left: `${morePos.x}px`, top: `${morePos.y}px` }"
        @mouseenter="showMore"
        @mouseleave="hideMoreSoon"
      >
        <button v-for="id in moreNav" :key="id" role="menuitem" type="button" :class="{ on: navItems[id].on }" @click="moreAction(() => runNav(id))">
          <component :is="navItems[id].icon" :size="16" /> {{ navItems[id].label }}
          <span v-if="navItems[id].badge" class="nav-badge" :class="{ warn: navItems[id].badge!.warn }">{{ navItems[id].badge!.text }}</span>
        </button>
        <p v-if="!moreNav.length" class="more-empty">{{ t('ui.navMenu.moreEmpty') }}</p>
        <div class="more-sep" />
        <button role="menuitem" type="button" class="customize" @click="moreAction(() => (navUi.customizing = true))">
          <SlidersHorizontal :size="17" /> {{ t('ui.navMenu.customize') }}
        </button>
      </div>
      <div v-if="wsMenu" class="menu" :style="{ left: `${wsMenu.x}px`, top: `${wsMenu.y}px` }" role="menu">
        <button v-if="wsMenu.group.exists" role="menuitem" type="button" @click="(startNewIn(wsMenu.group.path), (wsMenu = null))">
          <MessageSquarePlus :size="15" /> {{ t('ui.workspace.newHere') }}
        </button>
        <button v-if="wsMenu.group.exists" role="menuitem" type="button" @click="(openPath(wsMenu.group.path), (wsMenu = null))">
          <ExternalLink :size="15" /> {{ t('ui.workspace.open') }}
        </button>
        <button v-if="!wsMenu.group.isDefault" role="menuitem" type="button" class="danger" @click="removeGroup(wsMenu.group)">
          <X :size="15" /> {{ t('ui.workspace.remove') }}
        </button>
      </div>
      <div v-if="menuConversation" class="menu" :style="{ left: `${menuPos.x}px`, top: `${menuPos.y}px` }" role="menu">
        <template v-if="!menuConversation.deletedAt">
          <button role="menuitem" type="button" @click="startRename(menuConversation)"><Pencil :size="15" /> {{ t('menu.rename') }}</button>
          <button role="menuitem" type="button" @click="(togglePin(menuConversation), (menuFor = null))">
            <component :is="menuConversation.pinned ? PinOff : Pin" :size="15" />
            {{ menuConversation.pinned ? t('menu.unpin') : t('menu.pin') }}
          </button>
          <button role="menuitem" type="button" class="danger" @click="((confirm = { id: menuConversation.id, purge: false }), (menuFor = null))">
            <Trash2 :size="15" /> {{ t('menu.delete') }}
          </button>
        </template>
        <template v-else>
          <button role="menuitem" type="button" @click="(restoreConversation(menuConversation.id), (menuFor = null))"><RotateCcw :size="15" /> {{ t('menu.restore') }}</button>
          <button role="menuitem" type="button" class="danger" @click="((confirm = { id: menuConversation.id, purge: true }), (menuFor = null))">
            <Trash2 :size="15" /> {{ t('menu.purge') }}
          </button>
        </template>
      </div>
      <ConfirmDialog
        v-if="confirm"
        :title="confirm.purge ? t('confirmPurge.title') : t('confirmDelete.title')"
        :body="confirm.purge ? t('confirmPurge.body') : t('confirmDelete.body')"
        :ok="confirm.purge ? t('confirmPurge.ok') : t('confirmDelete.ok')"
        danger
        @cancel="confirm = null"
        @ok="onConfirm"
      />
    </Teleport>
  </aside>
</template>

<style scoped>
.sidebar {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-width: 0;
  background: var(--side);
  border-right: 1px solid var(--line);
}
.mac-lights {
  flex: none;
  height: 52px;
  app-region: drag;
  -webkit-app-region: drag;
  --app-region: drag;
}
/* 收起后鼠标移到按钮上浮出来的卡片（App.vue .side.peek）从顶栏下面开始，碰不到红绿灯，不用留这一行 */
.sidebar.peek .mac-lights {
  display: none;
}
.brand {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 56px;
  padding: 0 18px;
  app-region: drag;
  -webkit-app-region: drag;
  --app-region: drag;
}
.brand-text {
  display: flex;
  flex-direction: column;
  min-width: 0;
  line-height: 1.25;
}
.brand-text small {
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.brand strong {
  font-size: calc(15.5px * var(--font-scale));
  font-weight: 650;
  letter-spacing: -0.01em;
}
.conn {
  width: 8px;
  height: 8px;
  margin-left: auto;
  border-radius: 50%;
  background: var(--thread);
  box-shadow: 0 0 0 3px var(--thread-wash);
}
.conn.off {
  background: var(--red);
  box-shadow: 0 0 0 3px var(--red-wash);
}
.ws-head {
  display: flex;
  align-items: center;
  gap: 2px;
  margin: 14px 10px 2px 22px;
}
/* 分组标题（参照 Claude / WorkBuddy）：小一号、淡一点，和菜单项拉开层级 */
.ws-head h3 {
  flex: 1;
  margin: 0;
  font-size: var(--t-xs);
  font-weight: 500;
  letter-spacing: 0.02em;
  color: var(--ink-faint);
}
.head-btn {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 7px;
  color: var(--ink-faint);
}
.head-btn:hover,
.head-btn.on {
  background: color-mix(in srgb, var(--ink) 7%, transparent);
  color: var(--ink);
}
.search {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 32px;
  margin: 2px 12px 6px;
  padding: 0 10px;
  border-radius: 8px;
  border: 1px solid var(--line);
  background: var(--cloth);
  color: var(--ink-faint);
}
.search:focus-within {
  border-color: var(--line-strong);
}
.search input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: transparent;
  font-size: var(--t-sm);
}
.search input::-webkit-search-cancel-button {
  display: none;
}
.clear {
  display: grid;
  place-items: center;
  color: var(--ink-faint);
}
.opt-head {
  margin: 4px 10px 2px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.opt-sep {
  height: 1px;
  margin: 6px 4px;
  background: var(--line);
}
.filter-opt {
  display: flex;
  align-items: center;
  justify-content: space-between;
  width: 100%;
  height: 30px;
  padding: 0 10px;
  border-radius: 7px;
  font-size: var(--t-sm);
}
.filter-opt:hover {
  background: var(--chip);
}
.new-task {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 0 10px 2px;
  height: 36px;
  padding: 0 12px;
  border-radius: 8px;
  font-size: calc(13.5px * var(--font-scale));
  font-weight: 500;
  color: var(--ink);
}
.new-task:hover,
.new-task.on {
  background: color-mix(in srgb, var(--ink) 7%, transparent);
}
/* 「新建任务」：白底蓝字，在灰色侧栏上浮起来、一眼看出是按钮；
   不用实心蓝，免得和首页的「办事」、发送按钮还有蓝色渐变抢眼（实心蓝留给最主要的操作） */
.new-task:not(.search-row) {
  margin: 0 12px 8px;
  height: 36px;
  justify-content: center;
  border: 1px solid color-mix(in srgb, var(--indigo) 18%, var(--line));
  background: var(--cloth);
  color: var(--indigo);
  box-shadow: 0 1px 2px color-mix(in srgb, var(--indigo) 8%, transparent);
}
.new-task:not(.search-row):hover,
.new-task:not(.search-row).on {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  background: color-mix(in srgb, var(--indigo) 5%, var(--cloth));
}
.new-task:not(.search-row) kbd {
  position: absolute;
  right: 14px;
  color: color-mix(in srgb, var(--indigo) 60%, transparent);
}
.new-task:not(.search-row) {
  position: relative;
}
/* 搜索：做成输入框的样子（白底细边框），一眼看出能搜 */
.new-task.search-row {
  margin: 0 12px 6px;
  height: 32px;
  border: 1px solid var(--line);
  background: var(--cloth);
  color: var(--ink-faint);
}
.new-task.search-row:hover {
  border-color: var(--line-strong);
  background: var(--cloth);
}
/* 快捷键提示悬停时才出现（各家都不常驻显示）；搜索那一行常驻（Claude 的做法，提醒有 Ctrl+K） */
.new-task:hover kbd,
.new-task:focus-visible kbd,
.new-task.search-row kbd {
  opacity: 1;
}
.search-row {
  font-weight: 400;
}
.new-task kbd {
  margin-left: auto;
  opacity: 0;
  transition: opacity 120ms;
  font-family: inherit;
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
}
.nav {
  display: flex;
  flex-direction: column;
  /* 菜单之间留一点缝：鼠标经过的和选中的背景不会连成一片 */
  gap: 1px;
  padding: 0 10px;
  /* 窗口矮（笔记本 125% / 150% 缩放）时菜单自己滚动，不再把标志、新建按钮和下面的对话列表挤扁 */
  flex: 0 1 auto;
  min-height: 0;
  overflow-y: auto;
}
.nav > * {
  flex: none;
}
.brand,
.new-task,
.ws-head {
  flex: none;
}
/* 菜单项（企业版样式）：14.5px 中等字重、18px 图标，比下面工作区的会话标题（13px 常规）明显大一号、重一档，
   一眼分得清「这是功能入口」还是「这是一条对话」；选中再加粗一档 */
.nav button {
  display: flex;
  align-items: center;
  gap: 11px;
  height: 36px;
  padding: 0 12px;
  border-radius: 9px;
  font-size: calc(14.5px * var(--font-scale));
  font-weight: 550;
  letter-spacing: 0.01em;
  /* 菜单文字默认就是主文字色（深色主题是白色），和千问 / WorkBuddy / Claude 一致；灰色只留给分组标题、时间这类次要信息 */
  color: var(--ink);
}
.nav button svg {
  flex: none;
  color: color-mix(in srgb, var(--ink) 82%, transparent);
}
.nav button.on svg {
  color: var(--indigo);
}
.more-nav .end {
  margin-left: auto;
  color: var(--ink-faint);
}
.nav button.more-nav.open {
  background: color-mix(in srgb, var(--ink) 6%, transparent);
  color: var(--ink);
}
.nav button.on {
  background: var(--indigo-wash);
  color: var(--indigo);
  font-weight: 650;
}
/* 窗口很矮时收起分组标题和标语、菜单行高收回 32，把地方让给菜单和对话 */
@media (max-height: 700px) {
  .nav-group,
  .brand-text small {
    display: none;
  }
  .nav button {
    height: 32px;
  }
}
/* 分组小标题：工作 / AI 能力 */
.nav-group {
  margin: 8px 12px 2px;
  font-size: var(--t-xs);
  font-weight: 500;
  letter-spacing: 0.02em;
  color: var(--ink-faint);
}
.nav-group:first-child {
  margin-top: 2px;
}
.nav button:hover {
  background: color-mix(in srgb, var(--ink) 6%, transparent);
  color: var(--ink);
}
/* 选中的那一项悬停时更深一点（以前反而变浅，和旁边悬停的分不清） */
.nav button.on:hover {
  background: color-mix(in srgb, var(--indigo) 16%, transparent);
  color: var(--indigo);
}
/* 「项目」一行：右边悬停才出现的「+」 */
.nav-row {
  position: relative;
  display: flex;
}
.nav-row > button:first-child {
  flex: 1;
  min-width: 0;
}
.nav .nav-add {
  position: absolute;
  top: 4px;
  right: 6px;
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  padding: 0;
  border-radius: 7px;
  opacity: 0;
}
.nav-row:hover .nav-add,
.nav .nav-add:focus-visible {
  opacity: 1;
}
.nav .nav-add:hover {
  background: color-mix(in srgb, var(--ink) 10%, transparent);
}
.list {
  flex: 1;
  /* 再矮也留出两三行对话 */
  min-height: 96px;
  overflow-y: auto;
  padding: 0 10px 12px;
}
.empty {
  margin: 12px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.empty.in-group {
  margin: 2px 0 6px 40px;
  font-size: var(--t-xs);
}
.group + .group {
  margin-top: 2px;
}
.ws-row {
  position: relative;
  display: flex;
  align-items: center;
  gap: 6px;
  height: 32px;
  padding: 0 6px 0 6px;
  border-radius: 8px;
  color: var(--ink);
  font-size: var(--t-sm);
  cursor: pointer;
  user-select: none;
}
.ws-row:hover,
.ws-row.menuOpen {
  background: color-mix(in srgb, var(--ink) 6%, transparent);
  color: var(--ink);
}
.caret {
  flex: none;
  color: var(--ink-faint);
  transition: transform 0.15s;
}
.caret.open {
  transform: rotate(90deg);
}
.folder {
  flex: none;
  color: var(--ink-faint);
}
.ws-row.selected .folder {
  color: var(--indigo);
}
.ws-row.selected .ws-name {
  color: var(--ink);
  font-weight: 500;
}
.ws-row.missing {
  opacity: 0.6;
}
.ws-name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.ws-actions {
  display: none;
  gap: 2px;
}
.ws-row:hover .ws-actions,
.ws-row.menuOpen .ws-actions {
  display: flex;
}
.ws-btn {
  display: grid;
  place-items: center;
  width: 24px;
  height: 24px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.ws-btn:hover {
  background: var(--chip);
  color: var(--ink);
}
.ws-row.drop-in {
  background: var(--indigo-wash);
  color: var(--indigo);
  box-shadow: inset 0 0 0 1px var(--indigo);
}
.drop-before::before,
.drop-after::after {
  content: '';
  position: absolute;
  left: 8px;
  right: 8px;
  height: 2px;
  border-radius: 1px;
  background: var(--indigo);
}
.drop-before::before {
  top: -1px;
}
.drop-after::after {
  bottom: -1px;
}
.item.nested {
  padding-left: 30px;
}
.item.dragging {
  opacity: 0.45;
}
.item {
  position: relative;
  display: flex;
  align-items: center;
  gap: 9px;
  height: 32px;
  padding: 0 6px 0 12px;
  border-radius: 8px;
  cursor: pointer;
  color: var(--ink);
  font-size: var(--t-sm);
}
.item:hover,
.item.menuOpen {
  background: color-mix(in srgb, var(--ink) 6%, transparent);
  color: var(--ink);
}
.item.active {
  background: var(--cloth);
  color: var(--ink);
  box-shadow: 0 1px 2px rgba(24, 24, 27, 0.06);
}
.status {
  flex: none;
  display: grid;
  place-items: center;
  color: var(--ink-faint);
  opacity: 0.7;
}
/* 在跑、排队、等你确认的才醒目；普通任务的类型图标淡一点，不抢标题 */
.status.running,
.status.waiting,
.status.queued {
  opacity: 1;
}
.status.running {
  color: var(--indigo);
}
.status.queued {
  color: var(--ink-faint);
}
.status.waiting {
  color: var(--amber);
}
.spin {
  animation: spin 900ms linear infinite;
}
.title {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.pin-mark {
  flex: none;
  color: var(--ink-faint);
}
.time {
  flex: none;
  font-size: calc(11.5px * var(--font-scale));
  color: var(--ink-faint);
}
.more {
  display: none;
  place-items: center;
  width: 26px;
  height: 26px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.item:hover .time,
.item.menuOpen .time {
  display: none;
}
/* 「几分钟前」默认不常驻（参照 Claude / 千问：列表只看标题，时间在悬停提示里）；「等你确认」「排队中」照常显示 */
.time.quiet {
  display: none;
}
.item:hover .more,
.item.menuOpen .more,
.more:focus-visible {
  display: grid;
}
.more:hover {
  background: var(--chip);
  color: var(--ink);
}
.rename {
  flex: 1;
  min-width: 0;
  height: 28px;
  border: 1px solid var(--indigo);
  border-radius: 6px;
  padding: 0 6px;
  background: var(--cloth);
  outline: 0;
  font-size: var(--t-sm);
}
.back {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0 12px;
  height: 38px;
  padding: 0 10px;
  border-radius: 10px;
  font-weight: 500;
}
.back:hover {
  background: color-mix(in srgb, var(--ink) 6%, transparent);
}
.trash-hint {
  margin: 4px 24px 8px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.trash-item {
  cursor: default;
}
.icon-btn.small {
  width: 28px;
  height: 28px;
}
.icon-btn.danger:hover {
  color: var(--red);
}
.user-wrap {
  position: relative;
  margin: 8px 10px 10px;
}
.user-bell {
  position: absolute;
  top: 50%;
  right: 34px;
  transform: translateY(-50%);
}
.user.with-bell .who {
  margin-right: 34px;
}
.user {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  padding: 8px 10px;
  border-radius: 12px;
  border: 1px solid var(--line);
  background: var(--cloth);
  text-align: left;
}
.user:hover,
.user.open {
  border-color: var(--line-strong);
}
.user .go {
  transition: transform 200ms;
}
.user .go.up {
  transform: rotate(-90deg);
}
.avatar {
  flex: none;
  display: grid;
  place-items: center;
  width: 30px;
  height: 30px;
  border-radius: 50%;
  background: var(--indigo);
  color: #fff;
  font-weight: 600;
}
.who {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  line-height: 1.3;
}
.who strong {
  font-weight: 600;
  font-size: var(--t-sm);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.who small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.go {
  color: var(--ink-faint);
}
.more-card {
  display: flex;
  flex-direction: column;
  gap: 2px;
  position: fixed;
  z-index: 50;
  width: 216px;
  max-height: calc(100vh - 16px);
  overflow-y: auto;
  padding: 8px;
  border-radius: 14px;
  background: var(--cloth);
  border: 1px solid var(--line);
  box-shadow: var(--shadow-pop);
  animation: pop 120ms ease-out;
}
.more-card > * {
  /* 竖排 + 可滚动时子项默认会被压扁叠在一起，固定高度不让压 */
  flex: none;
}
.more-card button {
  display: flex;
  align-items: center;
  gap: 12px;
  width: 100%;
  height: 40px;
  padding: 0 12px;
  border-radius: 9px;
  color: var(--ink);
  font-size: var(--t-sm);
}
.more-card button:hover {
  background: var(--chip);
}
.more-card button.on {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.more-card .nav-badge {
  margin-left: auto;
}
.more-card .more-sep {
  height: 1px;
  margin: 6px 4px;
  background: var(--line);
}
.more-card .more-empty {
  margin: 6px 12px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.more-card button.customize {
  color: var(--ink-soft);
}
@keyframes pop {
  from {
    opacity: 0;
    transform: translateX(-4px);
  }
}
.menu {
  position: fixed;
  z-index: 50;
  min-width: 180px;
  padding: 6px;
  border-radius: var(--r-md);
  background: var(--cloth);
  border: 1px solid var(--line);
  box-shadow: var(--shadow-pop);
}
.menu button {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  height: 34px;
  padding: 0 10px;
  border-radius: var(--r-sm);
  font-size: var(--t-sm);
}
.menu button:hover {
  background: var(--chip);
}
.menu button.danger {
  color: var(--red);
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
.nav-badge {
  margin-left: auto;
  min-width: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: var(--t-xs);
  line-height: 18px;
  text-align: center;
}
.nav-badge.warn {
  background: var(--amber-wash);
  color: var(--amber);
}
</style>
