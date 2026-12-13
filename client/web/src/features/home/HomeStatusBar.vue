<script setup lang="ts">
/**
 * 首页底部状态条（企业版样式）：只放这台电脑上真实知道的事——连没连上服务器、当前工作区、
 * 后台在跑几个任务、今天额度用了多少、版本号。没有数据来源的（CPU、内存、「企业数据已接入」这类）不放。
 */
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { Activity, FolderOpen, Gauge } from '@lucide/vue'
import { draftMode, openTasks, selectedWorkspace, state, usagePercent } from '../../store'

const { t } = useI18n()

const connected = computed(() => !!state.app?.connected)
const workspaceName = computed(() => {
  const ws = selectedWorkspace.value
  if (!ws || draftMode.mode !== 'agent') return ''
  return ws.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || ws
})
const runningCount = computed(() => state.runs.running.length)
const limited = computed(() => !!state.usage && state.usage.dailyLimit > 0)
</script>

<template>
  <footer class="status-bar">
    <span class="item" :title="connected ? '' : state.app?.serverMessage || ''">
      <i class="dot" :class="{ off: !connected }" />
      {{ connected ? t('ui.activity.online') : t('ui.activity.offline') }}
    </span>
    <span v-if="workspaceName" class="item" :title="selectedWorkspace">
      <FolderOpen :size="13" /> {{ t('ui.activity.workspace', { name: workspaceName }) }}
    </span>
    <button v-if="runningCount" type="button" class="item link" @click="openTasks()">
      <Activity :size="13" /> {{ t('ui.activity.runningCount', { n: runningCount }) }}
    </button>
    <button v-if="limited" type="button" class="item link" :class="{ warn: usagePercent >= 90 }" @click="state.usageOpen = true">
      <Gauge :size="13" /> {{ t('ui.activity.quota', { n: usagePercent }) }}
    </button>
    <span class="spacer" />
    <span v-if="state.app?.version" class="item faint">v{{ state.app.version }}</span>
  </footer>
</template>

<style scoped>
.status-bar {
  display: flex;
  align-items: center;
  gap: 4px;
  flex: none;
  /* 浮在页面底部的白色圆角条（企业版样式），宽度和中间内容一致 */
  width: min(984px, calc(100% - 32px));
  height: 40px;
  margin: 0 auto 12px;
  padding: 0 12px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
  box-shadow: 0 1px 2px rgba(31, 45, 61, 0.04), 0 8px 24px -16px rgba(31, 45, 61, 0.2);
  color: var(--ink-soft);
  font-size: var(--t-xs);
  overflow: hidden;
  white-space: nowrap;
}
.item {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 24px;
  padding: 0 8px;
  border-radius: 6px;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
}
.item + .item:not(.faint)::before {
  content: '';
  width: 1px;
  height: 12px;
  margin: 0 8px 0 -8px;
  background: var(--line-strong);
}
.link:hover {
  background: var(--cloth-sunk);
  color: var(--indigo);
}
.warn {
  color: var(--red);
}
.faint {
  color: var(--ink-faint);
}
.dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--thread);
}
.dot.off {
  background: var(--red);
}
.spacer {
  flex: 1;
}
</style>
