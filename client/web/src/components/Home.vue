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
import SceneIcon from '../features/home/SceneIcon.vue'
import { home, prefs, quickScenes, reportUse, sceneText } from '../features/home/store'
import type { HomeScene } from '../types'
import ExpertAvatar from './ExpertAvatar.vue'
import { addWorkspace, callExpert, currentExpert, draftMode, openExperts, selectedWorkspace, setMode, setTranslate, state } from '../store'
// 编码模式（features/code）：首页「编码」直接进 IDE
import { enterIde } from '../features/code/store'
import type { Mode } from '../types'

const { t } = useI18n()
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
      <div class="mark">
        <KnitMark :size="72" />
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
</template>

<style scoped>
.home-page {
  flex: 1;
  overflow-y: auto;
  display: flex;
}
.hero {
  width: 100%;
  max-width: 880px;
  margin: auto;
  padding: 40px 32px 32px;
  display: flex;
  flex-direction: column;
  align-items: center;
}
.mark {
  display: grid;
  place-items: center;
  width: 104px;
  height: 104px;
  border-radius: 30px;
  background: radial-gradient(circle at 50% 40%, var(--indigo-wash), transparent 70%);
}
h1 {
  margin: 14px 0 6px;
  font-size: var(--t-2xl);
  font-weight: 600;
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
  gap: 4px;
  padding: 4px;
  border-radius: 999px;
  background: var(--chip);
}
.modes button {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  height: 42px;
  padding: 0 20px 0 8px;
  border-radius: 999px;
  color: var(--ink-soft);
  font-weight: 500;
  /* 窄窗口（对话浮窗 420px）里文字不能被挤成一字一行 */
  white-space: nowrap;
  flex-shrink: 0;
}
.modes button:hover {
  color: var(--ink);
}
.dot {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 50%;
  background: var(--cloth);
  color: var(--ink);
}
.modes button.on {
  background: var(--seg);
  color: var(--seg-ink);
  box-shadow: var(--seg-shadow);
}
.modes button.on .dot {
  background: var(--indigo-wash);
  color: var(--indigo);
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
  height: 36px;
  padding: 0 14px;
  border-radius: 999px;
  background: var(--chip);
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.chips button:hover {
  color: var(--ink);
  background: color-mix(in srgb, var(--ink) 9%, var(--chip));
}
.chips button.quick {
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
