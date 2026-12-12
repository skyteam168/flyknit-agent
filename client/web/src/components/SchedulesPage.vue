<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  CalendarClock,
  Check,
  ChevronDown,
  LayoutTemplate,
  ClipboardCheck,
  Mail,
  Package,
  ShieldAlert,
  Sparkles,
  Wrench,
  Pause,
  Search,
  SquareCheck,
  X,
  CircleAlert,
  Clock,
  FileSpreadsheet,
  FolderTree,
  Languages,
  Loader2,
  Play,
  Plus,
  Trash2,
} from '@lucide/vue'
import { bridge } from '../bridge'
import { errorText, fail, loadSchedules, openTask, state, takeScheduleDraft, toast } from '../store'
import BrandLoader from './BrandLoader.vue'
import KnitMark from './KnitMark.vue'
import { loadTeams, teams } from '../features/teams/store'
import type { Permission, ScheduledTask, ScheduleKind } from '../types'

const { t } = useI18n()
const editing = ref<Partial<ScheduledTask> | null>(null)
const busy = ref('')
const removing = ref<ScheduledTask | null>(null)
/** 打开面板时的第一次加载：加载中显示动画，失败显示原因和重试，不要误显示成「还没有定时任务」 */
const loading = ref(true)
const loadError = ref('')

async function firstLoad() {
  loading.value = true
  loadError.value = ''
  try {
    state.schedules = await bridge.listSchedules()
  } catch (e) {
    loadError.value = errorText(e)
  } finally {
    loading.value = false
  }
}

// ---------- 列表：分类、搜索、批量管理（参照 WorkBuddy 的定时任务页） ----------
type Tab = 'all' | 'active' | 'paused'
const tab = ref<Tab>('all')
const query = ref('')
const searching = ref(false)
const counts = computed(() => ({
  all: state.schedules.length,
  active: state.schedules.filter((x) => x.enabled).length,
  paused: state.schedules.filter((x) => !x.enabled).length,
}))
const shown = computed(() => {
  const q = query.value.trim().toLowerCase()
  return state.schedules.filter(
    (x) =>
      (tab.value === 'all' || (tab.value === 'active' ? x.enabled : !x.enabled)) &&
      (!q || x.name.toLowerCase().includes(q) || x.instructions.toLowerCase().includes(q)),
  )
})
function closeSearch() {
  searching.value = false
  query.value = ''
}

/** 批量管理：勾选几个，一起启用 / 暂停 / 删除 */
const batch = ref(false)
const picked = ref<Set<string>>(new Set())
// 全部删完了：退出批量管理（按钮已经不显示了，操作条不该留着）
watch(() => state.schedules.length, (n) => {
  if (!n) {
    batch.value = false
    picked.value = new Set()
  }
})
function toggleBatch() {
  batch.value = !batch.value
  picked.value = new Set()
}
function pick(id: string) {
  const next = new Set(picked.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  picked.value = next
}
const allPicked = computed(() => shown.value.length > 0 && shown.value.every((x) => picked.value.has(x.id)))
function pickAll() {
  picked.value = allPicked.value ? new Set() : new Set(shown.value.map((x) => x.id))
}
async function batchEnable(on: boolean) {
  busy.value = 'batch'
  try {
    for (const x of state.schedules.filter((x) => picked.value.has(x.id) && x.enabled !== on)) {
      await bridge.setScheduleEnabled(x.id, on)
    }
    toast(t(on ? 'ui.schedules.batch.enabled' : 'ui.schedules.batch.paused', { n: picked.value.size }))
  } catch (e) {
    fail(e)
  } finally {
    busy.value = ''
    await loadSchedules()
  }
}
async function batchDelete() {
  const n = picked.value.size
  if (!n || !window.confirm(t('ui.schedules.batch.deleteConfirm', { n }))) return
  busy.value = 'batch'
  try {
    for (const id of picked.value) await bridge.deleteSchedule(id)
    toast(t('ui.schedules.batch.deleted', { n }))
    picked.value = new Set()
  } catch (e) {
    fail(e)
  } finally {
    busy.value = ''
    await loadSchedules()
  }
}

/** 「新建」右边的下拉：空白新建 / 从模板新建 */
const newMenu = ref(false)
const pickingTemplate = ref(false)
function fromTemplate(x: (typeof templates)[number]) {
  pickingTemplate.value = false
  openNew(x)
}

const kinds: ScheduleKind[] = ['manual', 'hourly', 'daily', 'weekdays', 'weekly', 'monthly', 'once', 'folder']
const permissions: Permission[] = ['readonly', 'workspace', 'full']
const weekdays = [1, 2, 3, 4, 5, 6, 0]

/** 新建时可以从模板起步，照抄常见的工厂场景 */
/** 模板卡片可以带一张封面图（image，放在 public/schedule-templates/ 下）；没有图时显示图标 */
const templates: { key: string; icon: typeof FolderTree; kind: ScheduleKind; hour: number; minute: number; weekday?: number; dayOfMonth?: number; image?: string }[] = [
  { key: 'daily', icon: FolderTree, kind: 'weekdays' as ScheduleKind, hour: 8, minute: 30 },
  { key: 'report', icon: FileSpreadsheet, kind: 'weekly' as ScheduleKind, hour: 16, minute: 0, weekday: 5 },
  { key: 'cleanup', icon: Clock, kind: 'monthly' as ScheduleKind, hour: 9, minute: 0, dayOfMonth: 1 },
  { key: 'translate', icon: Languages, kind: 'daily' as ScheduleKind, hour: 17, minute: 0 },
  { key: 'attendance', icon: ClipboardCheck, kind: 'weekdays' as ScheduleKind, hour: 9, minute: 0 },
  { key: 'mail', icon: Mail, kind: 'weekdays' as ScheduleKind, hour: 8, minute: 0 },
  { key: 'maintenance', icon: Wrench, kind: 'weekly' as ScheduleKind, hour: 8, minute: 30, weekday: 1 },
  { key: 'inventory', icon: Package, kind: 'monthly' as ScheduleKind, hour: 16, minute: 0, dayOfMonth: 28 },
  { key: 'safety', icon: ShieldAlert, kind: 'weekdays' as ScheduleKind, hour: 7, minute: 45 },
]

const form = reactive({
  id: '',
  name: '',
  instructions: '',
  kind: 'daily' as ScheduleKind,
  hour: 9,
  minute: 0,
  weekday: 1,
  dayOfMonth: 1,
  at: '',
  watchPath: '',
  pattern: '',
  permission: 'workspace' as Permission,
  catchUp: true,
  rehearsal: false,
  enabled: true,
  /** 交给哪个团队（空 = 普通办事） */
  teamId: '',
  /** 预先授权：到点自动跑时不等人确认的范围 */
  preAuth: false,
  preAuthWorkspace: true,
  /** 可以操作的网站，一行一个（网址或域名都行，宿主换成主机名） */
  preAuthSites: '',
  /** 可以操作的桌面程序，一行一个（宿主换成进程名） */
  preAuthApps: '',
})

/** 团队模式开着、有能用的团队时，定时任务可以交给团队做 */
const teamChoices = computed(() => (state.app?.teams ? teams.list : []))
const teamName = (id?: string | null) => (id ? (teams.list.find((x) => x.id === id)?.name ?? '') : '')

const needsTime = computed(() => form.kind !== 'manual' && form.kind !== 'once' && form.kind !== 'hourly' && form.kind !== 'folder')
const canSave = computed(() =>
  form.name.trim().length > 0 && form.instructions.trim().length > 0 && (form.kind !== 'folder' || form.watchPath.trim().length > 0))

function openNew(template?: (typeof templates)[number]) {
  Object.assign(form, {
    id: '',
    name: template ? t(`ui.schedules.templates.${template.key}.name`) : '',
    instructions: template ? t(`ui.schedules.templates.${template.key}.instructions`) : '',
    kind: template?.kind ?? 'daily',
    hour: template?.hour ?? 9,
    minute: template?.minute ?? 0,
    weekday: template?.weekday ?? 1,
    dayOfMonth: template?.dayOfMonth ?? 1,
    at: localNow(60),
    watchPath: '',
    pattern: '',
    permission: 'workspace',
    catchUp: true,
    rehearsal: false,
    enabled: true,
    teamId: '',
    preAuth: false,
    preAuthWorkspace: true,
    preAuthSites: '',
    preAuthApps: '',
  })
  editing.value = form
}

function openEdit(task: ScheduledTask) {
  Object.assign(form, {
    id: task.id,
    name: task.name,
    instructions: task.instructions,
    kind: task.kind,
    hour: task.hour,
    minute: task.minute,
    weekday: task.weekday,
    dayOfMonth: task.dayOfMonth,
    at: task.at ? task.at.slice(0, 16) : localNow(60),
    watchPath: task.watchPath ?? '',
    pattern: task.pattern ?? '',
    permission: task.permission,
    catchUp: task.catchUp,
    rehearsal: task.rehearsal ?? false,
    enabled: task.enabled,
    teamId: task.teamId ?? '',
    preAuth: task.authorization?.enabled ?? false,
    preAuthWorkspace: task.authorization?.enabled ? task.authorization.workspace : true,
    preAuthSites: (task.authorization?.sites ?? []).join('\n'),
    preAuthApps: (task.authorization?.apps ?? []).join('\n'),
  })
  editing.value = form
}

/** datetime-local 需要本地时间字符串 */
function localNow(plusMinutes = 0) {
  const d = new Date(Date.now() + plusMinutes * 60000 - new Date().getTimezoneOffset() * 60000)
  return d.toISOString().slice(0, 16)
}

async function save() {
  if (!canSave.value) return
  busy.value = 'save'
  try {
    const { preAuth, preAuthWorkspace, preAuthSites, preAuthApps, ...rest } = form
    await bridge.saveSchedule({
      ...rest,
      at: form.kind === 'once' && form.at ? new Date(form.at).toISOString() : null,
      teamId: form.teamId || null,
      authorization: {
        enabled: preAuth,
        workspace: preAuth && preAuthWorkspace,
        sites: preAuth ? preAuthSites.split(/[\s,，;；]+/).map((x) => x.trim()).filter(Boolean) : [],
        apps: preAuth ? preAuthApps.split(/[\n,，;；]+/).map((x) => x.trim()).filter(Boolean) : [],
      },
    } as Partial<ScheduledTask>)
    editing.value = null
    await loadSchedules()
  } catch (e) {
    fail(e)
  } finally {
    busy.value = ''
  }
}

async function toggle(task: ScheduledTask) {
  await bridge.setScheduleEnabled(task.id, !task.enabled).catch(fail)
  await loadSchedules()
}

async function runNow(task: ScheduledTask) {
  busy.value = task.id
  try {
    const r = await bridge.runSchedule(task.id)
    if (!r.ok) {
      toast(r.message)
      return
    }
    toast(t('ui.schedules.started', { name: task.name }))
    if (r.conversationId) await openTask(r.conversationId)
  } catch (e) {
    fail(e)
  } finally {
    busy.value = ''
    await loadSchedules()
  }
}

async function confirmRemove() {
  const task = removing.value
  removing.value = null
  if (!task) return
  await bridge.deleteSchedule(task.id).catch(fail)
  await loadSchedules()
}

function describe(task: ScheduledTask) {
  const time = `${String(task.hour).padStart(2, '0')}:${String(task.minute).padStart(2, '0')}`
  switch (task.kind) {
    case 'manual':
      return t('ui.schedules.kinds.manual')
    case 'hourly':
      return t('ui.schedules.everyHour', { m: String(task.minute).padStart(2, '0') })
    case 'daily':
      return t('ui.schedules.everyDay', { time })
    case 'weekdays':
      return t('ui.schedules.everyWeekday', { time })
    case 'weekly':
      return t('ui.schedules.everyWeek', { day: t(`ui.schedules.weekdays.${task.weekday}`), time })
    case 'monthly':
      return t('ui.schedules.everyMonth', { day: task.dayOfMonth, time })
    case 'once':
      return task.at ? t('ui.schedules.onceAt', { at: when(task.at) }) : t('ui.schedules.kinds.once')
    case 'folder':
      return t('ui.schedules.onNewFile', { path: task.watchPath || '?' })
    default:
      return ''
  }
}

const when = (iso: string) => new Date(iso).toLocaleString([], { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
const statusText = (s: string) => (s ? t(`ui.schedules.status.${s}`, s) : '')

onMounted(() => {
  void firstLoad()
  // 从首页新手引导来的：直接打开「新建」，填好名字、内容、时间，员工确认权限后自己保存
  const draft = takeScheduleDraft()
  if (draft) {
    openNew()
    Object.assign(form, {
      name: draft.name ?? '',
      instructions: draft.instructions ?? '',
      kind: draft.kind ?? form.kind,
      hour: draft.hour ?? form.hour,
      minute: draft.minute ?? form.minute,
      weekday: draft.weekday ?? form.weekday,
      dayOfMonth: draft.dayOfMonth ?? form.dayOfMonth,
    })
    // 从「演示一遍」的技能来的：录制时去过的网站预先填进「预先授权」，员工看过再保存
    if (draft.authorization) {
      Object.assign(form, {
        preAuth: draft.authorization.enabled,
        preAuthWorkspace: draft.authorization.workspace,
        preAuthSites: draft.authorization.sites.join(' '),
        preAuthApps: (draft.authorization.apps ?? []).join('\n'),
      })
    }
  }
  if (state.app?.teams && !teams.list.length) void loadTeams()
})
</script>

<template>
  <div class="page-root">
    <div class="dialog" role="region" :aria-label="t('ui.schedules.title')">
      <header>
        <div class="badge"><CalendarClock :size="20" /></div>
        <div class="head-text">
          <h2>{{ t('ui.schedules.title') }}</h2>
          <p>{{ t('ui.schedules.subtitle') }}</p>
        </div>
        <div v-if="!editing" class="tools">
          <div v-if="searching" class="search">
            <Search :size="14" />
            <input v-model="query" :placeholder="t('ui.schedules.search')" autofocus @keydown.esc="closeSearch" />
            <button type="button" class="x" :aria-label="t('ui.schedules.searchClose')" @click="closeSearch"><X :size="13" /></button>
          </div>
          <button v-else type="button" class="icon-btn" :title="t('ui.schedules.search')" @click="searching = true"><Search :size="16" /></button>
          <button v-if="state.schedules.length" type="button" class="btn" :class="{ on: batch }" @click="toggleBatch">
            <SquareCheck :size="15" /> {{ batch ? t('ui.schedules.batch.done') : t('ui.schedules.batch.title') }}
          </button>
          <div class="split" @mouseleave="newMenu = false">
            <button type="button" class="btn primary" @click="openNew()"><Plus :size="15" /> {{ t('ui.schedules.new') }}</button>
            <button type="button" class="btn primary caret" :aria-label="t('ui.schedules.newMore')" @click="newMenu = !newMenu"><ChevronDown :size="15" /></button>
            <div v-if="newMenu" class="new-menu" role="menu">
              <button type="button" role="menuitem" @click="(newMenu = false), openNew()"><Plus :size="15" /> {{ t('ui.schedules.newBlank') }}</button>
              <button type="button" role="menuitem" @click="(newMenu = false), (pickingTemplate = true)"><LayoutTemplate :size="15" /> {{ t('ui.schedules.fromTemplate') }}</button>
            </div>
          </div>
        </div>
      </header>

      <!-- 分类：全部 / 进行中 / 已暂停 -->
      <nav v-if="!editing && state.schedules.length" class="tabs">
        <button v-for="k in (['all', 'active', 'paused'] as const)" :key="k" type="button" :class="{ on: tab === k }" @click="tab = k">
          {{ t(`ui.schedules.tabs.${k}`) }} <span>({{ counts[k] }})</span>
        </button>
      </nav>
      <!-- 批量管理的操作条 -->
      <div v-if="!editing && batch" class="batch-bar">
        <label class="pick-all"><input type="checkbox" :checked="allPicked" @change="pickAll" /> {{ t('ui.schedules.batch.all') }}</label>
        <span class="picked">{{ t('ui.schedules.batch.picked', { n: picked.size }) }}</span>
        <span class="spacer" />
        <button type="button" class="btn" :disabled="!picked.size || busy === 'batch'" @click="batchEnable(true)"><Play :size="14" /> {{ t('ui.schedules.batch.enable') }}</button>
        <button type="button" class="btn" :disabled="!picked.size || busy === 'batch'" @click="batchEnable(false)"><Pause :size="14" /> {{ t('ui.schedules.batch.pause') }}</button>
        <button type="button" class="btn danger" :disabled="!picked.size || busy === 'batch'" @click="batchDelete"><Trash2 :size="14" /> {{ t('ui.schedules.batch.delete') }}</button>
      </div>

      <!-- 新建 / 编辑 -->
      <div v-if="editing" class="body form">
        <label class="field">
          <span>{{ t('ui.schedules.name') }}</span>
          <input v-model="form.name" maxlength="100" :placeholder="t('ui.schedules.namePlaceholder')" />
        </label>
        <label class="field">
          <span>{{ t('ui.schedules.instructions') }}</span>
          <textarea v-model="form.instructions" rows="4" maxlength="4000" :placeholder="t('ui.schedules.instructionsPlaceholder')" />
          <small>{{ t('ui.schedules.instructionsHint') }}</small>
        </label>

        <div class="row">
          <label class="field">
            <span>{{ t('ui.schedules.frequency') }}</span>
            <select v-model="form.kind">
              <option v-for="k in kinds" :key="k" :value="k">{{ t(`ui.schedules.kinds.${k}`) }}</option>
            </select>
          </label>
          <label v-if="form.kind === 'weekly'" class="field">
            <span>{{ t('ui.schedules.weekday') }}</span>
            <select v-model.number="form.weekday">
              <option v-for="d in weekdays" :key="d" :value="d">{{ t(`ui.schedules.weekdays.${d}`) }}</option>
            </select>
          </label>
          <label v-if="form.kind === 'monthly'" class="field">
            <span>{{ t('ui.schedules.dayOfMonth') }}</span>
            <select v-model.number="form.dayOfMonth">
              <option v-for="d in 31" :key="d" :value="d">{{ d }}</option>
            </select>
          </label>
          <label v-if="needsTime" class="field narrow">
            <span>{{ t('ui.schedules.time') }}</span>
            <span class="time">
              <select v-model.number="form.hour">
                <option v-for="h in 24" :key="h" :value="h - 1">{{ String(h - 1).padStart(2, '0') }}</option>
              </select>
              :
              <select v-model.number="form.minute">
                <option v-for="m in [0, 10, 15, 20, 30, 40, 45, 50]" :key="m" :value="m">{{ String(m).padStart(2, '0') }}</option>
              </select>
            </span>
          </label>
          <label v-if="form.kind === 'hourly'" class="field narrow">
            <span>{{ t('ui.schedules.minute') }}</span>
            <select v-model.number="form.minute">
              <option v-for="m in [0, 10, 15, 20, 30, 40, 45, 50]" :key="m" :value="m">{{ String(m).padStart(2, '0') }}</option>
            </select>
          </label>
          <label v-if="form.kind === 'once'" class="field">
            <span>{{ t('ui.schedules.at') }}</span>
            <input v-model="form.at" type="datetime-local" />
          </label>
        </div>
        <template v-if="form.kind === 'folder'">
          <label class="field">
            <span>{{ t('ui.schedules.watchPath') }}</span>
            <input v-model="form.watchPath" :placeholder="t('ui.schedules.watchPathPlaceholder')" />
          </label>
          <label class="field">
            <span>{{ t('ui.schedules.pattern') }}</span>
            <input v-model="form.pattern" placeholder="*.xlsx;*.csv" />
            <small>{{ t('ui.schedules.folderHint') }}</small>
          </label>
        </template>

        <label v-if="teamChoices.length" class="field">
          <span>{{ t('ui.schedules.team') }}</span>
          <select v-model="form.teamId">
            <option value="">{{ t('ui.schedules.noTeam') }}</option>
            <option v-for="tm in teamChoices" :key="tm.id" :value="tm.id">{{ tm.name }}</option>
          </select>
          <small>{{ t('ui.schedules.teamHint') }}</small>
        </label>

        <label class="field">
          <span>{{ t('ui.permission.title') }}</span>
          <select v-model="form.permission">
            <option v-for="p in permissions" :key="p" :value="p">{{ t(`ui.permission.${p}`) }}</option>
          </select>
          <small>{{ t('ui.schedules.permissionHint') }}</small>
        </label>

        <label class="check">
          <input v-model="form.catchUp" type="checkbox" />
          <span>
            <strong>{{ t('ui.schedules.catchUp') }}</strong>
            <small>{{ t('ui.schedules.catchUpHint') }}</small>
          </span>
        </label>

        <label class="check">
          <input v-model="form.rehearsal" type="checkbox" />
          <span>
            <strong>{{ t('ui.schedules.rehearsal') }}</strong>
            <small>{{ t('ui.schedules.rehearsalHint') }}</small>
          </span>
        </label>

        <!-- 预先授权：到点自动跑时，这个范围里的操作不再等人点「允许」；范围外的跳过并写进结果 -->
        <label class="check">
          <input v-model="form.preAuth" type="checkbox" />
          <span>
            <strong>{{ t('ui.schedules.preAuth') }}</strong>
            <small>{{ t('ui.schedules.preAuthHint') }}</small>
          </span>
        </label>
        <div v-if="form.preAuth" class="pre-auth">
          <label class="check">
            <input v-model="form.preAuthWorkspace" type="checkbox" />
            <span>
              <strong>{{ t('ui.schedules.preAuthWorkspace') }}</strong>
              <small>{{ t('ui.schedules.preAuthWorkspaceHint') }}</small>
            </span>
          </label>
          <label class="field">
            <span>{{ t('ui.schedules.preAuthSites') }}</span>
            <textarea v-model="form.preAuthSites" rows="3" :placeholder="t('ui.schedules.preAuthSitesPlaceholder')" />
            <small class="hint">{{ t('ui.schedules.preAuthSitesHint') }}</small>
          </label>
          <label class="field">
            <span>{{ t('ui.schedules.preAuthApps') }}</span>
            <textarea v-model="form.preAuthApps" rows="2" :placeholder="t('ui.schedules.preAuthAppsPlaceholder')" />
            <small class="hint">{{ t('ui.schedules.preAuthAppsHint') }}</small>
          </label>
        </div>

        <div class="actions">
          <button type="button" class="btn" @click="editing = null">{{ t('ui.fullAccess.cancel') }}</button>
          <button type="button" class="btn primary" :disabled="!canSave || busy === 'save'" @click="save">
            <component :is="busy === 'save' ? Loader2 : Check" :size="15" :class="{ spin: busy === 'save' }" />
            {{ t('ui.schedules.save') }}
          </button>
        </div>
      </div>

      <!-- 列表 -->
      <div v-else class="body">
        <BrandLoader v-if="loading && !state.schedules.length" class="loader" :text="t('ui.common.loading').replace(/[.…]+$/, '')" />
        <div v-else-if="loadError && !state.schedules.length" class="load-failed">
          <p>{{ t('ui.common.loadFailed', { msg: loadError }) }}</p>
          <button type="button" class="btn" @click="firstLoad">{{ t('ui.common.retry') }}</button>
        </div>
        <div v-else-if="state.schedules.length" class="grid">
          <p v-if="!shown.length" class="none">{{ t('ui.schedules.noMatch') }}</p>
          <div v-for="task in shown" :key="task.id" class="card" :class="{ off: !task.enabled, picked: batch && picked.has(task.id) }" @click="batch && pick(task.id)">
            <div class="row-main">
              <input v-if="batch" type="checkbox" class="pick" :checked="picked.has(task.id)" @click.stop="pick(task.id)" />
              <span class="ico"><CalendarClock :size="16" /></span>
              <span class="main">
                <strong>{{ task.name }}<span v-if="task.rehearsal" class="rehearsal">{{ t('ui.schedules.rehearsalBadge') }}</span><span v-if="task.authorization?.enabled" class="rehearsal" :title="t('ui.schedules.preAuthHint')">{{ t('ui.schedules.preAuthBadge') }}</span><span v-if="teamName(task.teamId)" class="rehearsal">{{ t('ui.schedules.teamBadge', { name: teamName(task.teamId) }) }}</span></strong>
                <small class="ins">{{ task.instructions }}</small>
                <small class="meta">
                  <Clock :size="11" />{{ describe(task) }}
                  <template v-if="task.enabled && task.nextRunAt">· {{ t('ui.schedules.next', { at: when(task.nextRunAt) }) }}</template>
                </small>
              </span>
              <span v-if="task.lastStatus" class="status" :class="task.lastStatus">{{ statusText(task.lastStatus) }}</span>
              <button
                type="button"
                class="switch"
                role="switch"
                :aria-checked="task.enabled"
                :class="{ on: task.enabled }"
                :title="t('ui.skills.toggle')"
                @click="toggle(task)"
              >
                <i />
              </button>
            </div>
            <div v-if="!batch" class="row-actions">
              <button type="button" class="btn" :disabled="busy === task.id" @click="runNow(task)">
                <component :is="busy === task.id ? Loader2 : Play" :size="14" :class="{ spin: busy === task.id }" />
                {{ t('ui.schedules.runNow') }}
              </button>
              <button type="button" class="btn" @click="openEdit(task)">{{ t('ui.common.edit') }}</button>
              <button
                v-if="task.lastConversationId"
                type="button"
                class="btn"
                @click="openTask(task.lastConversationId!)"
              >
                {{ t('ui.schedules.lastRun') }}
              </button>
              <span class="spacer" />
              <small v-if="task.runCount" class="count">{{ t('ui.schedules.runCount', { n: task.runCount }) }}</small>
              <button type="button" class="mini" :title="t('menu.delete')" @click="removing = task"><Trash2 :size="14" /></button>
            </div>
          </div>
        </div>

        <template v-else>
          <!-- 空状态：吉祥物 + 闹钟角标，轻轻浮动（参照 WorkBuddy，动画淡入下落） -->
          <div class="empty-state">
            <div class="art" aria-hidden="true">
              <span class="halo" />
              <KnitMark :size="64" class="mascot" />
              <span class="clock"><CalendarClock :size="18" /></span>
              <Sparkles :size="14" class="spark s1" />
              <Sparkles :size="10" class="spark s2" />
            </div>
            <strong>{{ t('ui.schedules.emptyTitle') }}</strong>
            <small>{{ t('ui.schedules.emptyHint') }}</small>
          </div>
          <h3 class="try-title">{{ t('ui.schedules.templatesTitle') }}</h3>
          <div class="try-grid">
            <button v-for="(x, i) in templates" :key="x.key" type="button" class="try" :style="{ animationDelay: 120 + i * 45 + 'ms' }" @click="openNew(x)">
              <span class="try-head">
                <span class="try-ico"><component :is="x.icon" :size="16" /></span>
                <strong>{{ t(`ui.schedules.templates.${x.key}.name`) }}</strong>
              </span>
              <small>{{ t(`ui.schedules.templates.${x.key}.instructions`) }}</small>
            </button>
          </div>
        </template>
      </div>

      <footer>
        <span class="note"><CircleAlert :size="13" /> {{ t('ui.schedules.footer') }}</span>
      </footer>

      <!-- 从模板新建 -->
      <div v-if="pickingTemplate" class="tpl-scrim" @click.self="pickingTemplate = false">
        <div class="tpl-dialog" role="dialog" :aria-label="t('ui.schedules.fromTemplate')">
          <header class="tpl-head">
            <strong>{{ t('ui.schedules.fromTemplate') }}</strong>
            <button type="button" class="x" :aria-label="t('ui.schedules.searchClose')" @click="pickingTemplate = false"><X :size="16" /></button>
          </header>
          <div class="tpl-grid">
            <button v-for="x in templates" :key="x.key" type="button" class="tpl" @click="fromTemplate(x)">
              <span class="cover">
                <img v-if="x.image" :src="x.image" alt="" />
                <component :is="x.icon" v-else :size="28" />
              </span>
              <strong>{{ t(`ui.schedules.templates.${x.key}.name`) }}</strong>
              <small>{{ t(`ui.schedules.templates.${x.key}.instructions`) }}</small>
            </button>
          </div>
        </div>
      </div>
    </div>

    <div v-if="removing" class="scrim inner" @mousedown.self="removing = null">
      <div class="confirm" role="alertdialog">
        <h3>{{ t('ui.schedules.deleteTitle', { name: removing.name }) }}</h3>
        <div class="actions">
          <button type="button" class="btn" @click="removing = null">{{ t('ui.fullAccess.cancel') }}</button>
          <button type="button" class="btn danger" @click="confirmRemove">{{ t('menu.delete') }}</button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  padding: 16px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
}
.scrim.inner {
  z-index: 70;
}
/* 主区域页面（侧栏选中后显示在右侧，和资料库、插件页一样，不是弹窗） */
.page-root {
  position: relative;
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background: var(--loom);
}
.dialog {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  width: 100%;
  padding: 16px 28px 12px;
}
header {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-bottom: 8px;
}
.badge {
  display: grid;
  place-items: center;
  flex: none;
  width: 40px;
  height: 40px;
  border-radius: 12px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.head-text {
  flex: 1;
  min-width: 0;
}
h2 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 600;
}
.head-text p {
  margin: 2px 0 0;
  font-size: var(--t-sm);
  color: var(--ink-faint);
}
h3 {
  margin: 18px 0 10px;
  font-size: var(--t-sm);
  font-weight: 600;
  color: var(--ink-soft);
}
.body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 10px 2px;
}
/* 任务卡片网格（同专家页）：有多宽排多少列 */
/* ---------- 空状态 + 试试这些常用任务 ---------- */
.empty-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 6px;
  padding: 28px 0 20px;
  animation: fade-down 420ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
}
.empty-state strong {
  margin-top: 10px;
  color: var(--ink-soft);
  font-size: var(--t-md, 15px);
}
.empty-state small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.art {
  position: relative;
  display: grid;
  place-items: center;
  width: 112px;
  height: 112px;
}
.art .halo {
  position: absolute;
  inset: 8px;
  border-radius: 50%;
  background: radial-gradient(circle, color-mix(in srgb, var(--indigo) 22%, transparent) 0%, transparent 70%);
  animation: breathe 3.2s ease-in-out infinite;
}
.art .mascot {
  position: relative;
  animation: float 3.2s ease-in-out infinite;
}
.art .clock {
  position: absolute;
  right: 10px;
  bottom: 14px;
  display: grid;
  place-items: center;
  width: 30px;
  height: 30px;
  border: 2px solid var(--cloth);
  border-radius: 50%;
  background: var(--indigo);
  color: #fff;
  box-shadow: 0 4px 12px color-mix(in srgb, var(--indigo) 40%, transparent);
  animation: tick 3.2s ease-in-out infinite;
}
.art .spark {
  position: absolute;
  color: var(--amber, #e5a50a);
  animation: twinkle 2.4s ease-in-out infinite;
}
.art .s1 {
  top: 10px;
  left: 14px;
}
.art .s2 {
  top: 26px;
  right: 14px;
  animation-delay: 1.2s;
}
.try-title {
  margin: 8px 0 12px;
  color: var(--ink);
  font-size: var(--t-md, 15px);
  animation: fade-up 360ms ease-out 80ms both;
}
.try-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(260px, 1fr));
  gap: 12px;
}
.try {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-width: 0;
  padding: 14px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--loom);
  text-align: left;
  transition: transform 160ms ease, border-color 160ms ease, box-shadow 160ms ease, background 160ms ease;
  animation: fade-up 380ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
}
.try:hover {
  transform: translateY(-2px);
  border-color: color-mix(in srgb, var(--indigo) 55%, var(--line));
  background: var(--cloth);
  box-shadow: 0 8px 22px color-mix(in srgb, var(--ink) 10%, transparent);
}
.try:active {
  transform: translateY(0) scale(0.99);
}
.try-head {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
}
.try-ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 8px;
  background: var(--indigo-wash);
  color: var(--indigo);
  transition: transform 160ms ease;
}
.try:hover .try-ico {
  transform: rotate(-8deg) scale(1.06);
}
.try strong {
  overflow: hidden;
  color: var(--ink);
  font-size: var(--t-sm);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.try small {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
/* 列表卡片、分类切换也带一点进场动画 */
.grid .card {
  animation: fade-up 300ms ease-out both;
}
.tpl {
  animation: fade-up 300ms ease-out both;
}
.tpl-dialog,
.new-menu {
  animation: fade-down 200ms ease-out both;
}
@keyframes fade-down {
  from {
    opacity: 0;
    transform: translateY(-10px);
  }
}
@keyframes fade-up {
  from {
    opacity: 0;
    transform: translateY(10px);
  }
}
@keyframes float {
  50% {
    transform: translateY(-5px);
  }
}
@keyframes breathe {
  50% {
    transform: scale(1.08);
    opacity: 0.7;
  }
}
@keyframes tick {
  0%,
  70%,
  100% {
    transform: rotate(0);
  }
  76% {
    transform: rotate(-14deg);
  }
  82% {
    transform: rotate(12deg);
  }
  88% {
    transform: rotate(-6deg);
  }
}
@keyframes twinkle {
  50% {
    opacity: 0.25;
    transform: scale(0.7);
  }
}
@media (prefers-reduced-motion: reduce) {
  .empty-state,
  .try,
  .try-title,
  .grid .card,
  .tpl,
  .tpl-dialog,
  .new-menu,
  .art * {
    animation: none !important;
  }
}
.tools {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-left: auto;
}
.icon-btn {
  display: grid;
  place-items: center;
  width: 32px;
  height: 32px;
  border-radius: 8px;
  color: var(--ink-soft);
}
.icon-btn:hover {
  background: var(--chip);
}
.search {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 32px;
  padding: 0 8px;
  border: 1px solid var(--line);
  border-radius: 8px;
  color: var(--ink-faint);
}
.search input {
  width: 160px;
  border: 0;
  background: transparent;
  color: var(--ink);
  outline: none;
}
.search .x,
.tpl-head .x {
  display: grid;
  place-items: center;
  color: var(--ink-faint);
}
.btn.on {
  border-color: var(--indigo);
  color: var(--indigo);
}
.split {
  position: relative;
  display: flex;
}
.split > .btn.primary:first-child {
  border-top-right-radius: 0;
  border-bottom-right-radius: 0;
}
.split > .btn.caret {
  padding: 0 6px;
  border-left: 1px solid color-mix(in srgb, var(--cloth) 35%, transparent);
  border-top-left-radius: 0;
  border-bottom-left-radius: 0;
}
.new-menu {
  position: absolute;
  top: calc(100% + 4px);
  right: 0;
  z-index: 20;
  min-width: 168px;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.new-menu button {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  height: 34px;
  padding: 0 10px;
  border-radius: 7px;
  color: var(--ink);
  font-size: var(--t-sm);
}
.new-menu button:hover {
  background: var(--chip);
}
.tabs {
  display: flex;
  gap: 6px;
  padding: 0 24px 10px;
}
.tabs button {
  height: 30px;
  padding: 0 12px;
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.tabs button span {
  color: var(--ink-faint);
}
.tabs button.on {
  background: var(--chip);
  color: var(--ink);
  font-weight: 600;
}
.batch-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin: 0 24px 10px;
  padding: 8px 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--loom);
  font-size: var(--t-sm);
}
.batch-bar .pick-all {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.batch-bar .picked {
  color: var(--ink-faint);
}
.batch-bar .spacer {
  flex: 1;
}
.card.picked {
  border-color: var(--indigo);
}
.pick {
  flex: none;
  margin-right: 4px;
  accent-color: var(--indigo);
}
.none {
  grid-column: 1 / -1;
  color: var(--ink-faint);
  text-align: center;
}
.tpl-scrim {
  position: fixed;
  inset: 0;
  z-index: 80;
  display: grid;
  place-items: center;
  background: rgb(0 0 0 / 35%);
}
.tpl-dialog {
  width: min(760px, calc(100vw - 32px));
  max-height: calc(100vh - 64px);
  overflow: auto;
  padding: 16px 18px 18px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.tpl-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 12px;
  padding: 0;
  border: 0;
}
.tpl-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(210px, 1fr));
  gap: 12px;
}
.tpl {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 10px;
  border: 1px solid var(--line);
  border-radius: 12px;
  text-align: left;
}
.tpl:hover {
  border-color: var(--indigo);
}
.tpl .cover {
  display: grid;
  place-items: center;
  height: 110px;
  margin-bottom: 4px;
  overflow: hidden;
  border-radius: 8px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.tpl .cover img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}
.tpl strong {
  color: var(--ink);
  font-size: var(--t-sm);
}
.tpl small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(420px, 1fr));
  gap: 12px;
}
.body.form {
  max-width: 860px;
}
.templates {
  max-width: 1100px;
}
.card {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  transition:
    border-color 120ms,
    box-shadow 120ms;
}
.card:hover {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  box-shadow: var(--shadow-card);
}
/* 卡片高度按同一行最高的那张撑齐，操作按钮贴底对齐 */
.card .row-actions {
  margin-top: auto;
}
.card.off .main {
  opacity: 0.55;
}
.row-main {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 11px 12px 8px;
}
.ico {
  display: grid;
  place-items: center;
  flex: none;
  width: 30px;
  height: 30px;
  border-radius: 8px;
  background: var(--cloth-sunk);
  color: var(--ink-faint);
}
.main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.main strong {
  font-size: var(--t-sm);
  font-weight: 600;
}
.ins {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
}
.meta {
  display: flex;
  align-items: center;
  gap: 5px;
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-soft);
}
.status {
  flex: none;
  padding: 1px 8px;
  border-radius: 9px;
  background: var(--cloth-sunk);
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
}
.status.ok {
  background: var(--thread-wash);
  color: var(--thread);
}
.status.rehearsed {
  background: var(--cloth-sunk);
  color: var(--indigo);
}
.pre-auth {
  display: flex;
  flex-direction: column;
  gap: 10px;
  margin: -4px 0 4px 28px;
  padding-left: 12px;
  border-left: 2px solid var(--line);
}
.pre-auth .hint {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.rehearsal {
  margin-left: 6px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--cloth-sunk);
  color: var(--indigo);
  font-size: var(--t-xs);
  font-weight: 500;
}
.status.failed {
  background: var(--red-wash);
  color: var(--red);
}
.status.running {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.switch {
  position: relative;
  flex: none;
  width: 38px;
  height: 21px;
  border-radius: 11px;
  background: var(--line-strong);
  transition: background 140ms;
}
.switch i {
  position: absolute;
  top: 3px;
  left: 3px;
  width: 15px;
  height: 15px;
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.2);
  transition: transform 140ms;
}
.switch.on {
  background: var(--indigo);
}
.switch.on i {
  transform: translateX(17px);
}
.row-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 12px 10px 52px;
}
.row-actions .btn {
  height: 28px;
  padding: 0 10px;
  font-size: var(--t-xs);
}
.count {
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
}
.mini {
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.mini:hover {
  background: var(--line);
  color: var(--red);
}
.empty {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  margin: 26px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.templates {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
  gap: 8px;
}
.template {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: var(--r-md);
  text-align: left;
}
.template:hover {
  border-color: var(--indigo);
  background: var(--indigo-wash);
}
.template .text {
  display: flex;
  flex-direction: column;
  gap: 3px;
  min-width: 0;
}
.template strong {
  font-size: var(--t-sm);
  font-weight: 500;
}
.template small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  line-height: 1.45;
  overflow: hidden;
  text-overflow: ellipsis;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
}
.form {
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.field {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
  flex: 1;
}
.field > span {
  font-size: var(--t-sm);
  font-weight: 500;
}
.field small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.field input,
.field textarea,
.field select {
  padding: 8px 11px;
  border: 1px solid var(--line-strong);
  border-radius: var(--r-sm);
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-sm);
  font-family: inherit;
  outline: 0;
}
.field textarea {
  resize: vertical;
  line-height: 1.6;
}
.field input:focus,
.field textarea:focus,
.field select:focus {
  border-color: var(--indigo);
}
.field.narrow {
  flex: 0 0 auto;
}
.time {
  display: flex;
  align-items: center;
  gap: 4px;
}
.row {
  display: flex;
  gap: 10px;
  align-items: flex-end;
}
.check {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 10px 12px;
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
  cursor: pointer;
}
.check input {
  margin-top: 2px;
  width: 16px;
  height: 16px;
  accent-color: var(--indigo);
}
.check span {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.check strong {
  font-size: var(--t-sm);
  font-weight: 500;
}
.check small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
footer {
  display: flex;
  align-items: center;
  gap: 10px;
  padding-top: 12px;
  border-top: 1px solid var(--line);
}
.note {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.spacer {
  flex: 1;
}
.confirm {
  width: min(400px, 100%);
  padding: 22px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.confirm h3 {
  margin: 0 0 18px;
  font-size: var(--t-lg);
  font-weight: 600;
}
.spin {
  animation: spin 900ms linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@keyframes pop {
  from {
    opacity: 0;
    transform: translateY(6px) scale(0.98);
  }
}
</style>
