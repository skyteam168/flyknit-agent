<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { LocateFixed, LocateOff } from '@lucide/vue'
import { follow, setFollow } from './store'

const { t } = useI18n()
</script>

<template>
  <!-- 跟随 AI：AI 改到哪个文件、跑起命令，面板跟过去 -->
  <button
    type="button"
    class="act follow"
    :class="{ on: follow.on }"
    :aria-pressed="follow.on"
    :title="t(follow.on ? 'ui.follow.on' : 'ui.follow.off')"
    :aria-label="t('ui.follow.label')"
    @click="setFollow(!follow.on)"
  >
    <component :is="follow.on ? LocateFixed : LocateOff" :size="14" />
  </button>
</template>

<style scoped>
.act {
  display: grid;
  flex: none;
  place-items: center;
  width: 24px;
  height: 24px;
  margin-bottom: 4px;
  border-radius: 6px;
  color: var(--ink-faint);
}
.act:hover {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.act.on {
  color: var(--thread);
}
</style>
