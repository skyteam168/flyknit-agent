import { reactive, watch } from 'vue'
import { bridge } from '../../bridge'
import { i18n } from '../../i18n'
import { newConversation, state, toast } from '../../store'
import type { AssetTemplate, OutputFile } from '../../types'
import { home } from '../home/store'
import { registerPage } from '../../pages'

/**
 * 个人资产（docs/personal-assets.md）：「我的」页面 + 存为我的模板 + 按模板做。
 *
 * - IT 在后台「首页场景」打开「个人资产」（默认关）才出现；数据都只在这台电脑上；
 * - 快捷指令、AI 学会的技能、记住的偏好、收藏的文件、定时任务用已有的接口和编辑界面，这里只汇总、跳过去；
 * - 按模板做 = 新开一个对话，把模板文件作为附件放进输入框、写好一句话，员工改完自己发。
 *   和员工自己附文件完全一样，不给 AI 多任何权限。
 */
export const assets = reactive({
  templates: [] as AssetTemplate[],
  loaded: false,
  /** 正在「存为我的模板」的文件（弹窗） */
  saving: null as OutputFile | null,
})

/** 和宿主 TemplateStore.Extensions 一致：办公文档、PDF、文本、表格、常见图片 */
const TEMPLATE_EXT = new Set(['docx', 'doc', 'xlsx', 'xls', 'xlsm', 'csv', 'pptx', 'ppt', 'pdf', 'md', 'txt', 'png', 'jpg', 'jpeg', 'webp'])

export function canSaveTemplate(f: OutputFile) {
  return home.personalAssets && f.exists !== false && TEMPLATE_EXT.has((f.extension || f.name.split('.').pop() || '').toLowerCase())
}

const t = (key: string, args?: Record<string, unknown>) => i18n.global.t(key, args ?? {})

export async function loadTemplates() {
  try {
    assets.templates = (await bridge.assetTemplates()) ?? []
  } catch {
    assets.templates = []
  }
  assets.loaded = true
}

export function openAssets() {
  state.view = 'assets'
  void loadTemplates()
}

export async function saveTemplate(path: string, name: string, usage: string): Promise<boolean> {
  try {
    const r = await bridge.assetSaveTemplate(path, name, usage)
    if (!r.ok) {
      toast(r.message || t('ui.assets.template.saveFailed'))
      return false
    }
    toast(t('ui.assets.template.saved', { name: r.template?.name ?? name }))
    await loadTemplates()
    return true
  } catch (e) {
    toast(String((e as Error).message ?? e))
    return false
  }
}

export async function updateTemplate(id: string, name: string, usage: string) {
  if (await bridge.assetUpdateTemplate(id, name, usage).catch(() => false)) await loadTemplates()
  else toast(t('ui.assets.template.saveFailed'))
}

export async function deleteTemplate(id: string) {
  if (await bridge.assetDeleteTemplate(id).catch(() => false)) {
    toast(t('ui.assets.template.deleted'))
    await loadTemplates()
  }
}

/** 按模板做：新对话 + 模板作为附件 + 写好一句话（员工改完自己发） */
export async function useTemplate(tpl: AssetTemplate) {
  const r = await bridge.assetUseTemplate(tpl.id).catch(() => null)
  if (!r) {
    toast(t('ui.assets.template.missing'))
    await loadTemplates()
    return
  }
  newConversation('agent')
  state.pending = [r.attachment]
  state.composerFill =
    t('ui.assets.template.prompt', { name: tpl.name }) + (tpl.usage ? t('ui.assets.template.promptUsage', { usage: tpl.usage }) : '') + t('ui.assets.template.promptTail')
  const i = assets.templates.findIndex((x) => x.id === tpl.id)
  if (i >= 0) assets.templates[i] = r.template
}

/** 用一条快捷指令：新对话、把内容填进输入框 */
export function useCommand(template: string) {
  newConversation('agent')
  state.composerFill = template
}

export function openSettingsPage(page: string) {
  state.settingsPage = page
  state.settingsOpen = true
}

// IT 关掉了：正开着「我的」页面就回到对话
watch(
  () => home.personalAssets,
  (on) => {
    if (!on && state.view === 'assets') state.view = 'chat'
  },
)

// 左侧导航的整页：用到时才加载（src/pages.ts）
registerPage('assets', () => import('./AssetsPage.vue'))
