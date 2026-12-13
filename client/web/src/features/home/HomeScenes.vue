<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronDown, ChevronUp, Shuffle, Sparkles } from '@lucide/vue'
import SceneIcon from './SceneIcon.vue'
import { home, presentCategories, recommended, sceneText } from './store'
import { state } from '../../store'
import type { HomeScene } from '../../types'

/**
 * 首页「我想…」：IT 配的场景卡片（docs/home-scenes.md）。
 * 分类标签（为你推荐 + 有卡片的分类）、一次 4 张「换一批」、「查看全部」展开当前分类。
 * 卡片：形态（技能 / 专家 / 套件 / 定时）、要准备什么、本部门多少人在用、新上架。
 * 移上去在输入框里预览，点了填进去（和原来的「试试这些」一样）。
 */
const emit = defineEmits<{ preview: [text: string | null]; pick: [scene: HomeScene] }>()
const { t } = useI18n()

const PER_PAGE = 4
const tab = ref<string>('rec')
const page = ref(0)
const expanded = ref(false)
watch(tab, () => {
  page.value = 0
  expanded.value = false
})
// IT 改了卡片、当前分类没了：回到推荐
watch(presentCategories, (cats) => {
  if (tab.value !== 'rec' && !cats.includes(tab.value as never)) tab.value = 'rec'
})

const list = computed(() => (tab.value === 'rec' ? recommended.value : home.scenes.filter((s) => s.category === tab.value)))
const pages = computed(() => Math.max(1, Math.ceil(list.value.length / PER_PAGE)))
const shown = computed(() => {
  if (expanded.value) return list.value
  const start = (page.value % pages.value) * PER_PAGE
  return list.value.slice(start, start + PER_PAGE)
})

function next() {
  emit('preview', null)
  page.value = (page.value + 1) % pages.value
}

const kindLabel = (k: string) => (['skill', 'expert', 'suite', 'schedule'].includes(k) ? t(`ui.homeScenes.kind.${k}`) : '')
/** 关联了专家的卡片：标签直接写专家名字（点了进这位专家的对话） */
const label = (s: HomeScene) => (s.expert_id && state.experts.find((e) => e.id === s.expert_id)?.name) || kindLabel(s.kind)
</script>

<template>
  <section class="scenes" :aria-label="t('ui.homeScenes.heading')">
    <header>
      <span class="heading"><Sparkles :size="14" /> {{ t('ui.homeScenes.heading') }}</span>
      <div class="tabs" role="tablist">
        <button type="button" role="tab" :aria-selected="tab === 'rec'" :class="{ on: tab === 'rec' }" @click="tab = 'rec'">
          {{ t('ui.homeScenes.forYou') }}
        </button>
        <button
          v-for="c in presentCategories"
          :key="c"
          type="button"
          role="tab"
          :aria-selected="tab === c"
          :class="{ on: tab === c }"
          @click="tab = c"
        >
          {{ t(`ui.homeScenes.category.${c}`) }}
        </button>
      </div>
      <button v-if="pages > 1 && !expanded" type="button" class="more" @click="next"><Shuffle :size="13" /> {{ t('ui.ideas.shuffle') }}</button>
    </header>
    <div class="grid">
      <button
        v-for="s in shown"
        :key="s.id"
        type="button"
        class="scene"
        :title="t('ui.ideas.useHint')"
        @mouseenter="emit('preview', sceneText(s).prompt)"
        @mouseleave="emit('preview', null)"
        @focus="emit('preview', sceneText(s).prompt)"
        @blur="emit('preview', null)"
        @click="emit('pick', s)"
      >
        <span v-if="s.is_new" class="new">{{ t('ui.homeScenes.new') }}</span>
        <SceneIcon :icon="s.icon" :tone="s.tone" :size="19" class="big" />
        <span class="text">
          <strong>{{ sceneText(s).title }}</strong>
          <small>{{ sceneText(s).description || sceneText(s).prompt }}</small>
          <span class="foot">
            <span v-if="label(s)" class="kind">{{ label(s) }}</span>
            <span v-if="sceneText(s).needs" class="need">{{ t('ui.homeScenes.needs', { what: sceneText(s).needs }) }}</span>
            <span v-if="s.department_users > 0" class="users">{{ t('ui.homeScenes.users', { n: s.department_users }) }}</span>
          </span>
        </span>
      </button>
    </div>
    <button v-if="list.length > PER_PAGE" type="button" class="all" @click="expanded = !expanded">
      <template v-if="expanded"><ChevronUp :size="14" /> {{ t('ui.homeScenes.collapse') }}</template>
      <template v-else><ChevronDown :size="14" /> {{ t('ui.homeScenes.viewAll', { n: list.length }) }}</template>
    </button>
  </section>
</template>

<style scoped>
.scenes {
  width: 100%;
  margin-top: 22px;
}
header {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 12px;
  margin: 0 4px 10px;
}
.heading {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  color: var(--ink);
  font-size: var(--t-md);
  font-weight: 650;
}
.heading svg {
  color: var(--indigo);
}
.tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.tabs button {
  height: 26px;
  padding: 0 11px;
  border: 1px solid var(--line);
  border-radius: 13px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.tabs button:hover {
  color: var(--ink);
}
.tabs button {
  background: var(--cloth);
}
.tabs button.on {
  border-color: transparent;
  background: var(--action);
  color: var(--action-ink);
}
.more {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  margin-left: auto;
  padding: 3px 10px;
  border-radius: 12px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
}
.more:hover {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}
.scene {
  position: relative;
  display: flex;
  align-items: flex-start;
  gap: 12px;
  min-width: 0;
  padding: 14px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.03);
  background: var(--cloth);
  text-align: left;
  transition:
    border-color 120ms ease,
    transform 120ms ease,
    box-shadow 120ms ease;
}
.scene:hover,
.scene:focus-visible {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  box-shadow: var(--shadow-card);
  transform: translateY(-1px);
  outline: none;
}
.text {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 3px;
  min-width: 0;
}
.text strong {
  padding-right: 28px;
  font-size: calc(14px * var(--font-scale));
  font-weight: 600;
}
.scene:hover .text strong {
  color: var(--indigo);
}
/* 卡片左边的图标块放大一号（企业版样式） */
.scene :deep(.ico.big) {
  width: 42px;
  height: 42px;
  border-radius: 12px;
}
.text small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.45;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.foot {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  margin-top: 3px;
  color: var(--ink-faint);
  font-size: 11px;
}
.kind {
  flex: none;
  padding: 1px 7px;
  border-radius: 6px;
  background: var(--indigo-wash);
  color: var(--indigo);
}
.need {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.users {
  flex: none;
  margin-left: auto;
}
.new {
  position: absolute;
  top: 11px;
  right: 12px;
  padding: 0 6px;
  border-radius: 6px;
  background: var(--amber-wash);
  color: var(--amber);
  font-size: 11px;
  font-weight: 600;
}
.all {
  display: flex;
  align-items: center;
  gap: 4px;
  margin: 12px auto 0;
  padding: 4px 10px;
  border-radius: 12px;
  color: var(--indigo);
  font-size: var(--t-sm);
}
.all:hover {
  background: var(--indigo-wash);
}
@media (max-width: 640px) {
  .grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
@media (prefers-reduced-motion: reduce) {
  .scene {
    transition: none;
  }
}
</style>
