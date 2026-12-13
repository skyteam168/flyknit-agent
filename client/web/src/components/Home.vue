<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  Code2,
  ImagePlus,
  Megaphone,
  Palette,
  ShoppingBag,
  Sparkles,
  ArrowLeft,
  AppWindow,
  Eye,
  BarChart3,
  FileText,
  FolderTree,
  Download,
  Languages,
  Lightbulb,
  ListChecks,
  Mail,
  MessageSquare,
  Paperclip,
  PanelRightOpen,
  Presentation,
  ScrollText,
  Wrench,
  Zap,
  ChevronRight,
} from '@lucide/vue'
import KnitMark from './KnitMark.vue'
import Composer from './Composer.vue'
import HomeIdeas from './HomeIdeas.vue'
// 首页场景卡片 + 新手引导（features/home，docs/home-scenes.md）：IT 没开时 home.enabled=false，首页照旧
import HomeScenes from '../features/home/HomeScenes.vue'
import TodayCards from '../features/home/TodayCards.vue'
// 个人周报卡片（features/insights）：和场景卡片分开开关
import WeeklyCard from '../features/insights/WeeklyCard.vue'
import FileSuggestions from '../features/home/FileSuggestions.vue'
import Onboarding from '../features/home/Onboarding.vue'
// 首页右侧「任务动态」和底部状态条（企业版样式，只用真实数据）
import ActivityPanel from '../features/home/ActivityPanel.vue'
import HomeStatusBar from '../features/home/HomeStatusBar.vue'
import SceneIcon from '../features/home/SceneIcon.vue'
import HeroArt from '../features/home/HeroArt.vue'
import { home, homeView, prefs, quickScenes, reportUse, sceneText } from '../features/home/store'
import type { HomeScene } from '../types'
import ExpertAvatar from './ExpertAvatar.vue'
import { addWorkspace, callExpert, currentExpert, draftMode, openExperts, selectedWorkspace, setMode, setTranslate, state } from '../store'
// 编码模式（features/code）：首页「编码」直接进 IDE
import { enterIde } from '../features/code/store'
import type { Mode } from '../types'

const { t } = useI18n()

// ---------- 右侧「任务动态」：首页够宽（中间还能留 780px）才出现；收起 / 展开记在本机 ----------
const ActivityKey = 'flyknit.home.activity'
const shell = ref<HTMLElement>()
const shellWidth = ref(0)
const activityOpen = ref(readActivityOpen())
function readActivityOpen() {
  try {
    return localStorage.getItem(ActivityKey) !== '0'
  } catch {
    return true
  }
}
function setActivityOpen(v: boolean) {
  activityOpen.value = v
  try {
    localStorage.setItem(ActivityKey, v ? '1' : '0')
  } catch {
    // 存不了只在这次打开期间有效
  }
}
const activityFits = computed(() => shellWidth.value >= 1080)
let shellObserver: ResizeObserver | undefined
onMounted(() => {
  if (!shell.value) return
  shellObserver = new ResizeObserver(([e]) => (shellWidth.value = e.contentRect.width))
  shellObserver.observe(shell.value)
})
onBeforeUnmount(() => shellObserver?.disconnect())
// 首页时标题栏透明、背景一直铺到窗口顶上（样式在 styles/base.css 的 html.home-on）
onMounted(() => {
  document.documentElement.classList.add('home-on')
  homeView.shown = true
})
onBeforeUnmount(() => {
  document.documentElement.classList.remove('home-on')
  homeView.shown = false
})

const composer = ref<InstanceType<typeof Composer>>()
defineExpose({
  useSkill: (name: string) => composer.value?.useSkill(name),
  fill: (text: string) => composer.value?.fill(text),
})

const modes: { key: Mode; icon: unknown }[] = [
  { key: 'agent', icon: Wrench },
  { key: 'chat', icon: MessageSquare },
  { key: 'translate', icon: Languages },
]

/** 首页「生图」：其实是办事模式 + 输入框开头的「生成图片：」，换一组出图的示例 */
const imageMode = ref(false)
const imageChips = [
  { key: 'product', icon: ShoppingBag },
  { key: 'colorway', icon: Palette },
  { key: 'poster', icon: Megaphone },
  { key: 'notice', icon: FileText },
  { key: 'illustration', icon: Sparkles },
  { key: 'chart', icon: BarChart3 },
]

async function pickMode(key: Mode) {
  imageMode.value = false
  composer.value?.toggleImage(false)
  await setMode(key)
}

async function startImage() {
  if (draftMode.mode !== 'agent') await setMode('agent')
  imageMode.value = true
  composer.value?.toggleImage(true)
}

// 搜索面板里的「生图」操作：新建任务回到首页后，像点了首页「生图」一样
const onImageEntry = () => void startImage()
onMounted(() => window.addEventListener('flyknit:image-entry', onImageEntry))
onBeforeUnmount(() => window.removeEventListener('flyknit:image-entry', onImageEntry))

/** 办事模式（不是生图）且 IT 开了场景卡片：「我想…」代替「试试这些」，快捷按钮前面放 IT 标的场景 */
const scenesOn = computed(() => home.enabled && draftMode.mode === 'agent' && !imageMode.value)
const quick = computed(() => (scenesOn.value ? quickScenes.value : []))

const chips = computed(() => {
  if (imageMode.value && draftMode.mode === 'agent') return imageChips
  switch (draftMode.mode) {
    case 'agent':
      // IT 标的快捷场景放前面，原来的按钮相应少几个，一行还是 6 个
      return [
        { key: 'files', icon: FolderTree },
        { key: 'excel', icon: BarChart3 },
        { key: 'ppt', icon: Presentation },
        { key: 'word', icon: FileText },
        { key: 'install', icon: Download },
        { key: 'open', icon: AppWindow },
      ].slice(0, 6 - quick.value.length)
    case 'chat':
      return [
        { key: 'email', icon: Mail },
        { key: 'explain', icon: Lightbulb },
        { key: 'summary', icon: ScrollText },
        { key: 'plan', icon: ListChecks },
      ]
    default:
      return [
        { key: 'vi', icon: Languages },
        { key: 'zh', icon: Languages },
        { key: 'en', icon: Languages },
        { key: 'km', icon: Languages },
      ]
  }
})

// ---------- 问候：日常使用时按时段问好（第一次打开、没开场景卡片时照旧显示原标题） ----------
const daily = computed(() => home.enabled && prefs.onboarded && !home.onboarding)
const greeting = computed(() => {
  const h = new Date().getHours()
  const part = h < 5 ? 'evening' : h < 11 ? 'morning' : h < 13 ? 'noon' : h < 18 ? 'afternoon' : 'evening'
  const name = (state.app?.owner || state.app?.userName || '').trim()
  return name ? t(`ui.homeScenes.greeting.${part}`, { name }) : t(`ui.homeScenes.greeting.${part}NoName`)
})

/** 点了场景卡片（或快捷按钮、新手引导选的那件）：填进输入框（[占位] 标蓝，Tab 跳下一个），报一次「用了」 */
const needs = ref('')
async function pickScene(s: HomeScene) {
  const text = sceneText(s)
  // 关联了专家（行业套件导入的卡片）：进这位专家的新对话，提示词照样填进输入框
  if (s.expert_id && state.experts.some((e) => e.id === s.expert_id)) {
    callExpert(s.expert_id, text.prompt)
    needs.value = text.needs
    reportUse(s.id)
    return
  }
  if (draftMode.mode !== 'agent') await setMode('agent')
  composer.value?.fill(text.prompt)
  needs.value = text.needs
  reportUse(s.id)
}
// 附上文件了，「要准备」提示就不用了
watch(
  () => state.pending.length,
  (n) => {
    if (n > 0) needs.value = ''
  },
)

async function startCoding() {
  const ws = selectedWorkspace.value || (await addWorkspace())
  if (ws) await enterIde(ws, { newTask: true })
}

/** 快捷入口卡片的颜色：蓝、绿、紫、橙、青、玫红轮着用（图标块和悬停边框） */
const HUES = ['#1e66fd', '#12a37a', '#7c5cff', '#f08c1a', '#0ea5c6', '#e5486b']
const hueOf = (i: number) => HUES[i % HUES.length]
/** 一排几张：4 的倍数排 4 列，其余（一般是 6 张）排 3 列，两排一样多 */
const quickCols = computed(() => {
  const n = quick.value.length + chips.value.length
  return n % 4 === 0 || n < 3 ? Math.min(4, Math.max(n, 1)) : 3
})

const targetCode: Record<string, string> = { vi: 'vi', zh: 'zh-CN', en: 'en', km: 'km' }

function isActiveChip(key: string) {
  return draftMode.mode === 'translate' && draftMode.translateTo === targetCode[key]
}

function chipLabel(key: string) {
  return imageMode.value && draftMode.mode === 'agent' ? t(`ui.imageEntry.chips.${key}`) : t(`ui.chips.${draftMode.mode}.${key}`)
}
function chipPrompt(key: string) {
  return imageMode.value && draftMode.mode === 'agent'
    ? t('ui.imageEntry.lead') + t(`ui.imageEntry.prompts.${key}`)
    : t(`ui.prompts.${draftMode.mode}.${key}`)
}

async function pick(key: string) {
  if (draftMode.mode === 'translate') {
    await setTranslate('auto', targetCode[key])
    window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
    return
  }
  composer.value?.fill(chipPrompt(key))
}
</script>

<template>
  <div ref="shell" class="home-shell">
  <div class="home-col">
  <button
    v-if="activityFits && !activityOpen && !currentExpert"
    type="button"
    class="activity-open icon-btn"
    :title="t('ui.activity.expand')"
    :aria-label="t('ui.activity.expand')"
    @click="setActivityOpen(true)"
  >
    <PanelRightOpen :size="16" />
  </button>
  <!-- 背景上的流体波浪：几条半透明的白色 / 淡蓝丝带从左下流向右上，带模糊和白色高光（不随内容滚动） -->
  <svg class="home-sky" viewBox="0 0 1000 470" preserveAspectRatio="none" aria-hidden="true">
    <defs>
      <linearGradient id="home-silk" x1="0" y1="1" x2="1" y2="0">
        <stop offset="0" class="silk-a" />
        <stop offset="0.5" class="silk-b" />
        <stop offset="1" class="silk-c" />
      </linearGradient>
      <linearGradient id="home-tint" x1="0" y1="1" x2="1" y2="0">
        <stop offset="0" class="tint-a" />
        <stop offset="0.6" class="tint-b" />
        <stop offset="1" class="tint-c" />
      </linearGradient>
      <linearGradient id="home-gleam" x1="0" y1="0" x2="1" y2="0">
        <stop offset="0" class="silk-a" />
        <stop offset="0.45" class="gleam-b" />
        <stop offset="1" class="silk-c" />
      </linearGradient>
    </defs>
    <path d="M -40 360 C 220 300, 420 330, 620 250 S 900 110, 1040 60 L 1040 150 C 900 200, 760 300, 600 340 S 200 420, -40 450 Z" class="tint" />
    <path d="M -40 330 C 240 260, 440 300, 640 220 S 900 90, 1040 40 L 1040 110 C 880 160, 760 260, 620 300 S 220 380, -40 400 Z" class="silk" />
    <path d="M -40 400 C 260 340, 480 370, 680 300 S 920 190, 1040 160 L 1040 220 C 900 250, 740 340, 640 370 S 260 450, -40 470 Z" class="silk deep" />
    <path d="M -40 318 C 240 250, 440 290, 640 210 S 900 82, 1040 34" class="gleam" />
    <path d="M -40 384 C 260 322, 480 352, 680 284 S 920 176, 1040 146" class="gleam thin" />
  </svg>
  <div class="home-page">
    <!-- 呼叫专家：专家的名片和示例问题 -->
    <section v-if="currentExpert" class="hero expert">
      <button type="button" class="back" @click="openExperts"><ArrowLeft :size="15" /> {{ t('ui.experts.back') }}</button>
      <ExpertAvatar :avatar="currentExpert.avatar" :name="currentExpert.name" :id="currentExpert.id" :size="72" />
      <h1>{{ currentExpert.name }}</h1>
      <p v-if="currentExpert.tagline" class="sub">{{ currentExpert.tagline }}</p>
      <p v-if="currentExpert.readOnly" class="ro"><Eye :size="14" /> {{ t('ui.experts.readOnlyHint') }}</p>
      <details v-if="currentExpert.description" class="card-desc">
        <summary>{{ t('ui.experts.card') }}</summary>
        <p>{{ currentExpert.description }}</p>
      </details>
      <div v-if="currentExpert.examples.length" class="examples">
        <span class="label">{{ t('ui.experts.examples') }}</span>
        <div class="chips">
          <button
            v-for="ex in currentExpert.examples"
            :key="ex"
            type="button"
            @mouseenter="composer?.preview(ex)"
            @mouseleave="composer?.preview(null)"
            @click="composer?.fill(ex)"
          >
            <Lightbulb :size="15" />
            {{ ex }}
          </button>
        </div>
      </div>
      <Composer ref="composer" home />
    </section>

    <section v-else class="hero">
      <!-- 欢迎区（企业版样式）：没有卡片框，直接放在整页的渐变背景上；左边问候，右边插画 -->
      <div class="welcome">
        <div class="welcome-text">
          <h1>{{ daily ? greeting : t('ui.home.title') }}</h1>
          <p class="sub">{{ daily ? t('ui.homeScenes.subtitle') : t('ui.home.subtitle') }}</p>
        </div>
        <HeroArt class="welcome-art" />
      </div>

      <div class="modes" role="radiogroup">
        <button
          v-for="m in modes"
          :key="m.key"
          type="button"
          role="radio"
          :aria-checked="draftMode.mode === m.key && !imageMode"
          :class="{ on: draftMode.mode === m.key && !(imageMode && m.key === 'agent') }"
          @click="pickMode(m.key)"
        >
          <component :is="m.icon" :size="16" />
          {{ t(`mode.${m.key}`) }}
        </button>
        <!-- 生图：办事模式 + 输入框开头「生成图片：」（AI 生图没开时 AI 排好版画成图片，一定能出图） -->
        <button
          type="button"
          role="radio"
          :aria-checked="imageMode && draftMode.mode === 'agent'"
          :class="{ on: imageMode && draftMode.mode === 'agent' }"
          :title="t('ui.imageEntry.hint')"
          @click="startImage"
        >
          <ImagePlus :size="16" />
          {{ t('ui.imageEntry.button') }}
        </button>
        <!-- 编码模式：开发者工具开着时显示，点了在当前工作区开一个任务、直接进 IDE（没选工作区先选文件夹） -->
        <button v-if="state.app?.developerTools" type="button" role="radio" :aria-checked="false" :title="t('ui.home.codeHint')" @click="startCoding">
          <Code2 :size="16" />
          {{ t('ui.home.code') }}
        </button>
      </div>

      <Composer ref="composer" home />
      <template v-if="home.enabled">
        <p v-if="needs && scenesOn" class="needs"><Paperclip :size="13" /> {{ t('ui.homeScenes.needsHint', { what: needs }) }}</p>
        <FileSuggestions v-if="draftMode.mode === 'agent'" @pick="(v) => composer?.fill(v)" />
        <TodayCards />
      </template>
      <WeeklyCard />

      <!-- 快捷入口：IT 标的快捷场景 + 当前模式的常用说法，做成一排卡片（移上去在输入框里预览，点了填进去） -->
      <section class="quick-sec" :aria-label="t('ui.home.quick')">
        <header class="sec-head">
          <h3><Zap :size="17" class="zap" /> {{ t('ui.home.quick') }}</h3>
        </header>
        <div class="quick-grid" :style="{ '--cols': quickCols }">
          <button
            v-for="(q, i) in quick"
            :key="q.id"
            type="button"
            class="qcard"
            :style="{ '--hue': hueOf(i) }"
            @mouseenter="composer?.preview(sceneText(q).prompt)"
            @mouseleave="composer?.preview(null)"
            @click="pickScene(q)"
          >
            <span class="qtile"><SceneIcon :icon="q.icon" :tone="q.tone" :size="22" plain /></span>
            <span class="qtext">
              <strong>{{ sceneText(q).title }}</strong>
              <small>{{ sceneText(q).description || sceneText(q).prompt }}</small>
            </span>
            <ChevronRight :size="16" class="qgo" />
          </button>
          <button
            v-for="(c, i) in chips"
            :key="c.key"
            type="button"
            class="qcard"
            :class="{ on: isActiveChip(c.key) }"
            :style="{ '--hue': hueOf(quick.length + i) }"
            @mouseenter="draftMode.mode !== 'translate' && composer?.preview(chipPrompt(c.key))"
            @mouseleave="composer?.preview(null)"
            @click="pick(c.key)"
          >
            <span class="qtile"><component :is="c.icon" :size="22" /></span>
            <span class="qtext">
              <strong>{{ chipLabel(c.key) }}</strong>
              <small v-if="draftMode.mode !== 'translate'">{{ chipPrompt(c.key) }}</small>
            </span>
            <ChevronRight :size="16" class="qgo" />
          </button>
        </div>
      </section>

      <HomeScenes v-if="scenesOn" @preview="(v) => composer?.preview(v)" @pick="pickScene" />
      <!-- 示例任务：移上去在输入框里预览整段，点了才填进去 -->
      <HomeIdeas
        v-else-if="draftMode.mode !== 'translate'"
        :mode="draftMode.mode === 'chat' ? 'chat' : 'agent'"
        @preview="(v) => composer?.preview(v)"
        @pick="(v) => composer?.fill(v)"
      />
    </section>
    <Onboarding v-if="home.onboarding && !currentExpert" @done="(s) => s && pickScene(s)" />
  </div>
  <HomeStatusBar />
  </div>
  <ActivityPanel v-if="activityFits && activityOpen && !currentExpert" @close="setActivityOpen(false)" />
  </div>
</template>

<style scoped>
.home-shell {
  flex: 1;
  display: flex;
  min-width: 0;
  min-height: 0;
}
.home-col {
  /* 按首页这一栏自己的宽度排版（@container home），不按整个窗口：右侧面板拉宽、侧栏展开时窗口没变，首页却变窄了 */
  container: home / inline-size;
  position: relative;
  flex: 1;
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
}
.activity-open {
  position: absolute;
  top: 10px;
  right: 12px;
  z-index: 2;
  background: var(--cloth);
  border: 1px solid var(--line);
}
.home-page {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  display: flex;
  /* 首页不显示滚动条（滚轮、触控板、键盘照样能滚）：渐变背景上一根灰条很扎眼 */
  scrollbar-width: none;
}
.home-page::-webkit-scrollbar {
  display: none;
}
.hero {
  position: relative;
  width: 100%;
  max-width: 1040px;
  margin: 0 auto auto;
  padding: 4px 28px 28px;
  display: flex;
  flex-direction: column;
  align-items: stretch;
}
.hero.expert {
  max-width: 920px;
  margin: auto;
  padding-top: 40px;
  align-items: center;
}

/* ---------- 欢迎区 ---------- */
.home-sky {
  position: absolute;
  inset: 0 0 auto;
  width: 100%;
  height: 470px;
  pointer-events: none;
}
.home-sky .tint {
  fill: url(#home-tint);
  filter: blur(8px);
}
.home-sky .silk {
  fill: url(#home-silk);
  filter: blur(5px);
}
.home-sky .silk.deep {
  opacity: 0.8;
  filter: blur(10px);
}
.home-sky .silk-a {
  stop-color: var(--cloth);
  stop-opacity: 0.15;
}
.home-sky .silk-b {
  stop-color: var(--cloth);
  stop-opacity: 0.95;
}
.home-sky .silk-c {
  stop-color: var(--cloth);
  stop-opacity: 0.25;
}
.home-sky .gleam-b {
  stop-color: var(--cloth);
  stop-opacity: 0.95;
}
.home-sky .tint-a {
  stop-color: var(--indigo);
  stop-opacity: 0;
}
.home-sky .tint-b {
  stop-color: var(--indigo);
  stop-opacity: 0.24;
}
.home-sky .tint-c {
  stop-color: #9ccdfd;
  stop-opacity: 0.35;
}
.home-sky .gleam {
  fill: none;
  stroke: url(#home-gleam);
  stroke-width: 2;
}
.home-sky .gleam.thin {
  stroke-width: 1.2;
}
.home-page {
  position: relative;
}
.welcome {
  display: flex;
  align-items: center;
  gap: 16px;
  min-height: 210px;
  margin: -6px 0 0;
}
.welcome-text {
  flex: 1;
  min-width: 0;
  padding: 0 0 8px 4px;
}
.welcome-art {
  margin-right: -8px;
}
h1 {
  margin: 0 0 12px;
  font-size: calc(34px * var(--font-scale));
  font-weight: 750;
  letter-spacing: -0.02em;
  line-height: 1.25;
}
.sub {
  margin: 0;
  color: var(--ink-soft);
  font-size: calc(15px * var(--font-scale));
  line-height: 1.6;
}
.expert h1,
.expert .sub {
  text-align: center;
}

/* ---------- 模式：独立胶囊，选中蓝底白字 ---------- */
.modes {
  display: flex;
  max-width: 100%;
  overflow-x: auto;
  scrollbar-width: none;
  gap: 10px;
  margin: 4px 0 14px;
  padding: 2px;
}
.modes button {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  height: 40px;
  padding: 0 18px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  color: var(--ink);
  font-weight: 500;
  /* 窄窗口（对话浮窗 420px）里文字不能被挤成一字一行 */
  white-space: nowrap;
  flex-shrink: 0;
}
.modes button > svg {
  color: var(--indigo);
}
.modes button:hover {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
}
.modes button.on {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
  box-shadow: 0 4px 12px -4px color-mix(in srgb, var(--action) 60%, transparent);
}
.modes button.on > svg {
  color: var(--action-ink);
}

/* ---------- 快捷入口 ---------- */
.quick-sec {
  margin-top: 24px;
}
.sec-head {
  display: flex;
  align-items: center;
  gap: 10px;
  margin: 0 2px 12px;
}
.sec-head h3 {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  margin: 0;
  font-size: calc(16px * var(--font-scale));
  font-weight: 700;
}
.zap {
  color: var(--indigo);
  fill: currentColor;
}
.quick-grid {
  display: grid;
  grid-template-columns: repeat(var(--cols, 4), minmax(0, 1fr));
  gap: 12px;
}
.qcard {
  display: flex;
  align-items: center;
  gap: 12px;
  min-width: 0;
  padding: 14px 12px 14px 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  text-align: left;
  transition:
    transform 180ms cubic-bezier(0.2, 0.8, 0.2, 1),
    box-shadow 180ms,
    border-color 180ms;
}
.qcard:hover,
.qcard:focus-visible,
.qcard.on {
  border-color: color-mix(in srgb, var(--hue) 40%, var(--line));
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--hue) 60%, transparent);
  transform: translateY(-1px);
  outline: none;
}
.qtile {
  display: grid;
  place-items: center;
  flex: none;
  width: 46px;
  height: 46px;
  border-radius: 13px;
  background: linear-gradient(145deg, color-mix(in srgb, var(--hue) 10%, transparent), color-mix(in srgb, var(--hue) 20%, transparent));
  color: var(--hue);
}
:root[data-theme='dark'] .qtile {
  background: color-mix(in srgb, var(--hue) 24%, transparent);
  color: color-mix(in srgb, var(--hue) 50%, #fff);
}
.qtext {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 3px;
  min-width: 0;
}
.qtext strong {
  overflow: hidden;
  font-size: calc(14.5px * var(--font-scale));
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.qtext small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.45;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.qgo {
  flex: none;
  color: var(--ink-faint);
  transition: transform 160ms, color 160ms;
}
.qcard:hover .qgo {
  color: var(--hue);
  transform: translateX(2px);
}

/* 专家页的示例问题仍是一行胶囊 */
.chips {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 8px;
  margin: 18px 0 16px;
}
.chips button {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  height: 34px;
  padding: 0 14px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: color-mix(in srgb, var(--cloth) 80%, transparent);
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.chips button:hover {
  color: var(--indigo);
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  background: var(--cloth);
}
.needs {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  align-self: flex-start;
  margin: 8px 0 0 8px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.hero > :deep(.composer-wrap) {
  width: 100%;
}
.expert h1 {
  margin-top: 12px;
}
.back {
  align-self: flex-start;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 30px;
  margin-bottom: 8px;
  padding: 0 10px;
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.back:hover {
  background: var(--chip);
  color: var(--ink);
}
.ro {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  margin: 10px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.card-desc {
  width: 100%;
  max-width: 620px;
  margin: 14px 0 0;
  padding: 10px 14px;
  border: 1px solid var(--line);
  border-radius: var(--r-md);
  background: var(--cloth);
  font-size: var(--t-sm);
}
.card-desc summary {
  color: var(--ink-soft);
  cursor: pointer;
}
.card-desc p {
  margin: 8px 0 2px;
  color: var(--ink-soft);
  line-height: 1.65;
  white-space: pre-wrap;
}
.examples {
  display: flex;
  flex-direction: column;
  align-items: center;
  margin-top: 16px;
}
.examples .label {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.examples .chips {
  margin: 8px 0 16px;
}
.examples .chips button {
  max-width: 100%;
  height: auto;
  min-height: 36px;
  padding: 7px 14px;
  text-align: left;
}
.expert > :deep(.composer-wrap) {
  width: 100%;
  margin-top: 18px;
}
.examples + :deep(.composer-wrap) {
  margin-top: 0;
}
/* 窗口矮（笔记本缩放后只剩六百来像素高）：插画缩小、间距收紧，输入框尽量露在第一屏 */
@media (max-height: 760px) {
  .hero {
    padding-top: 6px;
  }
  .welcome {
    min-height: 150px;
  }
  .welcome-art {
    transform: scale(0.7);
    margin: -34px -60px -34px -40px;
  }
  h1 {
    margin-bottom: 6px;
    font-size: calc(27px * var(--font-scale));
  }
  .modes {
    margin: 6px 0 10px;
  }
  .quick-sec {
    margin-top: 18px;
  }
}
@container home (max-width: 760px) {
  .quick-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
  .welcome-art {
    transform: scale(0.75);
    margin: -28px -50px -28px -40px;
  }
}
@container home (max-width: 600px) {
  .hero {
    padding: 8px 14px 16px;
  }
  .welcome {
    min-height: 0;
    padding: 12px 0 4px;
  }
  .welcome-art {
    display: none;
  }
  h1 {
    font-size: var(--t-xl);
  }
  .sub {
    font-size: var(--t-sm);
  }
}
@container home (max-width: 440px) {
  .modes button {
    height: 36px;
    padding: 0 12px;
  }
  .quick-grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
