/**
 * 左侧导航打开的整页（任务中心、团队、技能……）的登记处（docs/extension-architecture.md）。
 *
 * 为什么要登记：
 * - 以前 App.vue 里一长串 v-else-if 接页面，每加一页都要改底座；现在页面在自己的功能模块里 registerPage，App 只认 state.view。
 * - 页面用到时才加载（各自单独打包），启动时不用把十几个页面一起下载、解析。
 * - 所有页面都放进同一个外壳（App.vue 的 .page-host）里，外壳负责滚动：页面自己忘了写滚动，内容也不会被裁掉
 *   （团队页不能滚动就是这么来的）。
 */
import { defineAsyncComponent, h, markRaw, type Component } from 'vue'

/** 页面发出 use 事件时，App 怎么接：text = 把文字填进输入框；skill = 用这个技能开始。 */
export type PageUse = 'text' | 'skill'

export interface PageEntry {
  view: string
  component: Component
  use?: PageUse
}

const pages = new Map<string, PageEntry>()

// 加载很快（本地文件），超过 150ms 才显示占位，避免一闪
const Loading = { render: () => h('div', { class: 'page-loading', 'aria-busy': 'true' }) }

export function registerPage(
  view: string,
  load: () => Promise<{ default: Component }>,
  options: { use?: PageUse } = {},
) {
  const component = markRaw(defineAsyncComponent({ loader: load, loadingComponent: Loading, delay: 150 }))
  pages.set(view, { view, component, use: options.use })
}

export function pageFor(view: string): PageEntry | null {
  return pages.get(view) ?? null
}

/** 已登记的页面（冒烟测试逐个打开） */
export function registeredPages(): string[] {
  return [...pages.keys()]
}
