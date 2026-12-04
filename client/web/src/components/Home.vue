<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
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
  Presentation,
  ScrollText,
  Wrench,
} from '@lucide/vue'
import KnitMark from './KnitMark.vue'
import Composer from './Composer.vue'
import HomeIdeas from './HomeIdeas.vue'
import ExpertAvatar from './ExpertAvatar.vue'
import { addWorkspace, currentExpert, draftMode, openExperts, selectedWorkspace, setMode, setTranslate, state } from '../store'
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

const chips = computed(() => {
  if (imageMode.value && draftMode.mode === 'agent') return imageChips
  switch (draftMode.mode) {
    case 'agent':
      return [
        { key: 'files', icon: FolderTree },
        { key: 'excel', icon: BarChart3 },
        { key: 'ppt', icon: Presentation },
        { key: 'word', icon: FileText },
        { key: 'install', icon: Download },
        { key: 'open', icon: AppWindow },
      ]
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
      <h1>{{ t('ui.home.title') }}</h1>
      <p class="sub">{{ t('ui.home.subtitle') }}</p>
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
      <!-- 示例任务：移上去在输入框里预览整段，点了才填进去 -->
      <HomeIdeas
        v-if="draftMode.mode !== 'translate'"
        :mode="draftMode.mode === 'chat' ? 'chat' : 'agent'"
        @preview="(v) => composer?.preview(v)"
        @pick="(v) => composer?.fill(v)"
      />
    </section>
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
