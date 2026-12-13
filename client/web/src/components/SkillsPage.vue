<script setup lang="ts">
/**
 * 技能页：「技能广场」（公司技能库 + 套件 + 分类）和「已安装」两个视图，共用搜索、分类和右侧详情抽屉。
 * 安装、启停、卸载还是原来那几个桥接调用，安全检查都在宿主里，这里只管展示。
 */
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  Check,
  ChevronLeft,
  ChevronRight,
  CloudDownload,
  FileCode2,
  FolderOpen,
  Link2,
  Loader2,
  MessageSquarePlus,
  MoreHorizontal,
  Package,
  PackageOpen,
  Star,
  Plus,
  Puzzle,
  RefreshCw,
  Search,
  Sparkles,
  Trash2,
  TriangleAlert,
  Upload,
  X,
} from '@lucide/vue'
import FilterSelect from './FilterSelect.vue'
import { bridge } from '../bridge'
import { fail, loadSkills, state, toast } from '../store'
import type { LibrarySkill, SkillInfo, SkillSuite } from '../types'
import { CATEGORY_KEYS, CATEGORY_STYLE, SUITE_ICONS, SUITE_THEMES, categoryOf, displayName, type CategoryKey } from './skills/skillMeta'

const emit = defineEmits<{ use: [name: string] }>()
const { t } = useI18n()

// updates：广场里有新版本的（就是原来卡片上「可更新」的那些，单独一页方便一次看全）
type View = 'market' | 'mine' | 'updates'
const view = ref<View>('market')
const query = ref('')
const category = ref<'all' | CategoryKey>('all')
const library = ref<LibrarySkill[] | null>(null)
const libraryError = ref('')
const libraryLoading = ref(false)
const suites = ref<SkillSuite[]>([])
const installing = reactive(new Set<string>())
const justInstalled = reactive(new Set<string>())
const suiteRun = ref<{ id: string; done: number; total: number } | null>(null)
const busy = ref('')
const url = ref('')
const addOpen = ref(false)
const removing = ref<SkillInfo | null>(null)
const detailName = ref<string | null>(null)
const searchBox = ref<HTMLInputElement | null>(null)

/** 一张卡片要的东西：广场的库条目和已安装的技能合成一份 */
interface Item {
  name: string
  title: string
  description: string
  category: CategoryKey
  version: string
  author: string
  lib?: LibrarySkill
  mine?: SkillInfo
}

const libByName = computed(() => new Map((library.value ?? []).map((s) => [s.name, s])))
const mineByName = computed(() => new Map(state.skills.map((s) => [s.name, s])))
const isInstalled = (name: string) => mineByName.value.has(name) || !!libByName.value.get(name)?.installed

function toItem(name: string): Item | null {
  const lib = libByName.value.get(name)
  const mine = mineByName.value.get(name)
  const base = lib ?? mine
  if (!base) return null
  const description = base.description || mine?.description || ''
  return {
    name,
    title: displayName(name, description),
    description,
    category: categoryOf(name, description, lib?.category),
    version: base.version,
    author: base.author,
    lib,
    mine,
  }
}

const marketItems = computed(() => (library.value ?? []).map((s) => toItem(s.name)!).filter(Boolean))
const mineItems = computed(() => state.skills.map((s) => toItem(s.name)!).filter(Boolean))
const updateItems = computed(() => marketItems.value.filter((it) => it.lib?.updatable))
const pool = computed(() => (view.value === 'market' ? marketItems.value : view.value === 'updates' ? updateItems.value : mineItems.value))

// ---------- 广场的排序 / 来源 / 状态筛选（企业版样式右上角三个下拉）。'' 是默认 ----------
const sortBy = ref<'' | 'name' | 'installed'>('')
const source = ref<'' | 'builtin' | 'company' | 'community'>('')
const status = ref<'' | 'installed' | 'notInstalled' | 'updatable'>('')
/** 来源按技能从哪来分：内置（随程序带的）/ 公司（IT 上传的）/ 社区（从网上仓库导入的） */
function sourceOf(it: Item): 'builtin' | 'company' | 'community' {
  const o = it.lib?.origin || it.mine?.origin || ''
  if (o === '内置') return 'builtin'
  if (/^https?:\/\//i.test(o)) return 'community'
  return 'company'
}
const matchesFilters = (it: Item) =>
  (!source.value || sourceOf(it) === source.value) &&
  (!status.value ||
    (status.value === 'installed' && isInstalled(it.name)) ||
    (status.value === 'notInstalled' && !isInstalled(it.name)) ||
    (status.value === 'updatable' && !!it.lib?.updatable))
const sortOptions = computed(() => [
  { value: '', label: t('ui.skills.market.sort.recommended') },
  { value: 'name', label: t('ui.skills.market.sort.name') },
  { value: 'installed', label: t('ui.skills.market.sort.installed') },
])
const sourceOptions = computed(() => [
  { value: '', label: t('ui.skills.market.source.all') },
  { value: 'builtin', label: t('ui.skills.market.source.builtin') },
  { value: 'company', label: t('ui.skills.market.source.company') },
  { value: 'community', label: t('ui.skills.market.source.community') },
])
const statusOptions = computed(() => [
  { value: '', label: t('ui.skills.market.status.all') },
  { value: 'installed', label: t('ui.skills.market.status.installed') },
  { value: 'notInstalled', label: t('ui.skills.market.status.notInstalled') },
  { value: 'updatable', label: t('ui.skills.market.status.updatable') },
])

// ---------- 点「查看套件」：下面的列表只看这个套件里的技能，顶上一条可以一键全装 ----------
const suiteFilter = ref<string | null>(null)
const activeSuite = computed(() => suites.value.find((x) => x.id === suiteFilter.value) ?? null)
const suitesExpanded = ref(false)
const shownSuites = computed(() => (suitesExpanded.value ? suites.value : suites.value.slice(0, 4)))
function viewSuite(id: string) {
  suiteFilter.value = id
  category.value = 'all'
  nextTick(() => document.querySelector('.skills-list-anchor')?.scrollIntoView({ behavior: 'smooth', block: 'start' }))
}

const needle = computed(() => query.value.trim().toLowerCase())
const matchesQuery = (it: Item) =>
  !needle.value || [it.name, it.title, it.description, it.author].some((x) => x.toLowerCase().includes(needle.value))
const searched = computed(() =>
  pool.value.filter(
    (it) => matchesQuery(it) && (view.value === 'mine' || matchesFilters(it)) && (!activeSuite.value || activeSuite.value.skills.includes(it.name)),
  ),
)
const visible = computed(() => {
  const list = searched.value.filter((it) => category.value === 'all' || it.category === category.value)
  if (sortBy.value === 'name') return [...list].sort((a, b) => a.title.localeCompare(b.title))
  if (sortBy.value === 'installed') return [...list].sort((a, b) => Number(isInstalled(b.name)) - Number(isInstalled(a.name)))
  return list
})

/** 分类栏：只列有技能的分类，数字跟着搜索变 */
const chips = computed(() => {
  const counts = new Map<CategoryKey, number>()
  for (const it of searched.value) counts.set(it.category, (counts.get(it.category) ?? 0) + 1)
  return CATEGORY_KEYS.filter((k) => counts.get(k)).map((k) => ({ key: k, n: counts.get(k)! }))
})

/** 已安装按来源分组：企业下发 / 我安装的 / AI 自学 */
const groups = computed(() => {
  const order = ['organization', 'personal', 'learned'] as const
  return order
    .map((g) => ({
      key: g,
      items: visible.value.filter((it) => (it.mine?.organization ? 'organization' : it.mine?.learned ? 'learned' : 'personal') === g),
    }))
    .filter((g) => g.items.length)
})

const showSuites = computed(
  () => view.value === 'market' && !needle.value && category.value === 'all' && !suiteFilter.value && !source.value && !status.value && suites.value.length > 0,
)
const filtering = computed(() => !!needle.value || category.value !== 'all' || !!source.value || !!status.value || !!suiteFilter.value)

function suiteState(s: SkillSuite) {
  const done = s.skills.filter(isInstalled).length
  return { done, total: s.skills.length, complete: done === s.skills.length }
}

const detail = computed(() => (detailName.value ? toItem(detailName.value) : null))

const kb = (n: number) => (n >= 1024 * 1024 ? `${(n / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`)

// ---------- 加载 ----------
async function loadLibrary(quiet = false) {
  if (!quiet) libraryLoading.value = true
  libraryError.value = ''
  try {
    library.value = await bridge.skillLibrary()
  } catch (e) {
    if (!quiet || library.value === null) library.value = []
    libraryError.value = e instanceof Error ? e.message : String(e)
  } finally {
    libraryLoading.value = false
  }
}

async function loadSuites() {
  suites.value = await bridge.skillSuites().catch(() => [])
}

function refresh() {
  void loadLibrary()
  void loadSuites()
  void loadSkills()
}

// ---------- 安装 ----------
/** 安装结果统一提示：成功装了几个、有什么要注意的 */
function report(outcome: Awaited<ReturnType<typeof bridge.installSkill>>) {
  if (!outcome) return
  if (outcome.ok) {
    toast(t('ui.skills.installed', { names: outcome.installed.join('、') }))
    if (outcome.warnings.length) setTimeout(() => toast(outcome.warnings[0]), 2600)
  } else {
    toast(outcome.messages[0] ?? t('ui.skills.installFailed'))
  }
}

function celebrate(name: string) {
  justInstalled.add(name)
  setTimeout(() => justInstalled.delete(name), 1200)
}

async function installOne(name: string) {
  installing.add(name)
  try {
    const outcome = await bridge.installSkillFromLibrary(name)
    if (outcome?.ok) celebrate(name)
    return outcome
  } finally {
    installing.delete(name)
  }
}

async function installFromLibrary(name: string) {
  try {
    report(await installOne(name))
  } catch (e) {
    toast(String(e))
  }
  await Promise.all([loadSkills(), loadLibrary(true)])
}

/** 套件：一个一个装没装的，不并发——每个都要下载、解压、检查，挤在一起反而慢，失败也不好说清是哪个 */
async function installSuite(s: SkillSuite) {
  const pending = s.skills.filter((n) => !isInstalled(n))
  if (!pending.length || suiteRun.value) return
  suiteRun.value = { id: s.id, done: 0, total: pending.length }
  const failed: string[] = []
  const warnings: string[] = []
  for (const name of pending) {
    try {
      const outcome = await installOne(name)
      if (!outcome?.ok) failed.push(outcome?.messages[0] ?? name)
      else warnings.push(...outcome.warnings)
    } catch (e) {
      failed.push(String(e))
    }
    suiteRun.value = { ...suiteRun.value!, done: suiteRun.value!.done + 1 }
  }
  suiteRun.value = null
  await Promise.all([loadSkills(), loadLibrary(true)])
  if (failed.length) toast(t('ui.skills.market.suitePartial', { ok: pending.length - failed.length, fail: failed.length, msg: failed[0] }))
  else {
    toast(t('ui.skills.market.suiteDone', { name: s.name }))
    if (warnings.length) setTimeout(() => toast(warnings[0]), 2600)
  }
}

async function runAdd(kind: 'file' | 'folder' | 'url') {
  busy.value = kind
  try {
    if (kind === 'file') report(await bridge.installSkill())
    else if (kind === 'folder') report(await bridge.installSkillFolder())
    else {
      const link = url.value.trim()
      if (!link) return
      report(await bridge.installSkillFromUrl(link))
      url.value = ''
    }
    addOpen.value = false
  } catch (e) {
    toast(String(e))
  } finally {
    busy.value = ''
    void loadSkills()
  }
}

// ---------- 已安装 ----------
async function toggle(s: SkillInfo) {
  const r = await bridge.setSkillEnabled(s.name, !s.enabled).catch(() => null)
  if (r && !r.ok) toast(r.message)
  await loadSkills()
}

async function confirmRemove() {
  const s = removing.value
  removing.value = null
  if (!s) return
  const r = await bridge.uninstallSkill(s.name).catch(() => null)
  if (r && !r.ok) toast(r.message)
  else if (detailName.value === s.name && !libByName.value.has(s.name)) detailName.value = null
  await Promise.all([loadSkills(), library.value ? loadLibrary(true) : Promise.resolve()])
}

function useInChat(name: string) {
  detailName.value = null
  emit('use', name)
}

// 技能要用的连接器：连上了名字后面加 ✓（load_skill 时 AI 会如实说明没连上的那些步骤做不了）
function mcpLabel(id: string) {
  const v = state.mcp.find((x) => x.id === id)
  return v ? `${v.name}${v.status === 'connected' ? ' ✓' : ''}` : id
}

function sourceLabel(s: SkillInfo) {
  return s.organization ? t('ui.skills.org') : s.learned ? t('ui.skills.learnedSkill') : t('ui.skills.personal')
}

function clearFilters() {
  query.value = ''
  category.value = 'all'
  source.value = ''
  status.value = ''
  suiteFilter.value = null
}

function switchView(v: View) {
  view.value = v
  category.value = 'all'
  suiteFilter.value = null
}

// ---------- 分类栏滑块：跟着选中的那个移动 ----------
const chipBar = ref<HTMLElement | null>(null)
const chipEls = new Map<string, HTMLElement>()
const thumb = ref({ left: 0, width: 0, ready: false })
function placeThumb() {
  const el = chipEls.get(category.value)
  if (!el) return
  thumb.value = { left: el.offsetLeft, width: el.offsetWidth, ready: true }
}
watch([category, chips, view], () => nextTick(placeThumb), { deep: true })
watch(chips, (list) => {
  // 搜索后选中的分类没了：回到「全部」
  if (category.value !== 'all' && !list.some((c) => c.key === category.value)) category.value = 'all'
})

// ---------- 套件横排：左右翻页按钮 ----------
const strip = ref<HTMLElement | null>(null)
const canPrev = ref(false)
const canNext = ref(false)
function updateArrows() {
  const el = strip.value
  if (!el) return
  canPrev.value = el.scrollLeft > 4
  canNext.value = el.scrollLeft + el.clientWidth < el.scrollWidth - 4
}
function page(dir: 1 | -1) {
  const el = strip.value
  if (el) el.scrollBy({ left: dir * el.clientWidth * 0.8, behavior: 'smooth' })
}
watch(showSuites, () => nextTick(updateArrows))

// 套件封面跟着鼠标的光斑
function glow(e: MouseEvent) {
  const el = e.currentTarget as HTMLElement
  const r = el.getBoundingClientRect()
  el.style.setProperty('--mx', `${e.clientX - r.left}px`)
  el.style.setProperty('--my', `${e.clientY - r.top}px`)
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape') {
    if (removing.value) removing.value = null
    else if (detailName.value) detailName.value = null
    else if (addOpen.value) addOpen.value = false
    else return
    e.stopPropagation()
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
    e.preventDefault()
    searchBox.value?.focus()
  }
}

function onDocDown(e: MouseEvent) {
  if (addOpen.value && !(e.target as HTMLElement).closest('.add-wrap')) addOpen.value = false
}

const onResize = () => {
  placeThumb()
  updateArrows()
}

onMounted(() => {
  void loadSkills()
  void loadLibrary()
  void loadSuites().then(() => nextTick(updateArrows))
  window.addEventListener('keydown', onKey, true)
  window.addEventListener('resize', onResize)
  document.addEventListener('mousedown', onDocDown)
  void nextTick(placeThumb)
})
onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKey, true)
  window.removeEventListener('resize', onResize)
  document.removeEventListener('mousedown', onDocDown)
})

const tint = (c: CategoryKey) => ({ '--hue': CATEGORY_STYLE[c].hue })
const cover = (s: SkillSuite) => {
  const [a, b] = SUITE_THEMES[s.theme] ?? SUITE_THEMES.indigo
  return { '--c1': a, '--c2': b }
}
</script>

<template>
  <div class="page-root">
    <div class="page" role="region" :aria-label="t('ui.skills.title')">
      <!-- 顶部：标题、搜索、添加 -->
      <header class="top">
        <div class="title">
          <span class="badge"><Puzzle :size="34" fill="currentColor" stroke-width="1.2" /></span>
          <div>
            <h2>{{ t('ui.skills.pageTitle') }}</h2>
            <p>{{ t('ui.skills.hint') }}</p>
          </div>
        </div>
        <label class="search">
          <Search :size="15" />
          <input ref="searchBox" v-model="query" :placeholder="t('ui.skills.market.search')" />
          <button v-if="query" type="button" class="clear" :aria-label="t('ui.skills.market.clearFilter')" @click="query = ''">
            <X :size="13" />
          </button>
        </label>
        <div class="add-wrap">
          <button type="button" class="btn primary add-btn" :aria-expanded="addOpen" @click="addOpen = !addOpen">
            <Plus :size="17" /> {{ t('ui.skills.market.addSkill') }}
          </button>
          <Transition name="pop">
            <div v-if="addOpen" class="add-pop" role="dialog" :aria-label="t('ui.skills.market.addTitle')">
              <p class="pop-title">{{ t('ui.skills.market.addTitle') }}</p>
              <button type="button" class="pop-item" :disabled="!!busy" @click="runAdd('file')">
                <span class="pi"><component :is="busy === 'file' ? Loader2 : Upload" :size="16" :class="{ spin: busy === 'file' }" /></span>
                <span><strong>{{ t('ui.skills.fromFile') }}</strong><small>{{ t('ui.skills.fromFileHint') }}</small></span>
              </button>
              <button type="button" class="pop-item" :disabled="!!busy" @click="runAdd('folder')">
                <span class="pi"><component :is="busy === 'folder' ? Loader2 : FolderOpen" :size="16" :class="{ spin: busy === 'folder' }" /></span>
                <span><strong>{{ t('ui.skills.fromFolder') }}</strong><small>{{ t('ui.skills.fromFolderHint') }}</small></span>
              </button>
              <form class="pop-url" @submit.prevent="runAdd('url')">
                <Link2 :size="15" />
                <input v-model="url" placeholder="https://github.com/owner/repo" :disabled="busy === 'url'" />
                <button type="submit" class="btn primary" :disabled="!url.trim() || !!busy">
                  <component :is="busy === 'url' ? Loader2 : CloudDownload" :size="14" :class="{ spin: busy === 'url' }" />
                </button>
              </form>
              <p class="pop-note"><TriangleAlert :size="13" /> {{ t('ui.skills.safety') }}</p>
            </div>
          </Transition>
        </div>
      </header>

      <!-- 视图切换（下划线标签）+ 刷新 -->
      <div class="subbar">
        <div class="tabs" role="tablist">
          <button type="button" role="tab" :aria-selected="view === 'market'" :class="{ on: view === 'market' }" @click="switchView('market')">
            {{ t('ui.skills.market.tabMarket') }}
          </button>
          <button type="button" role="tab" :aria-selected="view === 'mine'" :class="{ on: view === 'mine' }" @click="switchView('mine')">
            {{ t('ui.skills.market.tabMine') }}
            <em>{{ state.skills.length }}</em>
          </button>
          <button type="button" role="tab" :aria-selected="view === 'updates'" :class="{ on: view === 'updates' }" @click="switchView('updates')">
            {{ t('ui.skills.market.tabUpdates') }}
            <em v-if="updateItems.length" class="hot">{{ updateItems.length }}</em>
          </button>
        </div>
        <button type="button" class="icon-btn" :title="t('ui.skills.market.refresh')" @click="refresh">
          <RefreshCw :size="16" :class="{ spin: libraryLoading }" />
        </button>
        <span class="spacer" />
        <button v-if="view === 'mine'" type="button" class="icon-btn" :title="t('ui.skills.openFolder')" @click="bridge.openSkillsFolder().catch(fail)">
          <FolderOpen :size="16" />
        </button>
      </div>

      <div class="scroll">
        <!-- 精选技能套件：一行四张，「查看更多」展开全部 -->
        <section v-if="showSuites" class="suites">
          <div class="sec-head">
            <h3><Star :size="17" fill="currentColor" class="star" /> {{ t('ui.skills.market.featuredSuites') }}</h3>
            <span class="spacer" />
            <button v-if="suites.length > 4" type="button" class="see-more" @click="suitesExpanded = !suitesExpanded">
              {{ suitesExpanded ? t('ui.skills.market.collapse') : t('ui.skills.market.seeMore') }} <ChevronRight :size="15" :class="{ up: suitesExpanded }" />
            </button>
          </div>
          <div class="suite-grid">
            <article v-for="(s, i) in shownSuites" :key="s.id" class="suite" :style="{ ...cover(s), '--i': i }">
              <div class="suite-top">
                <span class="suite-icon"><component :is="SUITE_ICONS[s.icon] ?? SUITE_ICONS.package" :size="26" /></span>
                <div class="suite-body">
                  <h4>{{ s.name }}</h4>
                  <p :title="s.description">{{ s.description }}</p>
                </div>
              </div>
              <footer class="suite-foot">
                <div class="progress">
                  <small class="n">{{ t('ui.skills.market.suiteCount', { n: s.skills.length }) }}</small>
                  <div class="bar-row">
                    <span class="bar"><i :style="{ width: `${(suiteState(s).done / Math.max(1, suiteState(s).total)) * 100}%` }" /></span>
                    <small>{{ t('ui.skills.market.suiteProgress', { done: suiteState(s).done, n: suiteState(s).total }) }}</small>
                  </div>
                </div>
                <button type="button" class="suite-btn" @click="viewSuite(s.id)">
                  {{ t('ui.skills.market.viewSuite') }} <ChevronRight :size="14" />
                </button>
              </footer>
            </article>
          </div>
        </section>

        <span class="skills-list-anchor" aria-hidden="true" />
        <!-- 正在看某个套件：名称、进度、一键全装、退出 -->
        <div v-if="activeSuite && view === 'market'" class="suite-bar" :style="cover(activeSuite)">
          <span class="suite-icon sm"><component :is="SUITE_ICONS[activeSuite.icon] ?? SUITE_ICONS.package" :size="18" /></span>
          <div class="sb-text">
            <strong>{{ activeSuite.name }}</strong>
            <small>{{ t('ui.skills.market.suiteProgress', { done: suiteState(activeSuite).done, n: suiteState(activeSuite).total }) }}</small>
          </div>
          <span class="spacer" />
          <button v-if="suiteRun?.id === activeSuite.id" type="button" class="btn primary" disabled>
            <Loader2 :size="14" class="spin" /> {{ t('ui.skills.market.installing', { done: suiteRun.done, n: suiteRun.total }) }}
          </button>
          <button v-else-if="suiteState(activeSuite).complete" type="button" class="btn" disabled>
            <Check :size="14" /> {{ t('ui.skills.market.allInstalled') }}
          </button>
          <button v-else type="button" class="btn primary" :disabled="!!suiteRun" @click="installSuite(activeSuite)">
            <CloudDownload :size="14" /> {{ t('ui.skills.market.installAll') }}
          </button>
          <button type="button" class="icon-btn" :aria-label="t('ui.skills.market.close')" @click="suiteFilter = null"><X :size="16" /></button>
        </div>

        <!-- 分类 -->
        <div v-if="pool.length" class="filter-row">
        <nav ref="chipBar" class="chips" :aria-label="t('ui.skills.market.fields.category')">
          <button
            :ref="(el) => el && chipEls.set('all', el as HTMLElement)"
            type="button"
            class="chip"
            :class="{ on: category === 'all' }"
            @click="category = 'all'"
          >
            {{ t('ui.skills.market.all') }} <em>{{ searched.length }}</em>
          </button>
          <button
            v-for="c in chips"
            :key="c.key"
            :ref="(el) => el && chipEls.set(c.key, el as HTMLElement)"
            type="button"
            class="chip"
            :class="{ on: category === c.key }"
            :style="tint(c.key)"
            @click="category = c.key"
          >
            {{ t(`ui.skills.market.categories.${c.key}`) }}
          </button>
        </nav>
        <div v-if="view !== 'mine'" class="selects">
          <FilterSelect v-model="sortBy" :options="sortOptions" :width="150" />
          <FilterSelect v-model="source" :options="sourceOptions" :width="150" />
          <FilterSelect v-model="status" :options="statusOptions" :width="150" />
        </div>
        </div>

        <!-- 技能广场 / 更新 -->
        <template v-if="view !== 'mine'">
          <div v-if="libraryLoading && !library?.length" class="grid">
            <div v-for="i in 6" :key="i" class="card skeleton" aria-hidden="true">
              <span class="sk tile" />
              <span class="sk l1" />
              <span class="sk l2" />
              <span class="sk l3" />
            </div>
          </div>
          <div v-else-if="libraryError && !library?.length" class="empty">
            <span class="empty-ill"><TriangleAlert :size="24" /></span>
            <p>{{ t('ui.skills.libraryError', { msg: libraryError }) }}</p>
            <button type="button" class="btn" @click="loadLibrary()"><RefreshCw :size="14" /> {{ t('ui.skills.market.retry') }}</button>
          </div>
          <div v-else-if="library && library.length === 0" class="empty">
            <span class="empty-ill"><PackageOpen :size="24" /></span>
            <p>{{ t('ui.skills.libraryEmpty') }}</p>
          </div>
          <div v-else-if="view === 'updates' && !updateItems.length" class="empty">
            <span class="empty-ill"><Check :size="24" /></span>
            <p>{{ t('ui.skills.market.upToDate') }}</p>
          </div>
          <div v-else-if="!visible.length && filtering" class="empty">
            <span class="empty-ill"><Search :size="24" /></span>
            <p>{{ t('ui.skills.market.noMatch') }}</p>
            <small>{{ t('ui.skills.market.noMatchHint') }}</small>
            <button type="button" class="btn" @click="clearFilters">{{ t('ui.skills.market.clearFilter') }}</button>
          </div>
          <div v-else :key="`m-${category}`" class="grid">
            <article
              v-for="(it, i) in visible"
              :key="it.name"
              class="card"
              :style="{ ...tint(it.category), '--i': Math.min(i, 14) }"
              tabindex="0"
              @click="detailName = it.name"
              @keydown.enter.self="detailName = it.name"
            >
              <div class="card-top">
                <span class="tile"><component :is="CATEGORY_STYLE[it.category].icon" :size="26" /></span>
                <div class="names">
                  <strong :title="it.title">{{ it.title }}</strong>
                  <code>{{ it.name }}</code>
                  <p class="desc" :title="it.description">{{ it.description }}</p>
                </div>
              </div>
              <div class="card-foot">
                <span class="tags">
                  <span class="meta src"><Package :size="14" /> {{ t(`ui.skills.market.source.${sourceOf(it)}`) }}</span>
                  <span v-if="it.version" class="meta">v{{ it.version }}</span>
                  <span class="tag cat">{{ t(`ui.skills.market.categories.${it.category}`) }}</span>
                  <span v-if="it.lib?.required" class="tag amber">{{ t('ui.skills.required') }}</span>
                </span>
                <span v-if="isInstalled(it.name) && !it.lib?.updatable && !installing.has(it.name)" class="got-pill" :class="{ pop: justInstalled.has(it.name) }">
                  <Check :size="14" /> {{ t('ui.skills.installedShort') }}
                </span>
                <button
                  v-else
                  type="button"
                  class="get"
                  :class="{ busy: installing.has(it.name), upd: it.lib?.updatable }"
                  :disabled="installing.has(it.name) || !!suiteRun"
                  :aria-label="it.lib?.updatable ? t('ui.skills.update') : t('ui.skills.install')"
                  @click.stop="installFromLibrary(it.name)"
                >
                  <Loader2 v-if="installing.has(it.name)" :size="14" class="spin" />
                  <template v-else>{{ it.lib?.updatable ? t('ui.skills.update') : t('ui.skills.install') }}</template>
                </button>
                <button type="button" class="more-btn" :title="t('ui.skills.market.details')" :aria-label="t('ui.skills.market.details')" @click.stop="detailName = it.name">
                  <MoreHorizontal :size="16" />
                </button>
              </div>
            </article>
          </div>
        </template>

        <!-- 已安装 -->
        <template v-else>
          <div v-if="!state.loaded.skills && !state.skills.length" class="grid">
            <div v-for="i in 4" :key="i" class="card skeleton" aria-hidden="true">
              <span class="sk tile" />
              <span class="sk l1" />
              <span class="sk l2" />
              <span class="sk l3" />
            </div>
          </div>
          <div v-else-if="!state.skills.length" class="empty">
            <span class="empty-ill"><Puzzle :size="24" /></span>
            <p>{{ t('ui.skills.empty') }}</p>
            <button type="button" class="btn primary" @click="switchView('market')"><Sparkles :size="14" /> {{ t('ui.skills.market.mineEmptyAction') }}</button>
          </div>
          <div v-else-if="!visible.length" class="empty">
            <span class="empty-ill"><Search :size="24" /></span>
            <p>{{ t('ui.skills.market.noMatch') }}</p>
            <button type="button" class="btn" @click="clearFilters">{{ t('ui.skills.market.clearFilter') }}</button>
          </div>
          <section v-for="g in groups" v-else :key="`${g.key}-${category}`" class="group">
            <h3 class="group-title">{{ t(`ui.skills.market.groups.${g.key}`) }} <em>{{ g.items.length }}</em></h3>
            <div class="grid">
              <article
                v-for="(it, i) in g.items"
                :key="it.name"
                class="card"
                :class="{ off: !it.mine!.enabled }"
                :style="{ ...tint(it.category), '--i': Math.min(i, 14) }"
                tabindex="0"
                @click="detailName = it.name"
                @keydown.enter.self="detailName = it.name"
              >
                <div class="card-top">
                  <span class="tile"><component :is="CATEGORY_STYLE[it.category].icon" :size="26" /></span>
                  <div class="names">
                    <strong :title="it.title">{{ it.title }}</strong>
                    <code>{{ it.name }}</code>
                    <p class="desc" :title="it.description">{{ it.description }}</p>
                  </div>
                </div>
                <div class="card-foot">
                  <span class="tags">
                    <span v-if="it.mine!.required" class="tag amber">{{ t('ui.skills.required') }}</span>
                    <span v-if="it.lib?.updatable" class="tag teal">{{ t('ui.skills.market.updatable') }}</span>
                    <span v-if="!it.mine!.enabled" class="tag">{{ t('ui.skills.market.disabled') }}</span>
                    <span v-if="it.version" class="meta">v{{ it.version }}</span>
                    <span class="tag cat">{{ t(`ui.skills.market.categories.${it.category}`) }}</span>
                  </span>
                  <button
                    type="button"
                    class="tgl"
                    role="switch"
                    :aria-checked="it.mine!.enabled"
                    :class="{ on: it.mine!.enabled }"
                    :disabled="it.mine!.required"
                    :title="it.mine!.required ? t('ui.skills.requiredHint') : t('ui.skills.toggle')"
                    @click.stop="toggle(it.mine!)"
                  >
                    <i />
                  </button>
                </div>
              </article>
            </div>
          </section>
        </template>
      </div>
    </div>

    <!-- 详情抽屉 -->
    <Transition name="fade">
      <div v-if="detail" class="scrim" @mousedown.self="detailName = null" />
    </Transition>
    <Transition name="drawer">
      <aside v-if="detail" class="drawer" role="dialog" :aria-label="detail.title" :style="tint(detail.category)">
        <div class="drawer-cover">
          <span class="weave" aria-hidden="true" />
          <button type="button" class="icon-btn close" :aria-label="t('ui.skills.market.close')" @click="detailName = null"><X :size="16" /></button>
          <span class="tile big"><component :is="CATEGORY_STYLE[detail.category].icon" :size="26" /></span>
        </div>
        <div class="drawer-body">
          <h3>{{ detail.title }}</h3>
          <code class="raw">{{ detail.name }}</code>
          <div class="tags">
            <span class="tag cat">{{ t(`ui.skills.market.categories.${detail.category}`) }}</span>
            <span v-if="detail.mine" class="tag">{{ sourceLabel(detail.mine) }}</span>
            <span v-if="detail.lib?.required || detail.mine?.required" class="tag amber">{{ t('ui.skills.required') }}</span>
            <span v-if="detail.lib?.origin === '内置'" class="tag indigo">{{ t('ui.skills.market.builtin') }}</span>
            <span v-if="detail.lib?.updatable" class="tag teal">{{ t('ui.skills.market.updatable') }}</span>
          </div>
          <p class="full-desc">{{ detail.description }}</p>

          <dl>
            <template v-if="detail.version">
              <dt>{{ t('ui.skills.market.fields.version') }}</dt>
              <dd>v{{ detail.version }}</dd>
            </template>
            <template v-if="detail.author">
              <dt>{{ t('ui.skills.fields.author') }}</dt>
              <dd>{{ detail.author }}<span v-if="detail.mine?.license"> · {{ detail.mine.license }}</span></dd>
            </template>
            <template v-if="detail.mine?.origin || detail.lib?.origin">
              <dt>{{ t('ui.skills.fields.origin') }}</dt>
              <dd class="wrap">{{ detail.mine?.origin || detail.lib?.origin }}</dd>
            </template>
            <template v-if="detail.mine">
              <dt>{{ t('ui.skills.fields.content') }}</dt>
              <dd>{{ t('ui.skills.fileCount', { n: detail.mine.files.length + 1 }) }} · {{ kb(detail.mine.bytes) }}</dd>
              <dt>{{ t('ui.skills.fields.status') }}</dt>
              <dd>{{ detail.mine.enabled ? t('ui.skills.statusOn') : t('ui.skills.statusOff') }}</dd>
            </template>
            <template v-else-if="detail.lib?.size">
              <dt>{{ t('ui.skills.market.fields.size') }}</dt>
              <dd>{{ kb(detail.lib.size) }}</dd>
            </template>
          </dl>

          <p v-if="detail.mine?.mcpServers?.length" class="note" :title="t('ui.skills.needsMcpHint')">
            <Link2 :size="14" /> {{ t('ui.skills.needsMcp', { list: detail.mine.mcpServers.map(mcpLabel).join(', ') }) }}
          </p>
          <p v-if="detail.mine?.scripts.length" class="note warn">
            <FileCode2 :size="14" />
            <span>
              {{ t('ui.skills.scripts', { n: detail.mine.scripts.length }) }}
              <code>{{ detail.mine.scripts.join('、') }}</code>
            </span>
          </p>
        </div>

        <footer class="drawer-foot">
          <template v-if="detail.mine">
            <button type="button" class="btn primary" @click="useInChat(detail.name)"><MessageSquarePlus :size="15" /> {{ t('ui.skills.useInChat') }}</button>
            <button v-if="detail.lib?.updatable" type="button" class="btn" :disabled="installing.has(detail.name)" @click="installFromLibrary(detail.name)">
              <component :is="installing.has(detail.name) ? Loader2 : CloudDownload" :size="15" :class="{ spin: installing.has(detail.name) }" /> {{ t('ui.skills.update') }}
            </button>
            <button type="button" class="icon-btn" :title="t('ui.skills.openSkill')" @click="bridge.openSkillsFolder(detail.mine.directory).catch(fail)"><FolderOpen :size="16" /></button>
            <span class="spacer" />
            <button
              type="button"
              class="tgl"
              role="switch"
              :aria-checked="detail.mine.enabled"
              :class="{ on: detail.mine.enabled }"
              :disabled="detail.mine.required"
              :title="detail.mine.required ? t('ui.skills.requiredHint') : t('ui.skills.toggle')"
              @click="toggle(detail.mine)"
            >
              <i />
            </button>
            <button v-if="!detail.mine.organization" type="button" class="icon-btn danger" :title="t('ui.skills.uninstall')" @click="removing = detail.mine">
              <Trash2 :size="16" />
            </button>
          </template>
          <template v-else>
            <button
              type="button"
              class="btn primary wide"
              :disabled="installing.has(detail.name) || !!suiteRun || (isInstalled(detail.name) && !detail.lib?.updatable)"
              @click="installFromLibrary(detail.name)"
            >
              <component :is="installing.has(detail.name) ? Loader2 : isInstalled(detail.name) ? Check : CloudDownload" :size="15" :class="{ spin: installing.has(detail.name) }" />
              {{ detail.lib?.updatable ? t('ui.skills.update') : isInstalled(detail.name) ? t('ui.skills.installedShort') : t('ui.skills.install') }}
            </button>
          </template>
        </footer>
      </aside>
    </Transition>

    <div v-if="removing" class="scrim top-scrim" @mousedown.self="removing = null">
      <div class="confirm" role="alertdialog">
        <h3>{{ t('ui.skills.uninstallTitle', { name: removing.name }) }}</h3>
        <p>{{ t('ui.skills.uninstallBody') }}</p>
        <div class="actions">
          <button type="button" class="btn" @click="removing = null">{{ t('ui.fullAccess.cancel') }}</button>
          <button type="button" class="btn danger" @click="confirmRemove">{{ t('ui.skills.uninstall') }}</button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* 主区域页面（侧栏选中后显示在右侧，和资料库、插件页一样，不是弹窗） */
.page-root {
  position: relative;
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  /* 顶部一层浅蓝光晕，和首页的欢迎区一致（企业版样式） */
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
h2 {
  margin: 0;
  font-size: calc(28px * var(--font-scale));
  font-weight: 700;
  letter-spacing: -0.01em;
  line-height: 1.25;
}
.title p {
  margin: 6px 0 0;
  font-size: var(--t-md);
  color: var(--ink-soft);
  overflow: hidden;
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
  font-size: var(--t-sm);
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
.add-wrap {
  position: relative;
}
.add-btn {
  height: 44px;
  border-radius: 10px;
  padding: 0 20px 0 16px;
  font-size: var(--t-md);
  font-weight: 600;
  background: var(--action);
  border-color: var(--action);
  box-shadow: 0 4px 12px -4px color-mix(in srgb, var(--action) 60%, transparent);
}
.add-pop {
  position: absolute;
  top: calc(100% + 8px);
  right: 0;
  z-index: 40;
  width: 340px;
  padding: 8px;
  border: 1px solid var(--line);
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  transform-origin: top right;
}
.pop-title {
  margin: 4px 8px 6px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.pop-item {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  width: 100%;
  padding: 9px 8px;
  border-radius: var(--r-md);
  text-align: left;
}
.pop-item:hover:not(:disabled) {
  background: var(--chip);
}
.pop-item > span:last-child {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.pop-item strong {
  font-size: var(--t-sm);
  font-weight: 550;
}
.pop-item small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  line-height: 1.45;
}
.pi {
  display: grid;
  place-items: center;
  flex: none;
  width: 30px;
  height: 30px;
  border-radius: 9px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.pop-url {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 6px 4px 4px;
  padding: 0 4px 0 10px;
  height: 36px;
  border: 1px solid var(--line-strong);
  border-radius: var(--r-md);
  color: var(--ink-faint);
}
.pop-url:focus-within {
  border-color: var(--indigo);
}
.pop-url input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: transparent;
  font-size: var(--t-sm);
  color: var(--ink);
}
.pop-url .btn {
  height: 28px;
  padding: 0 10px;
}
.pop-note {
  display: flex;
  gap: 6px;
  margin: 8px 8px 4px;
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
  line-height: 1.5;
}
.pop-note svg {
  flex: none;
  margin-top: 2px;
}

/* ---------- 视图切换：下划线标签 ---------- */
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
  font-style: normal;
  font-size: calc(11px * var(--font-scale));
  font-weight: 500;
  line-height: 18px;
  color: var(--ink-soft);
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

/* ---------- 精选技能套件 ---------- */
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
.suite-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(250px, 1fr));
  gap: 14px;
}
.suite {
  display: flex;
  flex-direction: column;
  gap: 14px;
  min-width: 0;
  padding: 18px 18px 16px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  animation: rise 420ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
  animation-delay: calc(var(--i) * 60ms);
  transition:
    transform 200ms cubic-bezier(0.2, 0.8, 0.2, 1),
    box-shadow 200ms,
    border-color 200ms;
}
.suite:hover {
  transform: translateY(-2px);
  border-color: color-mix(in srgb, var(--c1) 35%, var(--line));
  box-shadow: 0 12px 26px -14px color-mix(in srgb, var(--c1) 55%, transparent);
}
.suite-top {
  display: flex;
  align-items: center;
  gap: 14px;
  min-width: 0;
}
.suite-icon {
  display: grid;
  place-items: center;
  flex: none;
  width: 56px;
  height: 56px;
  border-radius: 16px;
  background: linear-gradient(145deg, color-mix(in srgb, var(--c1) 14%, var(--cloth)), color-mix(in srgb, var(--c2) 24%, var(--cloth)));
  color: var(--c1);
}
.suite-icon.sm {
  width: 36px;
  height: 36px;
  border-radius: 11px;
}
.suite-body {
  min-width: 0;
}
.suite-body h4 {
  margin: 0 0 4px;
  font-size: calc(16px * var(--font-scale));
  font-weight: 700;
}
.suite-body p {
  margin: 0;
  overflow: hidden;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.suite-foot {
  display: flex;
  align-items: flex-end;
  gap: 10px;
}
.progress {
  flex: 1;
  min-width: 0;
}
.progress .n {
  display: block;
  margin-bottom: 6px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.bar-row {
  display: flex;
  align-items: center;
  gap: 8px;
}
.progress .bar {
  flex: 1;
  max-width: 96px;
  height: 5px;
  border-radius: 3px;
  background: color-mix(in srgb, var(--ink) 9%, transparent);
  overflow: hidden;
}
.progress .bar i {
  display: block;
  height: 100%;
  border-radius: 3px;
  background: linear-gradient(90deg, var(--c1), var(--c2));
}
.progress small:not(.n) {
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.suite-btn {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  flex: none;
  height: 32px;
  padding: 0 10px 0 14px;
  border: 1px solid var(--line);
  border-radius: 9px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-sm);
  font-weight: 600;
}
.suite-btn:hover {
  border-color: var(--indigo);
  background: var(--indigo-wash);
}
/* 详情抽屉封面的织纹 */
.weave {
  position: absolute;
  inset: -20px;
  opacity: 0.22;
  background:
    repeating-linear-gradient(45deg, rgba(255, 255, 255, 0.9) 0 2px, transparent 2px 12px),
    repeating-linear-gradient(-45deg, rgba(255, 255, 255, 0.5) 0 2px, transparent 2px 12px);
  mask-image: linear-gradient(100deg, transparent 20%, #000 75%);
}
.skills-list-anchor {
  display: block;
  scroll-margin-top: 8px;
}
.suite-bar {
  display: flex;
  align-items: center;
  gap: 12px;
  margin: 0 0 14px;
  padding: 10px 12px;
  border: 1px solid color-mix(in srgb, var(--c1) 30%, var(--line));
  border-radius: 14px;
  background: color-mix(in srgb, var(--c1) 6%, var(--cloth));
}
.sb-text {
  display: flex;
  flex-direction: column;
  line-height: 1.3;
}
.sb-text strong {
  font-size: var(--t-md);
}
.sb-text small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}

/* ---------- 分类 + 排序 / 来源 / 状态 ---------- */
.filter-row {
  display: flex;
  align-items: center;
  gap: 12px;
  margin: 22px 0 16px;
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
  font-style: normal;
  font-size: calc(12px * var(--font-scale));
  opacity: 0.85;
}

/* ---------- 卡片网格 ---------- */
.grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(360px, 1fr));
  gap: 14px;
}
.group + .group {
  margin-top: 18px;
}
.group-title {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 0 0 10px;
  font-size: var(--t-sm);
  font-weight: 600;
  color: var(--ink-soft);
}
.group-title em {
  font-style: normal;
  font-weight: 400;
  color: var(--ink-faint);
  font-size: var(--t-xs);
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
/* 顶边一道分类色，悬停时展开 */
.card::before {
  content: '';
  position: absolute;
  top: -1px;
  left: 18px;
  right: 18px;
  height: 2px;
  border-radius: 0 0 2px 2px;
  background: var(--hue);
  transform: scaleX(0.18);
  transform-origin: left;
  opacity: 0;
  transition:
    transform 300ms cubic-bezier(0.2, 0.8, 0.2, 1),
    opacity 200ms;
}
.card:hover,
.card:focus-visible {
  transform: translateY(-2px);
  border-color: color-mix(in srgb, var(--hue) 35%, var(--line));
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--hue) 60%, transparent);
}
.card:hover::before,
.card:focus-visible::before {
  transform: scaleX(1);
  opacity: 0.7;
}
.card.off .card-top,
.card.off .desc {
  opacity: 0.55;
}
.card-top {
  display: flex;
  align-items: flex-start;
  gap: 16px;
  min-width: 0;
}
.tile {
  display: grid;
  place-items: center;
  flex: none;
  width: 60px;
  height: 60px;
  border-radius: 16px;
  background: linear-gradient(145deg, color-mix(in srgb, var(--hue) 10%, transparent), color-mix(in srgb, var(--hue) 20%, transparent));
  color: var(--hue);
  transition: transform 260ms cubic-bezier(0.3, 1.4, 0.5, 1);
}
:root[data-theme='dark'] .tile {
  background: color-mix(in srgb, var(--hue) 24%, transparent);
  color: color-mix(in srgb, var(--hue) 50%, #fff);
}
.card:hover .tile {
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
  font-size: calc(15.5px * var(--font-scale));
  font-weight: 650;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.names code,
.cat-name {
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.names code {
  font-family: var(--font-code);
}
.names .desc {
  margin-top: 4px;
  min-height: 0;
  -webkit-line-clamp: 1;
}
.desc {
  flex: 1;
  margin: 0;
  min-height: 2.9em;
  font-size: var(--t-xs);
  line-height: 1.45;
  color: var(--ink-soft);
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}
.card-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: auto;
}
.tags {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-wrap: nowrap;
  align-items: center;
  gap: 12px;
  overflow: hidden;
  white-space: nowrap;
}
.tag {
  padding: 2px 8px;
  border-radius: 6px;
  background: var(--chip);
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
  white-space: nowrap;
}
.tag.amber {
  background: var(--amber-wash);
  color: var(--amber);
}
.tag.indigo {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.tag.teal {
  background: var(--thread-wash);
  color: var(--thread);
}
.tag.cat {
  background: color-mix(in srgb, var(--hue) 13%, transparent);
  color: var(--hue);
}
.meta.src {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.meta {
  font-size: var(--t-xs);
  color: var(--ink-soft);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

/* 安装按钮：文字 → 转圈 → 对勾（弹一下） */
.get {
  flex: none;
  display: inline-grid;
  place-items: center;
  min-width: 60px;
  height: 30px;
  padding: 0 16px;
  border-radius: 999px;
  border: 1px solid color-mix(in srgb, var(--indigo) 55%, transparent);
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-sm);
  font-weight: 600;
  transition:
    background 160ms,
    color 160ms,
    border-color 160ms,
    min-width 220ms;
}
.get:hover:not(:disabled) {
  background: var(--indigo);
  color: #fff;
}
.get.upd {
  border-color: color-mix(in srgb, var(--thread) 50%, transparent);
  color: var(--thread);
}
.get.upd:hover:not(:disabled) {
  background: var(--thread);
  color: #fff;
}
.get.busy {
  min-width: 40px;
  cursor: progress;
}
.get.got {
  min-width: 28px;
  width: 28px;
  padding: 0;
  border-color: transparent;
  background: var(--thread-wash);
  color: var(--thread);
  cursor: default;
}
.get.pop {
  animation: check-pop 520ms cubic-bezier(0.3, 1.6, 0.5, 1);
}
/* 已安装：浅绿底对勾 + 文字 */
.got-pill {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  height: 30px;
  padding: 0 12px;
  border-radius: 999px;
  background: var(--thread-wash);
  color: var(--thread);
  font-size: var(--t-sm);
  font-weight: 600;
}
.got-pill.pop {
  animation: check-pop 520ms cubic-bezier(0.3, 1.6, 0.5, 1);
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

/* 开关 */
.tgl {
  position: relative;
  flex: none;
  width: 36px;
  height: 20px;
  border-radius: 11px;
  background: var(--line-strong);
  transition: background 160ms;
}
.tgl i {
  position: absolute;
  top: 3px;
  left: 3px;
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.2);
  transition: transform 220ms cubic-bezier(0.3, 1.4, 0.5, 1);
}
.tgl.on {
  background: var(--indigo);
}
.tgl.on i {
  transform: translateX(16px);
}
.tgl:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}

/* 骨架屏 */
.card.skeleton {
  cursor: default;
  animation: none;
  min-height: 140px;
}
.sk {
  display: block;
  border-radius: 6px;
  background: linear-gradient(90deg, var(--chip) 0%, var(--cloth-sunk) 50%, var(--chip) 100%);
  background-size: 200% 100%;
  animation: shimmer 1.3s linear infinite;
}
.sk.tile {
  width: 42px;
  height: 42px;
  border-radius: 13px;
}
.sk.l1 {
  width: 45%;
  height: 12px;
}
.sk.l2 {
  width: 92%;
  height: 10px;
}
.sk.l3 {
  width: 70%;
  height: 10px;
}

/* 空状态 */
.empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding: 48px 16px;
  text-align: center;
  color: var(--ink-faint);
  animation: rise 360ms both;
}
.empty p {
  margin: 4px 0 0;
  max-width: 420px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.empty small {
  font-size: var(--t-xs);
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
  animation: float 3.2s ease-in-out infinite;
}

/* ---------- 详情抽屉 ---------- */
.scrim {
  position: absolute;
  inset: 0;
  z-index: 50;
  background: color-mix(in srgb, var(--ink) 22%, transparent);
}
.drawer {
  position: absolute;
  top: 0;
  right: 0;
  bottom: 0;
  z-index: 51;
  width: min(400px, 92%);
  display: flex;
  flex-direction: column;
  background: var(--cloth);
  border-left: 1px solid var(--line);
  box-shadow: -16px 0 40px -20px rgba(0, 0, 0, 0.35);
}
.drawer-cover {
  position: relative;
  flex: none;
  height: 110px;
  background: linear-gradient(135deg, var(--hue), color-mix(in srgb, var(--hue) 55%, var(--indigo)));
}
.drawer-cover .weave {
  inset: 0;
  opacity: 0.18;
}
.drawer-cover .close {
  position: absolute;
  top: 10px;
  right: 10px;
  color: #fff;
  background: rgba(0, 0, 0, 0.18);
}
.tile.big {
  position: absolute;
  left: 22px;
  bottom: -26px;
  width: 60px;
  height: 60px;
  border-radius: 18px;
  background: var(--cloth);
  border: 1px solid var(--line);
  box-shadow: var(--shadow-card);
  animation: drop 520ms 120ms cubic-bezier(0.3, 1.4, 0.5, 1) both;
}
.drawer-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 38px 22px 16px;
}
.drawer-body h3 {
  margin: 0;
  font-size: var(--t-lg);
  font-weight: 650;
}
.raw {
  display: block;
  margin-top: 2px;
  font-family: var(--font-code);
  font-size: var(--t-xs);
  color: var(--ink-faint);
  word-break: break-all;
}
.drawer-body .tags {
  margin-top: 10px;
}
.full-desc {
  margin: 14px 0;
  font-size: var(--t-sm);
  line-height: 1.65;
  color: var(--ink-soft);
  white-space: pre-wrap;
}
dl {
  display: grid;
  grid-template-columns: auto 1fr;
  gap: 8px 16px;
  margin: 0 0 14px;
  padding: 12px 14px;
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
  font-size: var(--t-xs);
}
dt {
  color: var(--ink-faint);
}
dd {
  margin: 0;
  color: var(--ink-soft);
}
dd.wrap {
  word-break: break-all;
}
.note {
  display: flex;
  align-items: flex-start;
  gap: 7px;
  margin: 0 0 10px;
  padding: 8px 10px;
  border-radius: var(--r-sm);
  background: var(--chip);
  color: var(--ink-soft);
  font-size: var(--t-xs);
  line-height: 1.5;
}
.note svg {
  flex: none;
  margin-top: 2px;
}
.note.warn {
  background: var(--amber-wash);
  color: var(--amber);
}
.note code {
  color: var(--ink-soft);
  font-family: var(--font-code);
}
.drawer-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 12px 22px 16px;
  border-top: 1px solid var(--line);
}
.drawer-foot .wide {
  flex: 1;
  justify-content: center;
  height: 36px;
}
.icon-btn.danger {
  color: var(--red);
}

.top-scrim {
  z-index: 70;
  display: grid;
  place-items: center;
  padding: 16px;
}
.confirm {
  width: min(400px, 100%);
  padding: 22px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  animation: rise 220ms both;
}
.confirm h3 {
  margin: 0 0 8px;
  font-size: var(--t-lg);
  font-weight: 600;
}
.confirm p {
  margin: 0 0 18px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.confirm .actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

/* ---------- 过渡与动画 ---------- */
.pop-enter-active,
.pop-leave-active {
  transition:
    opacity 160ms,
    transform 200ms cubic-bezier(0.2, 0.8, 0.2, 1);
}
.pop-enter-from,
.pop-leave-to {
  opacity: 0;
  transform: translateY(-6px) scale(0.96);
}
.fade-enter-active,
.fade-leave-active {
  transition: opacity 220ms;
}
.fade-enter-from,
.fade-leave-to {
  opacity: 0;
}
.drawer-enter-active {
  transition: transform 340ms cubic-bezier(0.2, 0.9, 0.25, 1);
}
.drawer-leave-active {
  transition: transform 220ms cubic-bezier(0.4, 0, 1, 1);
}
.drawer-enter-from,
.drawer-leave-to {
  transform: translateX(100%);
}
.spin {
  animation: spin 900ms linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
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
@keyframes check-pop {
  0% {
    transform: scale(0.6);
  }
  60% {
    transform: scale(1.18);
  }
  100% {
    transform: scale(1);
  }
}
@keyframes float {
  50% {
    transform: translateY(-5px);
  }
}
@keyframes drop {
  from {
    opacity: 0;
    transform: translateY(-14px) scale(0.85);
  }
}

@media (max-width: 720px) {
  .page {
    padding: 14px 16px 0;
  }
  .scroll {
    margin: 0 -16px;
    padding: 6px 16px 24px;
  }
  .title p {
    display: none;
  }
  .search,
  .search:focus-within {
    width: 100%;
  }
  .top {
    flex-wrap: wrap;
  }
  .search {
    order: 3;
    flex-basis: 100%;
  }
}

@media (prefers-reduced-motion: reduce) {
  .card,
  .suite,
  .empty,
  .empty-ill,
  .confirm,
  .tile.big,
  .get.pop {
    animation: none;
  }
  .card:hover,
  .suite:hover,
  .card:hover .tile,
  .suite:hover .suite-icon,
  .suite:hover .weave {
    transform: none;
  }
  .drawer-enter-active,
  .drawer-leave-active,
  .chip-thumb.ready,
  .seg-thumb {
    transition: none;
  }
}
</style>
