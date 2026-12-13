<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Boxes, Check, ChevronDown, ChevronRight, Eye, FileText, KeyRound, Lightbulb, Link2, Loader2, MoreHorizontal, Package, Pencil, Plug, Plus, RefreshCw, Search, Star, Trash2, TriangleAlert, Unplug, UserRound, X } from '@lucide/vue'
import FilterSelect from './FilterSelect.vue'
import { bridge } from '../bridge'
import { loadMcp, state, toast } from '../store'
import { renderMarkdown } from '../markdown'
import type { McpVendor } from '../types'
import KnitMark from './KnitMark.vue'
import VendorIcon from './VendorIcon.vue'
import AddConnectorDialog from '../features/connectors/AddConnectorDialog.vue'
import { deleteMyConnector, findMine, loadMyConnectors, myConnectors } from '../features/connectors/store'
import type { UserConnector } from '../types'

/**
 * MCP 连接器：管理员在后台上架的厂商，一张张卡片排开；点卡片看介绍，点「连接」就能用。
 * 和「技能」是两个入口、两套数据——技能是装在本机的说明书，连接器是在线服务。
 * IT 给这台电脑打开了「员工自己添加连接器」（docs/user-connectors.md）时，右上角多一个「添加连接器」：
 * 搜 MCP 官方目录或者填网址，加进来的只这台电脑能用，来源显示「我添加的」。
 */
const emit = defineEmits<{ use: [text: string] }>()
const { t } = useI18n()

const keyword = ref('')
/** 上面的标签：连接广场 / 已连接 / 需处理（连接失败、要重新登录） */
const filter = ref<'all' | 'connected' | 'attention'>('all')
/** 选中的分类；'' = 全部 */
const category = ref('')
const sortBy = ref<'' | 'name' | 'connected'>('')
const source = ref<'' | 'global' | 'plugin' | 'user'>('')
const status = ref<'' | 'connected' | 'notConnected' | 'attention'>('')
const groupsExpanded = ref(false)
const openId = ref<string | null>(null)
const refreshing = ref(false)
const values = reactive<Record<string, string>>({})
const reveal = reactive<Record<string, boolean>>({})
const message = ref('')
const working = ref(false)
const toolsOpen = ref(false)

const busy = (v: McpVendor) => v.status === 'connecting' || v.status === 'authorizing'
const connected = (v: McpVendor) => v.status === 'connected'
const failedOf = (v: McpVendor) => v.status === 'failed' || v.status === 'needsauth'
const sourceOf = (v: McpVendor) => (v.sourceType === 'plugin' ? 'plugin' : v.sourceType === 'user' ? 'user' : 'global')

function matchesStatus(v: McpVendor, s: string) {
  if (s === 'connected') return connected(v)
  if (s === 'notConnected') return !connected(v) && !failedOf(v)
  if (s === 'attention') return failedOf(v)
  return true
}

/** 标签 + 搜索 + 来源 / 状态筛选之后（分类之前）：分类按钮上的数字按这个算 */
const searched = computed(() => {
  const q = keyword.value.trim().toLowerCase()
  return state.mcp.filter(
    (v) =>
      (filter.value === 'all' || (filter.value === 'connected' ? v.enabled : failedOf(v))) &&
      (!source.value || sourceOf(v) === source.value) &&
      matchesStatus(v, status.value) &&
      (!q || `${v.name} ${v.id} ${v.description} ${v.publisher} ${v.category}`.toLowerCase().includes(q)),
  )
})
const list = computed(() => {
  const l = searched.value.filter((v) => !category.value || (v.category || '') === category.value)
  if (sortBy.value === 'name') return l.slice().sort((a, b) => a.name.localeCompare(b.name))
  if (sortBy.value === 'connected') return l.slice().sort((a, b) => Number(connected(b)) - Number(connected(a)))
  return l
})
/** 分类按上架顺序去重；只有一个分类（或都没填）时不显示分类条和组合 */
const categories = computed(() => {
  const seen: string[] = []
  for (const v of state.mcp) if (v.category && !seen.includes(v.category)) seen.push(v.category)
  return seen
})
const showCategories = computed(() => categories.value.length > 1)
const connectedCount = computed(() => state.mcp.filter((v) => v.enabled).length)
const attentionCount = computed(() => state.mcp.filter(failedOf).length)

/** 分类的颜色：按名字算一个固定色（同一个分类每次都一样） */
const HUES = ['#1e66fd', '#12a37a', '#f08c1a', '#7c5cff', '#0ea5c6', '#e5486b', '#c58b12', '#4f63d9']
function hueOf(name: string) {
  let h = 0
  for (const ch of name) h = (h * 31 + ch.charCodeAt(0)) >>> 0
  return HUES[h % HUES.length]
}
const tint = (c: string) => ({ '--hue': c ? hueOf(c) : 'var(--indigo)' })

/** 精选连接器组合：按分类分组（真实数据，不另编套件），一行四张，「查看更多」展开 */
const groups = computed(() =>
  categories.value.map((c) => {
    const vs = state.mcp.filter((v) => v.category === c)
    return { name: c, vendors: vs, total: vs.length, done: vs.filter(connected).length }
  }),
)
const shownGroups = computed(() => (groupsExpanded.value ? groups.value : groups.value.slice(0, 4)))
const showGroups = computed(() => showCategories.value && filter.value === 'all' && !category.value && !keyword.value.trim() && !source.value && !status.value)
const listAnchor = ref<HTMLElement>()
function viewGroup(c: string) {
  category.value = c
  listAnchor.value?.scrollIntoView({ behavior: 'smooth', block: 'start' })
}

const sortOptions = computed(() => [
  { value: '', label: t('ui.mcp.sort.recommended') },
  { value: 'name', label: t('ui.mcp.sort.name') },
  { value: 'connected', label: t('ui.mcp.sort.connected') },
])
const sourceOptions = computed(() => [
  { value: '', label: t('ui.mcp.source.all') },
  { value: 'global', label: t('ui.mcp.source.global') },
  { value: 'plugin', label: t('ui.mcp.source.plugin') },
  ...(myConnectors.enabled || state.mcp.some((v) => v.sourceType === 'user') ? [{ value: 'user', label: t('ui.mcp.source.user') }] : []),
])
const statusOptions = computed(() => [
  { value: '', label: t('ui.mcp.statusFilter.all') },
  { value: 'connected', label: t('ui.mcp.statusFilter.connected') },
  { value: 'notConnected', label: t('ui.mcp.statusFilter.notConnected') },
  { value: 'attention', label: t('ui.mcp.statusFilter.attention') },
])
const filtering = computed(() => !!(keyword.value.trim() || category.value || source.value || status.value || filter.value !== 'all'))
function clearFilters() {
  keyword.value = ''
  category.value = ''
  source.value = ''
  status.value = ''
  filter.value = 'all'
}

const current = computed(() => state.mcp.find((v) => v.id === openId.value) ?? null)
/** 员工要自己填的项：管理员预填了的不显示 */
const inputs = computed(() => current.value?.fields.filter((f) => !f.preset) ?? [])

async function refresh() {
  refreshing.value = true
  await loadMcp(true)
  refreshing.value = false
}
onMounted(() => {
  void loadMcp(true)
  void loadMyConnectors()
  window.addEventListener('flyknit:escape', onEscape)
})
onBeforeUnmount(() => window.removeEventListener('flyknit:escape', onEscape))

/** Esc（全局快捷键，见 App.vue 的 chat.stop）：详情开着就关详情，告诉 App 已经处理了 */
function onEscape(e: Event) {
  if (adding.value) {
    e.preventDefault()
    adding.value = false
  } else if (openId.value) {
    e.preventDefault()
    closeDetail()
  }
}

function open(v: McpVendor) {
  openId.value = v.id
  message.value = v.status === 'failed' || v.status === 'needsauth' ? v.error : ''
  toolsOpen.value = false
  for (const k of Object.keys(values)) delete values[k]
  for (const f of v.fields) values[f.key] = f.secret ? '' : f.value
}
function closeDetail() {
  openId.value = null
}

/** 卡片上的「+」：不用填东西的直接连，要填的先打开详情 */
function quickConnect(v: McpVendor) {
  if (connected(v) || busy(v)) return open(v)
  const missing = v.fields.some((f) => !f.preset && f.required && !f.hasValue)
  if (missing || v.auth === 'oauth') return open(v)
  void connect(v)
}

async function connect(v: McpVendor) {
  working.value = true
  message.value = ''
  try {
    const r = await bridge.connectMcp(v.id, { ...values })
    if (r.vendor) replace(r.vendor)
    if (r.ok) {
      toast(t('ui.mcp.connectedToast', { name: v.name, n: r.vendor?.tools.length ?? 0 }))
      for (const f of v.fields) if (f.secret) values[f.key] = ''
    } else {
      if (openId.value !== v.id) open(v) // 卡片上直接点「+」失败的，打开详情把原因摆出来
      message.value = r.message
    }
  } catch (e) {
    message.value = e instanceof Error ? e.message : String(e)
  } finally {
    working.value = false
  }
}

async function cancel(v: McpVendor) {
  await bridge.cancelMcp(v.id).catch(() => {})
}

async function disconnect(v: McpVendor, forget: boolean) {
  const r = await bridge.disconnectMcp(v.id, forget).catch((e) => {
    toast(e instanceof Error ? e.message : String(e))
    return null
  })
  if (r) replace(r)
  message.value = ''
}

function replace(v: McpVendor) {
  const i = state.mcp.findIndex((x) => x.id === v.id)
  if (i >= 0) state.mcp[i] = v
}

function useExample(text: string) {
  emit('use', text)
}

// ---------- 自己添加的连接器 ----------
/** 添加 / 修改的弹窗：true = 新加；对象 = 修改这一个 */
const adding = ref<boolean>(false)
const editing = ref<UserConnector | null>(null)
const removing = ref(false)
const mine = (v: McpVendor) => v.sourceType === 'user'
function startAdd() {
  editing.value = null
  adding.value = true
}
function startEdit(v: McpVendor) {
  editing.value = findMine(v.id)
  if (!editing.value) return toast(t('ui.mcp.custom.notFound'))
  adding.value = true
}
function onSaved(id: string) {
  const wasEditing = !!editing.value
  adding.value = false
  editing.value = null
  toast(t(wasEditing ? 'ui.mcp.custom.savedEditToast' : 'ui.mcp.custom.savedToast'))
  const v = state.mcp.find((x) => x.id === id)
  if (v) open(v)
}
async function remove(v: McpVendor) {
  if (!window.confirm(t('ui.mcp.custom.deleteConfirm', { name: v.name }))) return
  removing.value = true
  try {
    await deleteMyConnector(v.id)
    closeDetail()
    toast(t('ui.mcp.custom.deletedToast', { name: v.name }))
  } catch (e) {
    toast(e instanceof Error ? e.message : String(e))
  } finally {
    removing.value = false
  }
}

const detailHtml = computed(() => (current.value?.detail ? renderMarkdown(current.value.detail) : ''))
const statusText = (v: McpVendor) => t(`ui.mcp.status.${v.status}`)
// 连接器自己的日志（连上、断开、报错、每次调用耗时，已打码），用系统的文本编辑器打开
async function openLog(v: McpVendor) {
  if (!(await bridge.openMcpLog(v.id))) toast(t('ui.mcp.noLog'))
}
</script>

<template>
  <div class="page-root">
    <div class="page" role="region" :aria-label="t('ui.mcp.title')">
      <!-- 顶部：标题、搜索；IT 打开了「员工自己添加连接器」才有「添加连接器」按钮 -->
      <header class="top">
        <div class="title">
          <span class="badge"><Plug :size="34" stroke-width="1.8" /></span>
          <div>
            <h2>{{ t('ui.mcp.title') }}</h2>
            <p>{{ t('ui.mcp.hint') }}</p>
          </div>
        </div>
        <label class="search">
          <Search :size="15" />
          <input v-model="keyword" type="search" :placeholder="t('ui.mcp.searchLong')" />
          <button v-if="keyword" type="button" class="clear" :aria-label="t('ui.mcp.clearFilter')" @click="keyword = ''"><X :size="13" /></button>
        </label>
        <button v-if="myConnectors.enabled" type="button" class="add-btn" @click="startAdd"><Plus :size="16" /> {{ t('ui.mcp.custom.add') }}</button>
      </header>

      <!-- 视图切换（下划线标签）+ 刷新 -->
      <div class="subbar">
        <div class="tabs" role="tablist">
          <button type="button" role="tab" :class="{ on: filter === 'all' }" :aria-selected="filter === 'all'" @click="filter = 'all'">
            {{ t('ui.mcp.all') }} <em>{{ state.mcp.length }}</em>
          </button>
          <button type="button" role="tab" :class="{ on: filter === 'connected' }" :aria-selected="filter === 'connected'" @click="filter = 'connected'">
            {{ t('ui.mcp.mine') }} <em>{{ connectedCount }}</em>
          </button>
          <button
            v-if="attentionCount || filter === 'attention'"
            type="button"
            role="tab"
            :class="{ on: filter === 'attention' }"
            :aria-selected="filter === 'attention'"
            @click="filter = 'attention'"
          >
            {{ t('ui.mcp.attention') }} <em v-if="attentionCount" class="hot">{{ attentionCount }}</em>
          </button>
        </div>
        <button type="button" class="icon-btn" :title="t('ui.mcp.refresh')" :aria-label="t('ui.mcp.refresh')" @click="refresh">
          <RefreshCw :size="16" :class="{ spin: refreshing }" />
        </button>
      </div>

      <div class="scroll">
        <!-- 精选连接器组合：按分类 -->
        <section v-if="showGroups" class="groups">
          <div class="sec-head">
            <h3><Star :size="17" class="star" fill="currentColor" /> {{ t('ui.mcp.featured') }}</h3>
            <span class="spacer" />
            <button v-if="groups.length > 4" type="button" class="see-more" @click="groupsExpanded = !groupsExpanded">
              {{ groupsExpanded ? t('ui.mcp.collapse') : t('ui.mcp.seeMore') }} <ChevronRight :size="14" :class="{ up: groupsExpanded }" />
            </button>
          </div>
          <div class="group-grid">
            <article v-for="(g, i) in shownGroups" :key="g.name" class="group" :style="{ ...tint(g.name), '--i': i }">
              <div class="group-top">
                <span class="gtile"><Boxes :size="26" /></span>
                <div class="gbody">
                  <strong :title="g.name">{{ g.name }}</strong>
                  <small :title="g.vendors.map((v) => v.name).join('、')">{{ g.vendors.map((v) => v.name).join('、') }}</small>
                </div>
              </div>
              <div class="group-foot">
                <div class="gprog">
                  <span class="gcount">{{ t('ui.mcp.groupCount', { n: g.total }) }}</span>
                  <span class="gbar"><i :style="{ width: (g.total ? (g.done / g.total) * 100 : 0) + '%' }" /></span>
                  <small>{{ t('ui.mcp.groupConnected', { done: g.done, total: g.total }) }}</small>
                </div>
                <button type="button" class="gbtn" @click="viewGroup(g.name)">{{ t('ui.mcp.viewGroup') }} <ChevronRight :size="14" /></button>
              </div>
            </article>
          </div>
        </section>

        <div ref="listAnchor" class="filter-row">
          <nav v-if="showCategories" class="chips" role="tablist" :aria-label="t('ui.mcp.allCategories')">
            <button type="button" role="tab" class="chip" :class="{ on: !category }" :aria-selected="!category" @click="category = ''">
              {{ t('ui.mcp.allShort') }} <em>{{ searched.length }}</em>
            </button>
            <button
              v-for="c in categories"
              :key="c"
              type="button"
              role="tab"
              class="chip"
              :class="{ on: category === c }"
              :aria-selected="category === c"
              @click="category = c"
            >
              {{ c }}
            </button>
          </nav>
          <div class="selects">
            <FilterSelect v-model="sortBy" :options="sortOptions" :width="150" />
            <FilterSelect v-model="source" :options="sourceOptions" :width="150" />
            <FilterSelect v-model="status" :options="statusOptions" :width="150" />
          </div>
        </div>

        <div v-if="!state.loaded.mcp && state.mcp.length === 0" class="grid" aria-busy="true">
          <div v-for="i in 6" :key="i" class="card skeleton" aria-hidden="true">
            <span class="sk tile" />
            <span class="sk l1" />
            <span class="sk l2" />
          </div>
        </div>
        <div v-else-if="state.mcp.length === 0" class="empty">
          <span class="empty-ill"><Plug :size="24" /></span>
          <p>{{ t(myConnectors.enabled ? 'ui.mcp.custom.emptyCanAdd' : 'ui.mcp.empty') }}</p>
          <button v-if="myConnectors.enabled" type="button" class="btn" @click="startAdd"><Plus :size="14" /> {{ t('ui.mcp.custom.add') }}</button>
        </div>
        <div v-else-if="list.length === 0" class="empty">
          <span class="empty-ill"><Search :size="24" /></span>
          <p>{{ t('ui.mcp.noMatch') }}</p>
          <button v-if="filtering" type="button" class="btn" @click="clearFilters">{{ t('ui.mcp.clearFilter') }}</button>
        </div>
        <div v-else class="grid">
          <article
            v-for="(v, i) in list"
            :key="v.id"
            class="card"
            :class="{ on: connected(v), bad: failedOf(v) }"
            :style="{ ...tint(v.category), '--i': Math.min(i, 14) }"
            role="button"
            tabindex="0"
            @click="open(v)"
            @keydown.enter.self="open(v)"
          >
            <div class="card-top">
              <VendorIcon :icon="v.icon" :name="v.name" :id="v.id" :size="60" />
              <div class="names">
                <strong :title="v.name">{{ v.name }}</strong>
                <code>{{ v.publisher || v.id }}</code>
                <p class="desc" :title="v.description">{{ v.description || t('ui.mcp.noDescription') }}</p>
              </div>
            </div>
            <div class="card-foot">
              <span class="tags">
                <span class="meta src" :class="{ user: mine(v) }"><UserRound v-if="mine(v)" :size="14" /><Package v-else :size="14" /> {{ t(`ui.mcp.source.${sourceOf(v)}`) }}</span>
                <span v-if="v.sourceType === 'plugin' && v.sourcePluginVersion" class="meta">v{{ v.sourcePluginVersion }}</span>
                <span v-if="connected(v) && v.tools.length" class="meta">{{ t('ui.mcp.toolCount', { n: v.tools.length }) }}</span>
                <span v-if="v.category" class="tag cat">{{ v.category }}</span>
              </span>
              <span v-if="connected(v)" class="pill ok"><Check :size="14" /> {{ t('ui.mcp.status.connected') }}</span>
              <span v-else-if="busy(v)" class="pill busy"><Loader2 :size="14" class="spin" /> {{ statusText(v) }}</span>
              <button v-else-if="failedOf(v)" type="button" class="pill warn" :title="v.error || statusText(v)" @click.stop="open(v)">
                <TriangleAlert :size="13" /> {{ statusText(v) }}
              </button>
              <button v-else type="button" class="get" @click.stop="quickConnect(v)">{{ t('ui.mcp.connect') }}</button>
              <button type="button" class="more-btn" :title="t('ui.mcp.details')" :aria-label="t('ui.mcp.details')" @click.stop="open(v)">
                <MoreHorizontal :size="16" />
              </button>
            </div>
          </article>
        </div>
      </div>
    </div>

    <!-- 详情 -->
    <div v-if="current" class="scrim inner" @mousedown.self="closeDetail">
      <div class="detail" role="dialog" aria-modal="true" :aria-label="current.name">
        <!-- 关闭按钮固定在顶栏，内容在下面单独滚动：内容再长也不会顶到按钮上面去 -->
        <div class="detail-head">
          <button type="button" class="icon-btn" :aria-label="t('settings.close')" @click="closeDetail"><X :size="18" /></button>
        </div>
        <div class="detail-body">

        <div class="pair">
          <span class="big"><KnitMark :size="56" /></span>
          <span class="dots"><i /><i /><i /></span>
          <VendorIcon :icon="current.icon" :name="current.name" :id="current.id" :size="64" round class="ring" />
        </div>

        <h2>{{ connected(current) ? current.name : t('ui.mcp.connectTo', { name: current.name }) }}</h2>
        <p class="lead">{{ current.description }}</p>
        <p v-if="current.publisher || current.category || current.sourceType === 'plugin' || mine(current)" class="meta">
          <span v-if="mine(current)" class="mine-tag"><UserRound :size="12" /> {{ t('ui.mcp.custom.mineTag') }}</span>
          <span v-if="current.sourceType === 'plugin'">{{ t('ui.mcp.fromPlugin', { name: current.plugin, version: current.sourcePluginVersion || '?' }) }}</span>
          <span v-if="current.publisher">{{ t('ui.mcp.publisher') }}：{{ current.publisher }}</span>
          <span v-if="current.category">{{ current.category }}</span>
          <a v-if="current.homepage" :href="current.homepage" target="_blank" rel="noopener"><Link2 :size="12" /> {{ t('ui.mcp.homepage') }}</a>
        </p>

        <!-- 要填的项 -->
        <form v-if="!connected(current) && inputs.length > 0" class="fields" @submit.prevent="connect(current)">
          <label v-for="f in inputs" :key="f.key">
            <span>
              {{ f.label }}<em v-if="!f.required">{{ t('ui.mcp.optional') }}</em>
              <small v-if="f.hasValue && f.secret" class="saved"><KeyRound :size="11" /> {{ t('ui.mcp.saved') }}</small>
            </span>
            <span class="input">
              <input
                v-model="values[f.key]"
                :type="f.secret && !reveal[f.key] ? 'password' : 'text'"
                :placeholder="f.hasValue && f.secret ? t('ui.mcp.keepSaved') : f.placeholder"
                autocomplete="off"
                spellcheck="false"
              />
              <button v-if="f.secret" type="button" class="eye" :aria-label="t('ui.mcp.show')" @click="reveal[f.key] = !reveal[f.key]"><Eye :size="14" /></button>
            </span>
            <small v-if="f.help" class="help">{{ f.help }}</small>
          </label>
        </form>

        <div class="actions">
          <template v-if="busy(current)">
            <button type="button" class="btn primary" disabled><Loader2 :size="15" class="spin" /> {{ statusText(current) }}</button>
            <button type="button" class="btn" @click="cancel(current)">{{ t('ui.mcp.cancel') }}</button>
          </template>
          <template v-else-if="connected(current)">
            <span class="ok-pill"><Check :size="14" /> {{ t('ui.mcp.connectedN', { n: current.tools.length }) }}</span>
            <span v-if="current.latencyMs != null" class="latency" :title="t('ui.mcp.latencyHint')">{{ t('ui.mcp.latency', { ms: current.latencyMs }) }}</span>
            <button type="button" class="btn" @click="disconnect(current, false)"><Unplug :size="14" /> {{ t('ui.mcp.disconnect') }}</button>
          </template>
          <template v-else>
            <button type="button" class="btn primary" :disabled="working" @click="connect(current)">
              <Link2 :size="15" /> {{ current.auth === 'oauth' ? t('ui.mcp.connectOauth') : t('ui.mcp.connect') }}
            </button>
            <button v-if="current.enabled || current.fields.some((f) => f.hasValue)" type="button" class="btn ghost" @click="disconnect(current, true)">
              {{ t('ui.mcp.forget') }}
            </button>
          </template>
        </div>
        <p v-if="current.auth === 'oauth' && !connected(current) && !busy(current)" class="note">{{ t('ui.mcp.oauthNote') }}</p>
        <p v-if="message || (current.error && !connected(current))" class="error"><TriangleAlert :size="14" /> {{ message || current.error }}</p>
        <button v-if="current.hasLog" type="button" class="link-btn" @click="openLog(current)"><FileText :size="13" /> {{ t('ui.mcp.openLog') }}</button>
        <!-- 自己添加的：修改、删除；提醒每次都会确认 -->
        <div v-if="mine(current)" class="mine-box">
          <p>{{ t('ui.mcp.custom.mineNote') }}</p>
          <div class="mine-actions">
            <button v-if="myConnectors.enabled" type="button" class="btn" @click="startEdit(current)"><Pencil :size="14" /> {{ t('ui.mcp.custom.edit') }}</button>
            <button type="button" class="btn danger" :disabled="removing" @click="remove(current)"><Trash2 :size="14" /> {{ t('ui.mcp.custom.delete') }}</button>
          </div>
        </div>

        <!-- 工具 -->
        <div v-if="connected(current) && current.tools.length" class="tools">
          <button type="button" class="tools-head" :aria-expanded="toolsOpen" @click="toolsOpen = !toolsOpen">
            {{ t('ui.mcp.tools', { n: current.tools.length }) }}
            <ChevronDown :size="15" :class="{ up: toolsOpen }" />
          </button>
          <ul v-if="toolsOpen">
            <li v-for="tool in current.tools" :key="tool.name">
              <code>{{ tool.title || tool.name }}</code>
              <em v-if="tool.readOnly">{{ t('ui.mcp.readOnly') }}</em>
              <small>{{ tool.description }}</small>
            </li>
          </ul>
        </div>

        <div v-if="detailHtml" class="intro md" v-html="detailHtml" />

        <!-- 试试这样用 -->
        <section v-if="current.examples.length" class="examples">
          <h3><Lightbulb :size="16" /> {{ t('ui.mcp.tryThis') }}</h3>
          <button v-for="ex in current.examples" :key="ex" type="button" class="example" :title="t('ui.mcp.useExample')" @click="useExample(ex)">
            “{{ ex }}”
          </button>
        </section>
        </div>
      </div>
    </div>

    <AddConnectorDialog v-if="adding" :editing="editing" :categories="categories" @close="adding = false" @saved="onSaved" />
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
  background: color-mix(in srgb, var(--ink) 20%, transparent);
}
/* 主区域页面（侧栏选中后显示在右侧，和技能中心同一套企业版样式） */
.page-root {
  position: relative;
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  background:
    radial-gradient(ellipse 55% 220px at 70% 0, color-mix(in srgb, var(--indigo) 10%, transparent), transparent),
    var(--loom);
  overflow: hidden;
}
.page {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  padding: 24px 32px 0;
}
.spacer {
  flex: 1;
}

/* ---------- 顶部 ---------- */
.top {
  display: flex;
  align-items: center;
  gap: 14px;
}
.title {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 18px;
}
.badge {
  display: grid;
  place-items: center;
  flex: none;
  width: 68px;
  height: 68px;
  border-radius: 20px;
  background: linear-gradient(145deg, color-mix(in srgb, var(--indigo) 12%, var(--cloth)), color-mix(in srgb, var(--indigo) 22%, var(--cloth)));
  color: var(--indigo);
  box-shadow: 0 6px 18px -8px color-mix(in srgb, var(--indigo) 45%, transparent);
}
.top h2 {
  margin: 0;
  font-size: calc(28px * var(--font-scale));
  font-weight: 700;
  letter-spacing: -0.01em;
  line-height: 1.25;
}
.title p {
  margin: 6px 0 0;
  overflow: hidden;
  color: var(--ink-soft);
  font-size: var(--t-md);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.search {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 320px;
  height: 44px;
  padding: 0 12px 0 16px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
  color: var(--ink-faint);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  transition:
    width 220ms cubic-bezier(0.2, 0.8, 0.2, 1),
    border-color 150ms,
    box-shadow 150ms;
}
.search:focus-within {
  width: 360px;
  border-color: var(--indigo);
  box-shadow: 0 0 0 3px var(--indigo-wash);
}
.search input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: transparent;
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
}
.search input::-webkit-search-cancel-button {
  display: none;
}
.clear {
  display: grid;
  place-items: center;
  width: 20px;
  height: 20px;
  border-radius: 50%;
  background: var(--chip);
  color: var(--ink-soft);
}

/* ---------- 下划线标签 ---------- */
.subbar {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 22px 0 0;
  border-bottom: 1px solid var(--line);
}
.tabs {
  display: flex;
  gap: 8px;
}
.tabs button {
  position: relative;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 44px;
  padding: 0 12px;
  color: var(--ink-soft);
  font-size: calc(15px * var(--font-scale));
  font-weight: 500;
  white-space: nowrap;
}
.tabs button:hover {
  color: var(--ink);
}
.tabs button.on {
  color: var(--indigo);
  font-weight: 650;
}
.tabs button.on::after {
  content: '';
  position: absolute;
  left: 8px;
  right: 8px;
  bottom: -1px;
  height: 3px;
  border-radius: 3px 3px 0 0;
  background: var(--indigo);
}
.tabs em {
  min-width: 20px;
  padding: 0 6px;
  border-radius: 9px;
  background: var(--chip);
  color: var(--ink-soft);
  font-size: calc(11px * var(--font-scale));
  font-style: normal;
  font-weight: 500;
  line-height: 18px;
  text-align: center;
}
.tabs em.hot {
  background: var(--red);
  color: #fff;
}
.scroll {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  margin: 0 -32px;
  padding: 18px 32px 28px;
}

/* ---------- 精选连接器组合 ---------- */
.sec-head {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 0 0 12px;
}
.sec-head h3 {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  margin: 0;
  font-size: calc(16px * var(--font-scale));
  font-weight: 700;
}
.star {
  color: var(--indigo);
}
.see-more {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.see-more:hover {
  color: var(--indigo);
}
.see-more .up {
  transform: rotate(-90deg);
}
.group-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(250px, 1fr));
  gap: 14px;
}
/* 每个组合带一点自己的颜色：浅色底 + 同色边框 */
.group {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
  padding: 18px 18px 16px;
  border: 1px solid color-mix(in srgb, var(--hue) 22%, var(--line));
  border-radius: 16px;
  background: linear-gradient(150deg, color-mix(in srgb, var(--hue) 7%, var(--cloth)), var(--cloth) 70%);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  animation: rise 420ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
  animation-delay: calc(var(--i) * 60ms);
  transition:
    transform 200ms cubic-bezier(0.2, 0.8, 0.2, 1),
    box-shadow 200ms;
}
.group:hover {
  transform: translateY(-2px);
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--hue) 60%, transparent);
}
.group-top {
  display: flex;
  align-items: center;
  gap: 14px;
  min-width: 0;
}
.gtile {
  display: grid;
  place-items: center;
  flex: none;
  width: 52px;
  height: 52px;
  border-radius: 14px;
  background: color-mix(in srgb, var(--hue) 16%, var(--cloth));
  color: var(--hue);
}
.gbody {
  display: flex;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}
.gbody strong {
  overflow: hidden;
  font-size: calc(15.5px * var(--font-scale));
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.gbody small {
  overflow: hidden;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.group-foot {
  display: flex;
  align-items: flex-end;
  gap: 10px;
}
.gprog {
  display: grid;
  flex: 1;
  grid-template-columns: minmax(0, 1fr) auto;
  align-items: center;
  gap: 6px 8px;
  min-width: 0;
}
.gcount {
  grid-column: 1 / -1;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.gbar {
  height: 5px;
  overflow: hidden;
  border-radius: 3px;
  background: color-mix(in srgb, var(--ink) 9%, transparent);
}
.gbar i {
  display: block;
  height: 100%;
  border-radius: 3px;
  background: var(--hue);
}
.gprog small {
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
}
.gbtn {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  flex: none;
  height: 30px;
  padding: 0 10px 0 12px;
  border: 1px solid var(--line);
  border-radius: 9px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-xs);
  font-weight: 600;
}
.gbtn:hover {
  border-color: var(--indigo);
}

/* ---------- 分类 + 筛选 ---------- */
.filter-row {
  display: flex;
  align-items: center;
  gap: 12px;
  margin: 22px 0 16px;
  scroll-margin-top: 8px;
}
.groups + .filter-row {
  margin-top: 24px;
}
.selects {
  display: flex;
  flex: none;
  gap: 8px;
  margin-left: auto;
}
.selects :deep(.trigger) {
  height: 36px;
  padding: 0 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-sm);
}
.chips {
  display: flex;
  gap: 8px;
  min-width: 0;
  overflow-x: auto;
  scrollbar-width: none;
}
.chips::-webkit-scrollbar {
  display: none;
}
.chip {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  flex: none;
  height: 36px;
  padding: 0 16px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--ink);
  font-size: var(--t-sm);
  white-space: nowrap;
  transition:
    color 150ms,
    background 150ms,
    border-color 150ms;
}
.chip:hover {
  border-color: color-mix(in srgb, var(--indigo) 40%, var(--line));
  color: var(--indigo);
}
.chip.on {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
  font-weight: 600;
}
.chip em {
  font-size: calc(12px * var(--font-scale));
  font-style: normal;
  opacity: 0.85;
}

/* ---------- 连接器卡片 ---------- */
.grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(360px, 1fr));
  gap: 14px;
}
.card {
  position: relative;
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 18px 18px 14px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  cursor: pointer;
  outline: none;
  animation: rise 380ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
  animation-delay: calc(var(--i, 0) * 32ms);
  transition:
    transform 200ms cubic-bezier(0.2, 0.8, 0.2, 1),
    box-shadow 200ms,
    border-color 200ms;
}
.card:hover,
.card:focus-visible {
  transform: translateY(-2px);
  border-color: color-mix(in srgb, var(--hue) 35%, var(--line));
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--hue) 60%, transparent);
}
.card-top {
  display: flex;
  align-items: flex-start;
  gap: 16px;
  min-width: 0;
}
.card-top :deep(.vendor-icon) {
  border-radius: 16px !important;
  transition: transform 260ms cubic-bezier(0.3, 1.4, 0.5, 1);
}
.card:hover .card-top :deep(.vendor-icon) {
  transform: scale(1.06) rotate(-4deg);
}
.names {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding-top: 2px;
}
.names strong {
  overflow: hidden;
  font-size: calc(15.5px * var(--font-scale));
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.names code {
  overflow: hidden;
  color: var(--ink-faint);
  font-family: var(--font-code);
  font-size: calc(11px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
}
.desc {
  display: -webkit-box;
  margin: 4px 0 0;
  overflow: hidden;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  line-height: 1.5;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.card-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: auto;
}
.tags {
  display: flex;
  flex: 1;
  align-items: center;
  gap: 12px;
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
}
.card-foot .meta {
  overflow: hidden;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.card-foot .meta.src {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.tag {
  min-width: 0;
  overflow: hidden;
  padding: 2px 8px;
  border-radius: 6px;
  font-size: calc(11px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
}
.tag.cat {
  background: color-mix(in srgb, var(--hue) 13%, transparent);
  color: var(--hue);
}
/* 状态：已连接浅绿、连接失败 / 要重新登录浅橙、连接中灰；没连的是蓝框「连接」 */
.pill {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  height: 30px;
  padding: 0 12px;
  border: 1px solid transparent;
  border-radius: 999px;
  font-size: var(--t-sm);
  font-weight: 600;
  white-space: nowrap;
}
.pill.ok {
  background: var(--thread-wash);
  color: var(--thread);
}
.pill.warn {
  border-color: color-mix(in srgb, var(--amber) 35%, transparent);
  background: var(--amber-wash);
  color: var(--amber);
}
.pill.busy {
  background: var(--chip);
  color: var(--ink-soft);
}
.get {
  display: inline-grid;
  place-items: center;
  flex: none;
  min-width: 60px;
  height: 30px;
  padding: 0 16px;
  border: 1px solid color-mix(in srgb, var(--indigo) 55%, transparent);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-sm);
  font-weight: 600;
  transition:
    background 160ms,
    color 160ms;
}
.get:hover {
  background: var(--indigo);
  color: #fff;
}
.more-btn {
  display: grid;
  place-items: center;
  flex: none;
  width: 30px;
  height: 30px;
  border-radius: 8px;
  color: var(--ink-faint);
}
.more-btn:hover {
  background: var(--cloth-sunk);
  color: var(--ink);
}

/* 骨架屏 */
.card.skeleton {
  min-height: 140px;
  cursor: default;
  animation: none;
}
.sk {
  display: block;
  border-radius: 6px;
  background: linear-gradient(90deg, var(--chip) 0%, var(--cloth-sunk) 50%, var(--chip) 100%);
  background-size: 200% 100%;
  animation: shimmer 1.3s linear infinite;
}
.sk.tile {
  width: 60px;
  height: 60px;
  border-radius: 16px;
}
.sk.l1 {
  width: 45%;
  height: 12px;
}
.sk.l2 {
  width: 90%;
  height: 10px;
}

/* 空状态 */
.empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding: 48px 16px;
  color: var(--ink-faint);
  text-align: center;
}
.empty p {
  max-width: 420px;
  margin: 4px 0 0;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  line-height: 1.6;
}
.empty .btn {
  margin-top: 8px;
}
.empty-ill {
  display: grid;
  place-items: center;
  width: 64px;
  height: 64px;
  border-radius: 22px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
@keyframes rise {
  from {
    opacity: 0;
    transform: translateY(10px);
  }
}
@keyframes shimmer {
  to {
    background-position: -200% 0;
  }
}
/* 窄一点的窗口：搜索框变短，筛选换到下一行 */
@media (max-width: 1100px) {
  .search {
    width: 240px;
  }
  .search:focus-within {
    width: 280px;
  }
  .filter-row {
    flex-wrap: wrap;
  }
  .selects {
    margin-left: 0;
  }
}
@media (max-width: 720px) {
  .page {
    padding: 16px 16px 0;
  }
  .scroll {
    margin: 0 -16px;
    padding: 14px 16px 20px;
  }
  .top {
    flex-wrap: wrap;
  }
  .search,
  .search:focus-within {
    width: 100%;
  }
  .grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
@media (prefers-reduced-motion: reduce) {
  .card,
  .group {
    animation: none;
    transition: none;
  }
}

/* ---- 详情 ---- */
.detail {
  display: flex;
  flex-direction: column;
  width: min(600px, 100%);
  max-height: calc(100vh - 48px);
  overflow: hidden;
  border-radius: 22px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  animation: pop 160ms ease-out;
  text-align: center;
}
.detail-head {
  display: flex;
  justify-content: flex-end;
  flex: none;
  padding: 12px 12px 0;
}
.detail-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 0 28px 22px;
}
.pair {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 14px;
  margin: 0 0 16px;
}
.big {
  display: grid;
  place-items: center;
  width: 64px;
  height: 64px;
  border-radius: 50%;
  overflow: hidden;
  background: var(--cloth-sunk);
}
.ring {
  box-shadow: 0 0 0 1px var(--line), 0 2px 8px rgba(0, 0, 0, 0.12);
}
.dots {
  display: inline-flex;
  gap: 5px;
}
.dots i {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--ink-faint);
  opacity: 0.6;
}
.detail h2 {
  margin: 0;
  font-size: calc(20px * var(--font-scale));
  font-weight: 600;
}
.lead {
  margin: 10px auto 0;
  max-width: 460px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  line-height: 1.7;
}
.detail .meta {
  display: flex;
  justify-content: center;
  flex-wrap: wrap;
  gap: 4px 14px;
  margin: 8px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.detail .meta a {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  color: var(--indigo);
}
.fields {
  display: flex;
  flex-direction: column;
  gap: 12px;
  margin: 18px auto 0;
  max-width: 420px;
  text-align: left;
}
.fields label {
  display: flex;
  flex-direction: column;
  gap: 5px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.fields em {
  margin-left: 6px;
  color: var(--ink-faint);
  font-style: normal;
  font-size: var(--t-xs);
}
.saved {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  margin-left: 8px;
  color: var(--thread);
  font-size: var(--t-xs);
}
.input {
  display: flex;
  align-items: center;
  height: 36px;
  padding: 0 4px 0 10px;
  border: 1px solid var(--line-strong);
  border-radius: 9px;
  background: var(--cloth);
}
.input:focus-within {
  border-color: var(--indigo);
}
.input input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: none;
  color: var(--ink);
  font: inherit;
  font-family: var(--font-code);
  font-size: var(--t-sm);
}
.eye {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.help {
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.5;
}
.actions {
  display: flex;
  justify-content: center;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
  margin-top: 20px;
}
.btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 36px;
  padding: 0 18px;
  border-radius: 10px;
  background: var(--chip);
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 500;
}
.btn.primary {
  background: var(--action);
  color: var(--action-ink);
  transition: background 120ms;
}
.btn.primary:hover:not(:disabled) {
  background: var(--action-hover);
}
.btn.ghost {
  background: none;
  color: var(--ink-faint);
}
.btn.danger {
  background: var(--chip);
  color: var(--red);
}
.btn.danger:hover:not(:disabled) {
  background: color-mix(in srgb, var(--red) 12%, var(--chip));
}
/* ---------- 自己添加的连接器 ---------- */
.add-btn {
  display: inline-flex;
  flex: none;
  align-items: center;
  gap: 6px;
  height: 44px;
  padding: 0 18px;
  border: 0;
  border-radius: 12px;
  background: var(--action);
  color: var(--action-ink);
  font-size: var(--t-sm);
  font-weight: 600;
  box-shadow: 0 6px 16px -8px color-mix(in srgb, var(--action) 70%, transparent);
  cursor: pointer;
  transition: background 120ms;
}
.add-btn:hover {
  background: var(--action-hover);
}
.card-foot .meta.src.user {
  color: var(--indigo);
}
.mine-tag {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  color: var(--indigo);
}
.mine-box {
  width: 100%;
  margin-top: 14px;
  padding: 12px 14px;
  border: 1px dashed color-mix(in srgb, var(--indigo) 35%, var(--line));
  border-radius: 12px;
  background: var(--indigo-wash);
  text-align: left;
}
.mine-box p {
  margin: 0 0 10px;
  color: var(--ink-soft);
  font-size: var(--t-xs, 12px);
  line-height: 1.55;
}
.mine-actions {
  display: flex;
  gap: 8px;
}
.btn:disabled {
  opacity: 0.7;
  cursor: default;
}
.ok-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 32px;
  padding: 0 14px;
  border-radius: 16px;
  background: var(--thread-wash);
  color: var(--thread);
  font-size: var(--t-sm);
}
.note {
  margin: 10px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.error {
  display: flex;
  align-items: flex-start;
  justify-content: center;
  gap: 6px;
  margin: 12px auto 0;
  max-width: 460px;
  padding: 8px 12px;
  border-radius: 9px;
  background: var(--red-wash, color-mix(in srgb, var(--red) 10%, transparent));
  color: var(--red);
  font-size: var(--t-xs);
  line-height: 1.5;
  text-align: left;
  white-space: pre-wrap;
  word-break: break-word;
}
.error svg {
  flex: none;
  margin-top: 2px;
}
.tools {
  margin: 18px 0 0;
  border: 1px solid var(--line);
  border-radius: 12px;
  text-align: left;
}
.tools-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  width: 100%;
  padding: 10px 14px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.tools-head svg {
  transition: transform 150ms;
}
.tools-head .up {
  transform: rotate(180deg);
}
.tools ul {
  margin: 0;
  padding: 0 14px 10px;
  list-style: none;
  max-height: 220px;
  overflow-y: auto;
}
.tools li {
  padding: 7px 0;
  border-top: 1px solid var(--line);
  font-size: var(--t-xs);
}
.tools code {
  font-family: var(--font-code);
  color: var(--ink);
}
.tools li em {
  margin-left: 6px;
  padding: 0 6px;
  border-radius: 7px;
  background: var(--thread-wash);
  color: var(--thread);
  font-style: normal;
}
.tools small {
  display: block;
  margin-top: 2px;
  color: var(--ink-faint);
  line-height: 1.5;
}
.intro {
  margin: 18px 0 0;
  padding: 12px 16px;
  border-radius: 12px;
  background: var(--cloth-sunk);
  color: var(--ink-soft);
  font-size: var(--t-sm);
  line-height: 1.7;
  text-align: left;
}
.intro :deep(p) {
  margin: 0 0 8px;
}
.intro :deep(p:last-child) {
  margin-bottom: 0;
}
.examples {
  margin: 22px 0 0;
  text-align: left;
}
.examples h3 {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0 0 10px;
  font-size: var(--t-sm);
  font-weight: 600;
}
.example {
  display: block;
  width: 100%;
  margin-bottom: 8px;
  padding: 12px 16px;
  border-radius: 12px;
  background: var(--cloth-sunk);
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 500;
  line-height: 1.6;
  text-align: left;
}
.example:hover {
  background: var(--chip);
}
.spin {
  animation: spin 900ms linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@media (max-width: 640px) {
  .grid {
    grid-template-columns: 1fr;
  }
  .detail-body {
    padding: 0 18px 18px;
  }
}
.latency {
  color: var(--ink-faint);
  font-size: var(--t-xs);
  align-self: center;
}
.link-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  margin-top: 6px;
  padding: 2px 0;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.link-btn:hover {
  color: var(--thread);
  text-decoration: underline;
}
</style>
