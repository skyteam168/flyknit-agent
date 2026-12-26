<script setup lang="ts">
/**
 * 拆出去的面板窗口（task.md B5）：只显示一个对话的右侧面板（预览、改动、终端、文件…），铺满整个窗口。
 * 和主窗口共用同一个宿主：事件两边都收到，所以 AI 改了文件、命令跑完，这里跟着变。
 * 这里只做最少的初始化，不碰主窗口的东西（不报「当前对话」、不改窗口底色、不弹引导）。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import RightPanel from './components/RightPanel.vue'
import BrandLoader from './components/BrandLoader.vue'
import { bridge } from './bridge'
import { onHostEvent } from './hostEvents'
import { applyLanguage } from './i18n'
import { applyFontScale, applyTheme, asOutputFile, current, loadMcp, openConversation, openPreview, refreshList, state } from './store'
import { openPanel } from './panels'
import { panelWindow, panelWindowFile, panelWindowTab } from './windowMode'

const { t } = useI18n()
const ready = ref(false)
const error = ref('')

onMounted(async () => {
  try {
    bridge.on(onHostEvent)
    const app = await bridge.init()
    state.app = app
    applyLanguage(app.uiLanguage)
    applyTheme(app.theme)
    applyFontScale(app.fontScale ?? 1)
    state.shortcuts = app.shortcuts ?? []
    await refreshList()
    void loadMcp(false, true)
    if (!panelWindow || !state.conversations.some((c) => c.id === panelWindow)) {
      error.value = t('ui.panelWindow.missing')
      return
    }
    await openConversation(panelWindow)
    state.rightMax = true
    if (panelWindowFile) {
      const name = panelWindowFile.split(/[\\/]/).pop() ?? panelWindowFile
      void openPreview(asOutputFile({ path: panelWindowFile, name, exists: true }))
    } else if (panelWindowTab) {
      openPanel(panelWindowTab)
    }
    ready.value = true
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e)
  }
})

// 窗口标题跟着对话名走（宿主把页面标题设成窗口标题）
const title = computed(() => current.value?.title || t('sidebar.untitled'))
watch(title, (v) => (document.title = `${v} · ${t('ui.right.title')}`), { immediate: true })
// 面板里的东西都关掉了，也不要变成一片空白：回到「活动」
watch(
  () => state.rightClosed,
  (closed) => {
    if (!closed || !ready.value) return
    state.rightClosed = false
    openPanel('session')
  },
)
// 面板窗口一直铺满
watch(() => state.rightMax, (v) => !v && (state.rightMax = true))
</script>

<template>
  <div class="panel-window">
    <div v-if="error" class="state">{{ error }}</div>
    <div v-else-if="!ready" class="state"><BrandLoader /></div>
    <RightPanel v-else-if="current" />
    <div v-if="state.toast" class="toast" role="status">{{ state.toast }}</div>
  </div>
</template>

<style scoped>
.panel-window {
  position: relative;
  display: flex;
  height: 100vh;
  background: var(--loom);
  color: var(--ink);
}
.panel-window > :deep(.right) {
  flex: 1;
  width: auto !important;
  border-left: 0;
}
.state {
  display: grid;
  flex: 1;
  place-items: center;
  color: var(--ink-faint);
}
.toast {
  position: absolute;
  left: 50%;
  bottom: 24px;
  z-index: 80;
  transform: translateX(-50%);
  max-width: min(520px, calc(100% - 32px));
  padding: 10px 16px;
  border-radius: var(--r-md);
  background: var(--ink);
  color: var(--loom);
  font-size: var(--t-sm);
  box-shadow: var(--shadow-pop);
}
</style>
