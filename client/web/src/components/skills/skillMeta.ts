/**
 * 技能广场的展示规则：分类（图标、颜色、自动归类）、显示名、套件封面。
 * 分类以服务端为准（IT 在后台选的）；没选的按名字和说明里的关键词猜一个，猜不出就是「其他」。
 */
import {
  BarChart3,
  Book,
  Briefcase,
  Code2,
  Factory,
  FileSpreadsheet,
  Newspaper,
  Package,
  Palette,
  PenLine,
  Search,
  Shapes,
  Shield,
  Truck,
  Users,
} from '@lucide/vue'
import type { Component } from 'vue'

export const CATEGORY_KEYS = ['office', 'data', 'writing', 'design', 'research', 'production', 'dev', 'other'] as const
export type CategoryKey = (typeof CATEGORY_KEYS)[number]

/** 每类一个图标和色相：卡片图标底色、分类小圆点都用它，深浅主题都靠 color-mix 调 */
export const CATEGORY_STYLE: Record<CategoryKey, { icon: Component; hue: string }> = {
  office: { icon: FileSpreadsheet, hue: '#3b5bdb' },
  data: { icon: BarChart3, hue: '#0c8599' },
  writing: { icon: PenLine, hue: '#e8590c' },
  design: { icon: Palette, hue: '#d6336c' },
  research: { icon: Newspaper, hue: '#7048e8' },
  production: { icon: Factory, hue: '#2b8a3e' },
  dev: { icon: Code2, hue: '#495057' },
  other: { icon: Shapes, hue: '#868e96' },
}

// 猜分类的关键词（中 / 越 / 英都放一点）。顺序有意义：先具体后宽泛
const GUESS: [CategoryKey, RegExp][] = [
  ['production', /排产|生产|车间|质检|品质|工单|物料|仓库|库存|机台|产线|sản xuất|xưởng|chất lượng|production|factory|quality|inventory|mes\b/i],
  ['design', /图片|修图|海报|水印|设计|画|图像|ảnh|thiết kế|image|photo|design|poster|logo/i],
  ['data', /数据|统计|分析|透视|图表|清洗|dữ liệu|phân tích|data|analy|chart|csv|pivot/i],
  ['office', /excel|word|ppt|pdf|表格|文档|报表|周报|月报|会议|纪要|邮件|báo cáo|tài liệu|office|report|sheet|docx|xlsx|meeting/i],
  ['writing', /文案|写作|润色|翻译|稿|总结|摘要|viết|dịch|writ|copy|translat|polish|summar/i],
  ['research', /资讯|新闻|搜索|调研|研究|简报|tin tức|nghiên cứu|news|research|search|brief/i],
  ['dev', /代码|开发|编程|脚本|git|api|部署|安装|配置|lập trình|code|dev|script|deploy|install/i],
]

export function categoryOf(name: string, description: string, given?: string): CategoryKey {
  if (given && (CATEGORY_KEYS as readonly string[]).includes(given)) return given as CategoryKey
  const text = `${name} ${description}`
  for (const [key, re] of GUESS) if (re.test(text)) return key
  return 'other'
}

// 像哈希的名字（一串十六进制、或者很长的无意义字母数字）
const HASHY = /^[0-9a-f]{8,}$|^[a-z0-9]{20,}$/i

/**
 * 卡片上显示的名字：kebab-case 换成空格分词、首字母大写；像哈希的名字没法读，改用说明的第一句。
 * 原名照样在卡片小字里显示——在对话里用技能、排查问题都要原名。
 */
export function displayName(name: string, description: string): string {
  if (HASHY.test(name)) {
    const first = description.split(/[，。,.;；:：\n（(]/)[0]?.trim() ?? ''
    if (first) return first.length > 16 ? `${first.slice(0, 16)}…` : first
    return name.slice(0, 8)
  }
  if (/[㐀-鿿]/.test(name)) return name
  return name
    .split(/[-_\s]+/)
    .filter(Boolean)
    .map((w) => (w.length <= 3 && /^[a-z]+$/.test(w) && ['pdf', 'ppt', 'erp', 'csv', 'api', 'mes', 'ai'].includes(w) ? w.toUpperCase() : w[0].toUpperCase() + w.slice(1)))
    .join(' ')
}

/** 套件封面两色渐变（封面是彩色块，深浅主题都用同一组） */
export const SUITE_THEMES: Record<string, [string, string]> = {
  indigo: ['#4c6ef5', '#7048e8'],
  teal: ['#0ca678', '#1098ad'],
  amber: ['#f59f00', '#e8590c'],
  rose: ['#e64980', '#f76707'],
  sky: ['#1c7ed6', '#22b8cf'],
  violet: ['#7950f2', '#be4bdb'],
  emerald: ['#2f9e44', '#0ca678'],
  slate: ['#495057', '#1c2541'],
}

export const SUITE_ICONS: Record<string, Component> = {
  package: Package,
  briefcase: Briefcase,
  factory: Factory,
  chart: BarChart3,
  pen: PenLine,
  palette: Palette,
  code: Code2,
  search: Search,
  users: Users,
  truck: Truck,
  shield: Shield,
  book: Book,
}
