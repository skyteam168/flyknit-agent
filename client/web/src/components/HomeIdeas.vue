<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  CalendarClock,
  ClipboardCheck,
  FileSearch,
  FolderInput,
  GraduationCap,
  Mail,
  NotebookPen,
  PieChart,
  Presentation,
  Receipt,
  ChevronRight,
  Flame,
  Shuffle,
  Sparkles,
  Target,
  TriangleAlert,
} from '@lucide/vue'
import type { Component } from 'vue'

/**
 * 首页「试试这样说」：几张示例任务卡。
 * - 鼠标移上去（或键盘移到上面）：整段任务先灰着显示在输入框里，看清楚再决定；移开就恢复；
 * - 点一下：真的填进输入框，可以改了再发；
 * - 「换一批」：一次显示 4 张，轮着换。
 * 示例只放办公室里常见的事，按当前模式（办事 / 对话）给不同的一组。文案三语，在 i18n 的 ui.ideas 里。
 */
const props = defineProps<{ mode: 'agent' | 'chat' }>()
const emit = defineEmits<{ preview: [text: string | null]; pick: [text: string] }>()
const { t } = useI18n()

interface Idea {
  key: string
  icon: Component
  tone: 'indigo' | 'thread' | 'amber' | 'red'
}

const IDEAS: Record<'agent' | 'chat', Idea[]> = {
  agent: [
    { key: 'attendance', icon: CalendarClock, tone: 'indigo' },
    { key: 'quotes', icon: FileSearch, tone: 'thread' },
    { key: 'downloads', icon: FolderInput, tone: 'amber' },
    { key: 'defects', icon: PieChart, tone: 'red' },
    { key: 'minutes', icon: NotebookPen, tone: 'indigo' },
    { key: 'invoices', icon: Receipt, tone: 'thread' },
    { key: 'sop', icon: Presentation, tone: 'amber' },
    { key: 'inspection', icon: ClipboardCheck, tone: 'red' },
  ],
  chat: [
    { key: 'supplier', icon: Mail, tone: 'indigo' },
    { key: 'oee', icon: Target, tone: 'thread' },
    { key: 'eightd', icon: TriangleAlert, tone: 'red' },
    { key: 'quiz', icon: GraduationCap, tone: 'amber' },
    { key: 'weekly', icon: NotebookPen, tone: 'indigo' },
    { key: 'ontime', icon: Sparkles, tone: 'thread' },
  ],
}

const PER_PAGE = 4
const page = ref(0)
watch(
  () => props.mode,
  () => (page.value = 0),
)
const all = computed(() => IDEAS[props.mode])
const pages = computed(() => Math.ceil(all.value.length / PER_PAGE))
const shown = computed(() => {
  const start = (page.value % pages.value) * PER_PAGE
  return all.value.slice(start, start + PER_PAGE)
})

const title = (i: Idea) => t(`ui.ideas.${props.mode}.${i.key}.title`)
const prompt = (i: Idea) => t(`ui.ideas.${props.mode}.${i.key}.prompt`)

function next() {
  emit('preview', null)
  page.value = (page.value + 1) % pages.value
}
</script>

<template>
  <section class="ideas" :aria-label="t('ui.home.hot')">
    <header>
      <span class="heading"><Flame :size="18" class="flame" /> {{ t('ui.home.hot') }}</span>
      <button v-if="pages > 1" type="button" class="more" @click="next"><Shuffle :size="13" /> {{ t('ui.ideas.shuffle') }}</button>
    </header>
    <div class="grid">
      <button
        v-for="i in shown"
        :key="i.key"
        type="button"
        class="idea"
        :class="i.tone"
        :title="t('ui.ideas.useHint')"
        @mouseenter="emit('preview', prompt(i))"
        @mouseleave="emit('preview', null)"
        @focus="emit('preview', prompt(i))"
        @blur="emit('preview', null)"
        @click="emit('pick', prompt(i))"
      >
        <span class="ico"><component :is="i.icon" :size="21" /></span>
        <span class="text">
          <strong>{{ title(i) }}</strong>
          <small>{{ prompt(i) }}</small>
        </span>
        <span class="go"><ChevronRight :size="15" /></span>
      </button>
    </div>
  </section>
</template>

<style scoped>
.ideas {
  width: 100%;
  margin-top: 24px;
}
header {
  display: flex;
  align-items: center;
  justify-content: space-between;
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
.more {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 4px 10px;
  border-radius: 12px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.more:hover {
  color: var(--indigo);
}
.grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}
.idea {
  display: flex;
  align-items: center;
  gap: 14px;
  min-width: 0;
  padding: 16px 14px 16px 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04);
  text-align: left;
  transition:
    border-color 160ms ease,
    transform 160ms ease,
    box-shadow 160ms ease;
}
.idea:hover,
.idea:focus-visible {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
  box-shadow: 0 10px 24px -14px color-mix(in srgb, var(--indigo) 55%, transparent);
  transform: translateY(-1px);
  outline: none;
}
.ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 46px;
  height: 46px;
  border-radius: 13px;
}
.indigo .ico {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.thread .ico {
  background: var(--thread-wash);
  color: var(--thread);
}
.amber .ico {
  background: var(--amber-wash);
  color: var(--amber);
}
.red .ico {
  background: var(--red-wash);
  color: var(--red);
}
.text {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}
.text strong {
  overflow: hidden;
  font-size: calc(14.5px * var(--font-scale));
  font-weight: 650;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.idea:hover .text strong {
  color: var(--indigo);
}
.text small {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.45;
  text-overflow: ellipsis;
  white-space: nowrap;
}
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
.idea:hover .go {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
}
@media (max-width: 640px) {
  .grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
