<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Loader2, Sparkles } from '@lucide/vue'
import { current } from '../store'
import { dropHandoff, handoffs } from '../handoff'

// 「带上摘要新建」的新任务：输入框上面显示交接摘要整理到哪了，好了可以先看一眼，不想带就点「不带了」。
// 编码模式里有自己的一份（features/code/ContextHint），这里给普通办事对话用。
const props = defineProps<{ hidden?: boolean }>()
const { t } = useI18n()
const handoff = computed(() => (current.value && !props.hidden ? handoffs[current.value.id] : undefined))
const open = ref(false)
watch(() => current.value?.id, () => (open.value = false))
</script>

<template>
  <div v-if="handoff && current" class="handoff" :class="handoff.status" role="status">
    <div class="row">
      <Loader2 v-if="handoff.status === 'working'" :size="14" class="spin" />
      <Sparkles v-else :size="14" />
      <span class="text">
        {{ t(handoff.status === 'working' ? 'ui.code.ctx.handoffWorking' : 'ui.code.ctx.handoffReady', { title: handoff.fromTitle || t('ui.code.agent.untitled') }) }}
      </span>
      <button v-if="handoff.status === 'ready'" type="button" class="act" :aria-expanded="open" @click="open = !open">
        {{ open ? t('ui.code.ctx.hide') : t('ui.code.ctx.view') }}
      </button>
      <button type="button" class="act" @click="dropHandoff(current.id)">{{ t('ui.code.ctx.drop') }}</button>
    </div>
    <pre v-if="open && handoff.status === 'ready'" class="summary">{{ handoff.summary }}</pre>
  </div>
</template>

<style scoped>
.handoff {
  max-width: var(--column);
  margin: 0 auto 8px;
  padding: 9px 12px;
  border: 1px solid var(--line);
  border-radius: var(--r-lg);
  background: var(--cloth);
  font-size: calc(13px * var(--font-scale));
  color: var(--ink-soft);
}
.handoff.ready {
  border-color: color-mix(in srgb, var(--indigo) 35%, var(--line));
}
.row {
  display: flex;
  gap: 8px;
  align-items: center;
}
.text {
  flex: 1;
  min-width: 0;
}
.act {
  flex: none;
  padding: 3px 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: transparent;
  color: inherit;
  font-size: calc(12px * var(--font-scale));
  cursor: pointer;
}
.act:hover {
  border-color: var(--indigo);
  color: var(--indigo);
}
.summary {
  margin: 8px 0 0;
  max-height: 240px;
  overflow: auto;
  white-space: pre-wrap;
  font-family: var(--font);
  font-size: calc(12.5px * var(--font-scale));
  color: var(--ink);
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@media (prefers-reduced-motion: reduce) {
  .spin {
    animation: none;
  }
}
</style>
