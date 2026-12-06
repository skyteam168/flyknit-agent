<script setup lang="ts">
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { X } from '@lucide/vue'
import { state } from '../../store'

/**
 * 首页附上文件后的建议（docs/home-scenes.md）：按最后附上的那个文件的类型给几种常见做法，
 * 点了把对应的话填进输入框（文件已经附着，员工改完自己发）。只看扩展名，不读文件内容。
 */
const emit = defineEmits<{ pick: [text: string] }>()
const { t } = useI18n()

const GROUPS: Record<string, string[]> = {
  sheet: ['xlsx', 'xls', 'xlsm', 'csv'],
  doc: ['docx', 'doc', 'pdf', 'txt', 'md', 'rtf'],
  slides: ['pptx', 'ppt'],
  image: ['png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp'],
  audio: ['mp3', 'wav', 'm4a', 'aac', 'flac'],
}
const ACTIONS: Record<string, string[]> = {
  sheet: ['analyze', 'chart', 'ppt', 'translate', 'weekly'],
  doc: ['summarize', 'rewrite', 'translate', 'ppt', 'todo'],
  slides: ['summarize', 'notes', 'translate'],
  image: ['describe', 'edit', 'poster'],
  audio: ['minutes', 'transcript'],
}

/** 员工关掉过的（按文件路径记，换个文件又会出来） */
const dismissed = ref(new Set<string>())

const file = computed(() => {
  const files = state.pending.filter((a) => !a.pasted && !a.saving)
  return files[files.length - 1] ?? null
})
const group = computed(() => {
  const f = file.value
  if (!f || dismissed.value.has(f.localPath)) return null
  const ext = f.fileName.split('.').pop()?.toLowerCase() ?? ''
  if (f.mime.startsWith('image/')) return 'image'
  return Object.keys(GROUPS).find((g) => GROUPS[g].includes(ext)) ?? null
})

function pick(action: string) {
  const f = file.value
  if (!f || !group.value) return
  emit('pick', t(`ui.homeScenes.files.prompts.${group.value}.${action}`, { name: f.fileName }))
  dismissed.value = new Set(dismissed.value).add(f.localPath)
}
function close() {
  if (file.value) dismissed.value = new Set(dismissed.value).add(file.value.localPath)
}
</script>

<template>
  <div v-if="group && file" class="sugg" role="group" :aria-label="t('ui.homeScenes.files.lead')">
    <em>{{ t(`ui.homeScenes.files.lead`) }}</em>
    <button v-for="a in ACTIONS[group]" :key="a" type="button" @click="pick(a)">{{ t(`ui.homeScenes.files.actions.${group}.${a}`) }}</button>
    <button type="button" class="x" :title="t('ui.homeScenes.files.close')" :aria-label="t('ui.homeScenes.files.close')" @click="close"><X :size="13" /></button>
  </div>
</template>

<style scoped>
.sugg {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  width: 100%;
  margin-top: 10px;
  padding: 0 6px;
}
em {
  margin-right: 2px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  font-style: normal;
}
button {
  padding: 4px 12px;
  border: 1px solid var(--line-strong);
  border-radius: 14px;
  background: var(--cloth);
  font-size: var(--t-xs);
}
button:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
button.x {
  display: grid;
  place-items: center;
  width: 24px;
  height: 24px;
  padding: 0;
  border: 0;
  background: none;
  color: var(--ink-faint);
}
</style>
