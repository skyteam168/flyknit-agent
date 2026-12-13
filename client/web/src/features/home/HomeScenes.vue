<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ChevronDown, ChevronRight, ChevronUp, Flame, Shuffle } from '@lucide/vue'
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
      <span class="heading"><Flame :size="18" class="flame" /> {{ t('ui.home.hot') }}</span>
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
        <SceneIcon :icon="s.icon" :tone="s.tone" :size="21" class="big" />
        <span class="text">
          <span class="row1">
            <strong>{{ sceneText(s).title }}</strong>
            <span v-if="s.is_new" class="new">{{ t('ui.homeScenes.new') }}</span>
            <span v-if="label(s)" class="kind">{{ label(s) }}</span>
          </span>
          <small>{{ sceneText(s).description || sceneText(s).prompt }}</small>
          <span v-if="sceneText(s).needs || s.department_users > 0" class="foot">
            <span v-if="sceneText(s).needs" class="need">{{ t('ui.homeScenes.needs', { what: sceneText(s).needs }) }}</span>
            <span v-if="s.department_users > 0" class="users">{{ t('ui.homeScenes.users', { n: s.department_users }) }}</span>
          </span>
        </span>
        <span class="go"><ChevronRight :size="15" /></span>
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
  margin-top: 24px;
}
header {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px 14px;
  margin: 0 2px 12px;
}
.heading {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  color: var(--ink);
  font-size: calc(16px * var(--font-scale));
  font-weight: 700;
}
.flame {
  color: #f26a1b;
  fill: color-mix(in srgb, #f26a1b 25%, transparent);
}
.tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.tabs button {
  height: 28px;
  padding: 0 12px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
.tabs button:hover {
  color: var(--indigo);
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
  padding: 4px 10px;
  border-radius: 12px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  white-space: nowrap;
}
.more:hover {
  color: var(--indigo);
}
.grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}
.scene {
  display: flex;
  align-items: center;
  gap: 14px;
  min-width: 0;
  padding: 16px 14px 16px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  background: var(--cloth);
  text-align: left;
  transition:
    border-color 160ms ease,
    transform 160ms ease,
    box-shadow 160ms ease;
}
.scene:hover,
.scene:focus-visible {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--indigo) 55%, transparent);
  transform: translateY(-1px);
  outline: none;
}
/* 图标块放大（企业版样式） */
.scene :deep(.ico.big) {
  width: 46px;
  height: 46px;
  border-radius: 13px;
}
.text {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}
.row1 {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.row1 strong {
  min-width: 0;
  overflow: hidden;
  font-size: calc(14.5px * var(--font-scale));
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.scene:hover .row1 strong {
  color: var(--indigo);
}
.kind {
  flex: none;
  margin-left: auto;
  padding: 2px 10px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: calc(11.5px * var(--font-scale));
  font-weight: 500;
}
.text small {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.45;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.foot {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  color: var(--ink-faint);
  font-size: 11px;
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
  flex: none;
  padding: 0 6px;
  border-radius: 6px;
  background: var(--amber-wash);
  color: var(--amber);
  font-size: 11px;
  font-weight: 600;
}
/* 右边的圆形箭头按钮 */
.go {
  display: grid;
  place-items: center;
  flex: none;
  width: 30px;
  height: 30px;
  border: 1px solid var(--line);
  border-radius: 50%;
  color: var(--ink-soft);
  transition:
    background 160ms,
    color 160ms,
    border-color 160ms;
}
.scene:hover .go {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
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
