import { computed, reactive } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { loadCommands, registerFeature, state, toast } from '../../store'
import type { HomeScene, HomeSceneText, SlashCommand } from '../../types'

/**
 * 首页场景卡片 + 新手引导（docs/home-scenes.md）。
 *
 * - 卡片由 IT 在后台配，服务端按部门 / 电脑过滤后给（范围在服务端执行），总开关默认关；
 *   关着时 enabled=false，首页照旧显示原来的「试试这些」，什么都不变；
 * - 卡片只是一段提示词：点了填进输入框，员工改完自己发，所有确认、权限照旧；
 * - 「我做哪类工作」是本机偏好，只用来给「为你推荐」排序，不是部门（部门由 IT 定、在服务端）；
 * - 新手引导只在第一次打开（本机没记过）且有卡片时出现，可以跳过。
 */
/** 首页现在是否显示着（Home 挂载时置 true）：标题栏据此显示版本标识 */
export const homeView = reactive({ shown: false })

export const home = reactive({
  enabled: false,
  scenes: [] as HomeScene[],
  loaded: false,
  /** 新手引导开着 */
  onboarding: false,
  /** 个人周报、做完后的流程提示（features/insights）：和卡片分开开关，跟着同一个列表下发 */
  weeklyReport: false,
  workflowHints: false,
  /** 「我的」页面、存为模板（features/assets） */
  personalAssets: false,
})

export const CATEGORIES = ['office', 'write', 'design', 'shop', 'trade', 'factory'] as const
export type WorkType = (typeof CATEGORIES)[number]

const WORK_KEY = 'flyknit.home.workType'
const ONBOARDED_KEY = 'flyknit.home.onboarded'

function read(key: string): string | null {
  try {
    return localStorage.getItem(key)
  } catch {
    return null
  }
}
function write(key: string, value: string) {
  try {
    localStorage.setItem(key, value)
  } catch {
    // 存不了（隐私模式等）：下次再问一次，不影响使用
  }
}

export const prefs = reactive({
  workType: (read(WORK_KEY) as WorkType | null) ?? null,
  onboarded: read(ONBOARDED_KEY) === '1',
})

export function setWorkType(value: WorkType | null) {
  prefs.workType = value
  if (value) write(WORK_KEY, value)
}

export function markOnboarded() {
  prefs.onboarded = true
  home.onboarding = false
  write(ONBOARDED_KEY, '1')
}

/** 卡片在当前界面语言下的文字（越南语、英语缺的字段用中文） */
export function sceneText(s: HomeScene): HomeSceneText {
  const lang = String(i18n.global.locale.value)
  const part = lang === 'vi-VN' ? s.i18n?.vi : lang === 'en-US' ? s.i18n?.en : undefined
  return {
    title: part?.title || s.title,
    description: part?.description || s.description,
    prompt: part?.prompt || s.prompt,
    needs: part?.needs || s.needs,
  }
}

/** IT 标了「放到快捷按钮」的，最多 3 个 */
export const quickScenes = computed(() => home.scenes.filter((s) => s.quick).slice(0, 3))

/** 「为你推荐」：我选的工作类型排前面，再按本部门在用的人数、新上架 */
export const recommended = computed(() => {
  const mine = prefs.workType
  const score = (s: HomeScene) => (s.category === mine ? 1000 : 0) + s.department_users * 10 + (s.is_new ? 5 : 0)
  return home.scenes
    .map((s, i) => ({ s, i }))
    .sort((a, b) => score(b.s) - score(a.s) || a.i - b.i)
    .map((x) => x.s)
})

/** 有卡片的分类（没卡片的分类不显示标签） */
export const presentCategories = computed(() => CATEGORIES.filter((c) => home.scenes.some((s) => s.category === c)))

export async function loadHomeScenes() {
  try {
    const r = await bridge.listHomeScenes()
    home.enabled = !!r.enabled && r.scenes.length > 0
    home.scenes = r.enabled ? r.scenes : []
    home.weeklyReport = !!r.weekly_report
    home.workflowHints = !!r.workflow_hints
    home.personalAssets = !!r.personal_assets
  } catch {
    // 老宿主没有这个接口：首页照旧
    home.enabled = false
    home.scenes = []
    home.weeklyReport = false
    home.workflowHints = false
    home.personalAssets = false
  }
  home.loaded = true
  if (home.enabled && !prefs.onboarded) home.onboarding = true
}

/** 点了卡片：报一次「用了」（服务端只记哪台电脑哪天用过，用来算本部门多少人在用）。失败不打扰员工 */
export function reportUse(id: string) {
  void bridge.useHomeScene(id).catch(() => {})
}

/** 快捷指令名：卡片标题去掉空格和标点，最多 20 个字（宿主只认字母、数字、中文、_ 和 -） */
export function commandName(title: string) {
  return title
    .replace(/[^\p{L}\p{N}_-]/gu, '')
    .slice(0, 20)
    .toLowerCase()
}

/** 新手引导第 3 步「存成快捷指令」：存进员工自己的快捷指令（只在本机），同名的覆盖 */
export async function saveAsCommand(s: HomeScene): Promise<boolean> {
  const text = sceneText(s)
  const name = commandName(text.title) || 'scene'
  await loadCommands()
  const mine: SlashCommand[] = state.commands.mine.filter((c) => c.name !== name)
  mine.push({ name, title: text.title, description: text.description, template: text.prompt })
  try {
    const r = await bridge.saveCommands(mine)
    if (!r.ok) {
      toast(r.message)
      return false
    }
    await loadCommands()
    toast(i18n.global.t('ui.homeScenes.onboarding.savedCommand', { name }))
    return true
  } catch (e) {
    toast(String((e as Error).message ?? e))
    return false
  }
}

registerFeature({
  id: 'homeScenes',
  eventPrefix: 'homeScenes.',
  onEvent(e) {
    if (e.type === 'homeScenes.changed') void loadHomeScenes()
  },
})

void loadHomeScenes()
