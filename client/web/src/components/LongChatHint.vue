<script setup lang="ts">
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Lightbulb, Plus, Sparkles, X } from '@lucide/vue'
import { current, currentState, newConversation, state } from '../store'
import { newTaskWithSummary } from '../handoff'

// 对话太长时在输入框上方提醒一句「不相干的事换个新对话」：AI 每走一步都把整段对话重发一遍，
// 老对话里做一件小事也很费。只提醒不拦，点掉以后这个对话本次打开期间不再提醒。
// 接着做同一件事时点「带上摘要新建」：新任务开头带上这个对话的交接摘要，不用从头再说一遍。
const { t } = useI18n()
const dismissed = ref(new Set<string>())

const show = computed(() => {
  const conv = current.value
  if (!conv || conv.mode !== 'agent' || currentState.value?.busy || dismissed.value.has(conv.id)) return false
  return state.contextUsage[conv.id]?.suggestNewTask === true
})

function dismiss() {
  if (current.value) dismissed.value = new Set([...dismissed.value, current.value.id])
}
</script>

<template>
  <div v-if="show" class="long-chat" role="status">
    <Lightbulb :size="15" />
    <span class="text">{{ t('ui.session.longChatHint') }}</span>
    <button type="button" class="go primary" :title="t('ui.session.longChatCarryHint')" @click="newTaskWithSummary(current!.id)"><Sparkles :size="13" /> {{ t('ui.session.longChatCarry') }}</button>
    <button type="button" class="go" @click="newConversation('agent')"><Plus :size="13" /> {{ t('ui.session.longChatNew') }}</button>
    <button type="button" class="close" :aria-label="t('ui.session.longChatDismiss')" @click="dismiss()">
      <X :size="14" />
    </button>
  </div>
</template>

<style scoped>
.long-chat {
  display: flex;
  gap: 10px;
  align-items: center;
  max-width: var(--column);
  margin: 0 auto 8px;
  padding: 9px 12px;
  border: 1px solid var(--line);
  border-radius: var(--r-lg);
  background: var(--cloth-soft, var(--cloth));
  font-size: calc(13px * var(--font-scale));
  color: var(--ink-soft);
}
.text {
  flex: 1;
  min-width: 0;
}
.go {
  flex: none;
  display: inline-flex;
  gap: 4px;
  align-items: center;
  padding: 4px 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--cloth);
  color: inherit;
  font-size: calc(12px * var(--font-scale));
  cursor: pointer;
}
.go.primary {
  border-color: color-mix(in srgb, var(--indigo) 45%, var(--line));
  color: var(--indigo);
}
.go:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
.close {
  flex: none;
  display: grid;
  place-items: center;
  width: 24px;
  height: 24px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: inherit;
  cursor: pointer;
}
.close:hover {
  background: var(--cloth);
}
</style>
