<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { Sparkles } from '@lucide/vue'
import { ask, askAboutSelection } from './store'

const { t } = useI18n()
// 不贴着窗口边：右下角放不下就往里收
const style = computed(() => ({
  left: Math.max(8, Math.min(ask.x - 40, window.innerWidth - 110)) + 'px',
  top: Math.max(8, Math.min(ask.y + 6, window.innerHeight - 44)) + 'px',
}))
</script>

<template>
  <Teleport to="body">
    <button
      v-if="ask.text"
      type="button"
      class="ask-ai-bubble"
      :style="style"
      :title="t('ui.askai.hint')"
      @mousedown.prevent
      @pointerup.stop
      @click="askAboutSelection"
    >
      <Sparkles :size="13" /> {{ t('ui.askai.button') }}
    </button>
  </Teleport>
</template>

<style scoped>
.ask-ai-bubble {
  position: fixed;
  z-index: 60;
  display: inline-flex;
  gap: 5px;
  align-items: center;
  padding: 5px 11px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--cloth);
  box-shadow: 0 6px 20px rgb(0 0 0 / 16%);
  color: var(--thread);
  font-size: calc(12.5px * var(--font-scale));
  font-weight: 600;
  cursor: pointer;
  animation: ask-in 0.12s ease-out;
}
.ask-ai-bubble:hover {
  background: var(--thread-wash);
}
@keyframes ask-in {
  from {
    opacity: 0;
    transform: translateY(-3px);
  }
}
@media (prefers-reduced-motion: reduce) {
  .ask-ai-bubble {
    animation: none;
  }
}
</style>
