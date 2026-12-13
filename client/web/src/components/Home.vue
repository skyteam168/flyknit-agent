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
import { home, prefs, quickScenes, reportUse, sceneText } from '../features/home/store'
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
      <!-- 外层不能叫 mark：KnitMark 的图片自己就叫 mark，会被这里的样式一起套上 -->
      <div class="mascot">
        <KnitMark :size="104" />
      </div>
      <h1>{{ daily ? greeting : t('ui.home.title') }}</h1>
      <p class="sub">{{ daily ? t('ui.homeScenes.subtitle') : t('ui.home.subtitle') }}</p>
      <div class="stitches" aria-hidden="true" />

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
          <span class="dot"><component :is="m.icon" :size="15" /></span>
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
          <span class="dot"><ImagePlus :size="15" /></span>
          {{ t('ui.imageEntry.button') }}
        </button>
        <!-- 编码模式：开发者工具开着时显示，点了在当前工作区开一个任务、直接进 IDE（没选工作区先选文件夹） -->
        <button v-if="state.app?.developerTools" type="button" role="radio" :aria-checked="false" :title="t('ui.home.codeHint')" @click="startCoding">
          <span class="dot"><Code2 :size="15" /></span>
          {{ t('ui.home.code') }}
        </button>
      </div>

      <div class="chips">
        <button
          v-for="q in quick"
          :key="q.id"
          type="button"
          class="quick"
          @mouseenter="composer?.preview(sceneText(q).prompt)"
          @mouseleave="composer?.preview(null)"
          @click="pickScene(q)"
        >
          <SceneIcon :icon="q.icon" :tone="q.tone" :size="15" plain />
          {{ sceneText(q).title }}
        </button>
        <button
          v-for="c in chips"
          :key="c.key"
          type="button"
          :class="{ on: isActiveChip(c.key) }"
          @mouseenter="draftMode.mode !== 'translate' && composer?.preview(chipPrompt(c.key))"
          @mouseleave="composer?.preview(null)"
          @click="pick(c.key)"
        >
          <component :is="c.icon" :size="15" />
          {{ chipLabel(c.key) }}
        </button>
      </div>

      <Composer ref="composer" home />
      <template v-if="home.enabled">
        <p v-if="needs && scenesOn" class="needs"><Paperclip :size="13" /> {{ t('ui.homeScenes.needsHint', { what: needs }) }}</p>
        <FileSuggestions v-if="draftMode.mode === 'agent'" @pick="(v) => composer?.fill(v)" />
        <TodayCards />
      </template>
      <WeeklyCard />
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
  /* 欢迎区的浅蓝光晕（企业版样式）：画在滚动区域顶部，跟着内容一起滚走；颜色取品牌色，暗色主题自动变暗 */
  background:
    radial-gradient(ellipse 70% 340px at 50% 0, color-mix(in srgb, var(--indigo) 13%, transparent), transparent),
    radial-gradient(ellipse 30% 240px at 88% 40px, color-mix(in srgb, var(--indigo) 9%, transparent), transparent),
    radial-gradient(ellipse 26% 220px at 10% 120px, color-mix(in srgb, #7c5cff 6%, transparent), transparent);
  background-repeat: no-repeat;
  background-attachment: local;
}
.hero {
  width: 100%;
  max-width: 920px;
  margin: auto;
  padding: 40px 32px 32px;
  display: flex;
  flex-direction: column;
  align-items: center;
}
.mascot {
  display: grid;
  place-items: center;
  width: 136px;
  height: 136px;
  border-radius: 50%;
  background: radial-gradient(circle at 50% 45%, color-mix(in srgb, var(--cloth) 85%, transparent) 0, transparent 68%);
}
h1 {
  margin: 10px 0 8px;
  font-size: calc(32px * var(--font-scale));
  font-weight: 700;
  letter-spacing: -0.02em;
  line-height: 1.25;
  text-align: center;
}
.sub {
  margin: 0;
  max-width: 560px;
  color: var(--ink-soft);
  text-align: center;
}
.stitches {
  height: 0;
  margin: 14px 0 18px;
}
.modes {
  display: inline-flex;
  max-width: 100%;
  overflow-x: auto;
  scrollbar-width: none;
  /* 企业版样式：一个个独立的胶囊按钮，选中的蓝底白字 */
  gap: 8px;
  padding: 4px;
}
.modes button {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 40px;
  padding: 0 18px 0 8px;
  border-radius: 999px;
  border: 1px solid var(--line);
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  color: var(--ink-soft);
  font-weight: 500;
  /* 窄窗口（对话浮窗 420px）里文字不能被挤成一字一行 */
  white-space: nowrap;
  flex-shrink: 0;
}
.modes button:hover {
  color: var(--ink);
  border-color: var(--line-strong);
}
.dot {
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  border-radius: 50%;
  color: var(--indigo);
}
.modes button.on {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
  box-shadow: 0 4px 12px -4px color-mix(in srgb, var(--action) 60%, transparent);
}
.modes button.on .dot {
  color: var(--action-ink);
}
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
.chips button.quick {
  border-color: transparent;
  background: var(--indigo-wash);
  color: var(--indigo);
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
.chips button.on {
  border-color: transparent;
  background: var(--indigo-wash);
  color: var(--indigo);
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
/* 窗口矮（笔记本缩放后只剩六百来像素高）：吉祥物缩小、间距收紧，输入框尽量露在第一屏 */
@media (max-height: 760px) {
  .hero {
    padding-top: 20px;
  }
  .mascot {
    width: 88px;
    height: 88px;
  }
  .mascot :deep(img) {
    width: 68px;
    height: 68px;
  }
  h1 {
    margin-top: 4px;
    font-size: calc(26px * var(--font-scale));
  }
  .chips {
    margin: 12px 0 12px;
  }
}
@media (max-width: 720px) {
  .hero {
    padding: 24px 14px 16px;
  }
  h1 {
    font-size: var(--t-xl);
  }
  .modes button {
    padding: 0 14px 0 6px;
  }
}
/* 对话浮窗这么窄时去掉图标圆点，五个模式一行放得下 */
@media (max-width: 520px) {
  .modes button {
    gap: 0;
    height: 36px;
    padding: 0 12px;
  }
  .modes .dot {
    display: none;
  }
}
</style>
