<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { AppWindow } from '@lucide/vue'
import { bridge } from '../../bridge'
import { state, toast } from '../../store'
import { detached } from './store'

const { t } = useI18n()

async function detach() {
  const id = state.currentId
  if (!id) return
  const file = state.rightTab === 'preview' ? state.preview?.file.path ?? null : null
  try {
    if (!(await bridge.openPanelWindow(id, state.rightTab || null, file))) return
  } catch {
    toast(t('ui.panelWindow.failed'))
    return
  }
  detached.conversationId = id
  detached.tab = state.rightTab || null
  detached.file = file
  state.rightMax = false
  state.preview = null
  state.rightClosed = true
}
</script>

<template>
  <button type="button" class="act" :title="t('ui.panelWindow.detach')" :aria-label="t('ui.panelWindow.detach')" @click="detach">
    <AppWindow :size="14" />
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
</style>
