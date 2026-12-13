<script setup lang="ts">
/**
 * 版本标识（企业版 / 以后的个人版）：首页时显示在标题栏右边、窗口按钮前面。
 * 宿主没给 edition 就是企业版——现在的客户端都连公司服务器、由 IT 统一管理。
 */
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { Crown } from '@lucide/vue'
import { state } from '../../store'

const { t } = useI18n()
const edition = computed(() => (state.app?.edition === 'personal' ? 'personal' : 'enterprise'))
</script>

<template>
  <span class="edition" :class="edition" :title="t(`ui.edition.${edition}Hint`)">
    <Crown :size="15" class="crown" />
    {{ t(`ui.edition.${edition}`) }}
  </span>
</template>

<style scoped>
/* 半透明白底胶囊 + 金色皇冠，浮在首页渐变背景上 */
.edition {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  flex: none;
  height: 32px;
  margin-right: 6px;
  padding: 0 12px 0 10px;
  border: 1px solid color-mix(in srgb, var(--cloth) 60%, var(--line));
  border-radius: 10px;
  background: color-mix(in srgb, var(--cloth) 72%, transparent);
  backdrop-filter: blur(8px);
  box-shadow: 0 2px 8px -4px rgba(31, 45, 61, 0.18);
  color: var(--ink);
  font-size: var(--t-sm);
  font-weight: 600;
  white-space: nowrap;
  user-select: none;
  app-region: no-drag;
  -webkit-app-region: no-drag;
  --app-region: no-drag;
}
.crown {
  color: #f0a020;
  fill: color-mix(in srgb, #f6b73c 70%, transparent);
}
.personal .crown {
  color: var(--indigo);
  fill: color-mix(in srgb, var(--indigo) 25%, transparent);
}
@media (max-width: 720px) {
  .edition {
    display: none;
  }
}
</style>
