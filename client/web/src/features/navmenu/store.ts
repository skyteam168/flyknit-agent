/**
 * 左侧导航菜单自定义（参照 WorkBuddy「发现 → 自定义菜单」）：哪些放在一级菜单、哪些收进「更多」，以及顺序。
 * 「新建任务」固定在最上面，不参与排序。记在本机（localStorage），每个人按自己的习惯排。
 *
 * 菜单项本身（图标、文字、点了做什么、是否显示）在 Sidebar 里定义；这里只管 ID 的排列。
 * 以后新加的菜单项：没出现在已存的排列里的，放回它默认所在的那一组末尾，不会凭空消失。
 */
import { reactive } from 'vue'

export type NavId =
  | 'experts' | 'teams' | 'projects' | 'tasks' | 'library' | 'skills' | 'connectors' | 'plugins' | 'schedules'
  | 'memory' | 'usage' | 'trash' | 'shares' | 'meeting' | 'assets' | 'demo'

// 录音纪要（features/meeting）：IT 没开时不显示；开了就在一级菜单里（领导开会常用）
// 「我的」（features/assets）：IT 没开就不显示；开了放在一级菜单最后
// 演示一遍（features/demo）：IT 没开就不显示
export const DefaultMain: NavId[] = ['experts', 'teams', 'projects', 'tasks', 'library', 'skills', 'connectors', 'plugins', 'schedules', 'meeting', 'assets', 'demo']
export const DefaultMore: NavId[] = ['shares', 'memory', 'usage', 'trash']
const All = new Set<NavId>([...DefaultMain, ...DefaultMore])

const Key = 'flyknit.nav'

function read(): { main: NavId[]; more: NavId[] } {
  try {
    const raw = JSON.parse(localStorage.getItem(Key) ?? 'null') as { main?: unknown; more?: unknown } | null
    if (raw && Array.isArray(raw.main) && Array.isArray(raw.more)) {
      return normalize(raw.main as string[], raw.more as string[])
    }
  } catch {
    // 读不了就用默认的
  }
  return { main: [...DefaultMain], more: [...DefaultMore] }
}

/** 去掉不认识、重复的；漏掉的（新加的菜单项）放回默认那一组的末尾 */
export function normalize(main: string[], more: string[]): { main: NavId[]; more: NavId[] } {
  const seen = new Set<string>()
  const keep = (list: string[]) => list.filter((x): x is NavId => All.has(x as NavId) && !seen.has(x) && !!seen.add(x))
  const m = keep(main)
  const o = keep(more)
  for (const id of DefaultMain) if (!seen.has(id)) m.push(id)
  for (const id of DefaultMore) if (!seen.has(id)) o.push(id)
  return { main: m, more: o }
}

export const navLayout = reactive(read())

function save() {
  try {
    localStorage.setItem(Key, JSON.stringify({ main: navLayout.main, more: navLayout.more }))
  } catch {
    // 存不了只在这次打开期间有效
  }
}

export type NavZone = 'main' | 'more'

/** 把一项挪到某一组的某个位置（拖拽结束时调） */
export function moveNav(id: NavId, to: NavZone, index: number) {
  const from: NavZone = navLayout.main.includes(id) ? 'main' : 'more'
  const src = navLayout[from]
  const at = src.indexOf(id)
  if (at < 0) return
  src.splice(at, 1)
  const dst = navLayout[to]
  // 同一组里往后挪：拿掉自己以后，目标位置要往前一格
  const i = Math.max(0, Math.min(from === to && at < index ? index - 1 : index, dst.length))
  dst.splice(i, 0, id)
  save()
}

export function resetNav() {
  navLayout.main = [...DefaultMain]
  navLayout.more = [...DefaultMore]
  save()
}

/** 自定义菜单对话框开没开 */
export const navUi = reactive({ customizing: false })
