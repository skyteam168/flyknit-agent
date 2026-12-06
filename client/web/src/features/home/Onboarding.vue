<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { CalendarClock, Clock, Factory, FileText, Globe, Image, PenLine, ShoppingCart, Terminal } from '@lucide/vue'
import type { Component } from 'vue'
import SceneIcon from './SceneIcon.vue'
import { CATEGORIES, home, markOnboarded, prefs, recommended, saveAsCommand, sceneText, setWorkType, type WorkType } from './store'
import { openScheduleDraft } from '../../store'
import type { HomeScene } from '../../types'

/**
 * 第一次打开时的新手引导（docs/home-scenes.md），三步、可以跳过：
 * 1. 我主要做哪类工作（本机偏好，只给「为你推荐」排序；部门由 IT 定，不在这里改）；
 * 2. 先挑一件想试的：完成后填进输入框，换成自己的内容再发（不替员工发，也不假装跑了示例）；
 * 3. 以后想更快：存成我的快捷指令 / 打开定时任务新建页（填好每周一 9 点，权限员工自己确认后保存）/ 先不用。
 */
const emit = defineEmits<{ done: [scene: HomeScene | null] }>()
const { t } = useI18n()

const WORK_ICONS: Record<WorkType, Component> = {
  office: FileText,
  write: PenLine,
  design: Image,
  shop: ShoppingCart,
  trade: Globe,
  factory: Factory,
}

const step = ref(0)
const work = ref<WorkType | null>(prefs.workType)
const trial = ref<HomeScene | null>(null)
const save = ref<'command' | 'weekly' | 'none'>('command')
const busy = ref(false)
const box = ref<HTMLElement>()

onMounted(() => void nextTick(() => box.value?.focus()))

/** 第 2 步的候选：选的工作类型里的排前面，凑够 3 个 */
const candidates = computed(() => {
  const mine = recommended.value.filter((s) => s.category === work.value)
  const rest = recommended.value.filter((s) => s.category !== work.value)
  return [...mine, ...rest].slice(0, 3)
})

const canNext = computed(() => (step.value === 0 ? !!work.value : step.value === 1 ? !!trial.value : true))

function pickWork(c: WorkType) {
  work.value = c
  setWorkType(c) // 马上生效：背后的「为你推荐」跟着变
  if (trial.value && !candidates.value.includes(trial.value)) trial.value = null
}

function skip() {
  markOnboarded()
  emit('done', null)
}

async function finish() {
  const s = trial.value
  if (!s) return skip()
  busy.value = true
  try {
    if (save.value === 'command') await saveAsCommand(s)
    markOnboarded()
    if (save.value === 'weekly') {
      const text = sceneText(s)
      openScheduleDraft({ name: text.title, instructions: text.prompt, kind: 'weekly', weekday: 1, hour: 9, minute: 0 })
      emit('done', null)
      return
    }
    emit('done', s)
  } finally {
    busy.value = false
  }
}

function next() {
  if (!canNext.value) return
  if (step.value < 2) step.value++
  else void finish()
}
</script>

<template>
  <div class="scrim onb-scrim" @keydown.esc="skip">
    <div ref="box" class="onb" role="dialog" aria-modal="true" :aria-label="t('ui.homeScenes.onboarding.label')" tabindex="-1">
      <div class="steps" aria-hidden="true"><i v-for="i in 3" :key="i" :class="{ on: i - 1 <= step }" /></div>

      <template v-if="step === 0">
        <h2>{{ t('ui.homeScenes.onboarding.workTitle') }}</h2>
        <p class="lead">{{ t('ui.homeScenes.onboarding.workLead') }}</p>
        <div class="works" role="radiogroup">
          <button
            v-for="c in CATEGORIES"
            :key="c"
            type="button"
            role="radio"
            class="opt"
            :aria-checked="work === c"
            :class="{ on: work === c }"
            @click="pickWork(c)"
          >
            <span class="ico"><component :is="WORK_ICONS[c]" :size="17" /></span>
            <span class="txt">
              <b>{{ t(`ui.homeScenes.work.${c}.name`) }}</b>
              <small>{{ t(`ui.homeScenes.work.${c}.hint`) }}</small>
            </span>
          </button>
        </div>
      </template>

      <template v-else-if="step === 1">
        <h2>{{ t('ui.homeScenes.onboarding.tryTitle') }}</h2>
        <p class="lead">{{ t('ui.homeScenes.onboarding.tryLead') }}</p>
        <div class="list" role="radiogroup">
          <button
            v-for="s in candidates"
            :key="s.id"
            type="button"
            role="radio"
            class="opt"
            :aria-checked="trial?.id === s.id"
            :class="{ on: trial?.id === s.id }"
            @click="trial = s"
          >
            <SceneIcon :icon="s.icon" :tone="s.tone" />
            <span class="txt">
              <b>{{ sceneText(s).title }}</b>
              <small>{{ sceneText(s).description || sceneText(s).prompt }}</small>
            </span>
          </button>
        </div>
      </template>

      <template v-else>
        <h2>{{ t('ui.homeScenes.onboarding.saveTitle') }}</h2>
        <p class="lead">{{ t('ui.homeScenes.onboarding.saveLead', { title: trial ? sceneText(trial).title : '' }) }}</p>
        <div class="list" role="radiogroup">
          <button
            v-for="o in (['command', 'weekly', 'none'] as const)"
            :key="o"
            type="button"
            role="radio"
            class="opt"
            :aria-checked="save === o"
            :class="{ on: save === o }"
            @click="save = o"
          >
            <span class="ico"><component :is="o === 'command' ? Terminal : o === 'weekly' ? CalendarClock : Clock" :size="17" /></span>
            <span class="txt">
              <b>{{ t(`ui.homeScenes.onboarding.save.${o}`) }}</b>
              <small>{{ t(`ui.homeScenes.onboarding.save.${o}Hint`) }}</small>
            </span>
            <span class="radio" aria-hidden="true" />
          </button>
        </div>
      </template>

      <footer>
        <button type="button" class="skip" @click="skip">{{ t('ui.homeScenes.onboarding.skip') }}</button>
        <button v-if="step > 0" type="button" class="ghost" @click="step--">{{ t('ui.homeScenes.onboarding.back') }}</button>
        <button type="button" class="primary" :disabled="!canNext || busy || !home.scenes.length" @click="next">
          {{ step < 2 ? t('ui.homeScenes.onboarding.next') : t('ui.homeScenes.onboarding.finish') }}
        </button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.onb-scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  padding: 16px;
  background: color-mix(in srgb, #000 28%, transparent);
}
.onb {
  width: min(600px, 100%);
  max-height: 100%;
  overflow-y: auto;
  padding: 26px 28px 22px;
  border-radius: 22px;
  background: var(--cloth);
  box-shadow: 0 24px 60px rgb(0 0 0 / 0.25);
  outline: none;
  animation: pop 0.18s ease-out;
}
@keyframes pop {
  from {
    opacity: 0;
    transform: scale(0.97);
  }
}
.steps {
  display: flex;
  gap: 6px;
  margin-bottom: 18px;
}
.steps i {
  flex: 1;
  height: 4px;
  border-radius: 2px;
  background: var(--line);
}
.steps i.on {
  background: var(--indigo);
}
h2 {
  margin: 0;
  font-size: var(--t-xl);
  letter-spacing: -0.02em;
}
.lead {
  margin: 6px 0 18px;
  color: var(--ink-soft);
}
.works {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(160px, 1fr));
  gap: 8px;
}
.list {
  display: grid;
  gap: 8px;
}
.opt {
  display: flex;
  align-items: center;
  gap: 12px;
  min-width: 0;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 12px;
  text-align: left;
}
.opt:hover {
  border-color: var(--line-strong);
}
.opt.on {
  border-color: var(--indigo);
  background: var(--indigo-wash);
}
.opt .ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 34px;
  height: 34px;
  border-radius: 10px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.opt.on .ico {
  background: var(--cloth);
}
.txt {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
.txt b {
  font-size: var(--t-sm);
}
.txt small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.radio {
  flex: none;
  width: 16px;
  height: 16px;
  border: 2px solid var(--line-strong);
  border-radius: 50%;
}
.opt.on .radio {
  border: 5px solid var(--indigo);
}
footer {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-top: 20px;
}
.skip {
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.skip:hover {
  color: var(--ink);
}
.ghost {
  padding: 8px 16px;
  border-radius: 10px;
  background: var(--chip);
}
.primary {
  margin-left: auto;
  padding: 8px 20px;
  border-radius: 10px;
  background: var(--indigo);
  color: #fff;
  font-weight: 600;
}
.primary:disabled {
  cursor: default;
  opacity: 0.45;
}
@media (prefers-reduced-motion: reduce) {
  .onb {
    animation: none;
  }
}
</style>
