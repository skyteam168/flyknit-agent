<script setup lang="ts">
import { computed } from 'vue'
import { current, currentState, state } from '../store'
import PlanPanel from './PlanPanel.vue'
import PreviewPane from './PreviewPane.vue'
import SessionPanel from './SessionPanel.vue'
import ChangesTab from './ChangesTab.vue'
import BrowserTab from './BrowserTab.vue'
import TerminalTab from './TerminalTab.vue'
import DocumentTab from './DocumentTab.vue'
import BackgroundTab from './BackgroundTab.vue'
import FilesTab from './FilesTab.vue'
import OutputsTab from './OutputsTab.vue'
import SideChatPanel from './SideChatPanel.vue'
import TeamPanel from '../features/teams/TeamPanel.vue'
import MeetingPanel from '../features/meeting/MeetingPanel.vue'
import IdeTerminal from '../features/code/IdeTerminal.vue'
import { panels, panelTabDef } from '../panels'

/** 侧面板里的一格：按标签显示对应的内容（分屏时上下两格各用一个） */
defineProps<{ tab: string }>()

/**
 * 终端：员工自己用「+」/ Ctrl+` 打开、开了开发者工具、办事对话有工作区时，用编码模式同一个终端
 * （员工自己能开 shell 敲命令，也能看、停 AI 跑的命令；打开时自动开一个在工作区里的 shell）。
 * AI 跑命令时自动出现的终端标签只看 AI 的命令和输出（和以前一样），不替员工开 shell。
 */
const interactiveTerminal = computed(
  () => panels.pinned.includes('terminal') && !!state.app?.developerTools && current.value?.mode === 'agent' && !!current.value.workspace,
)
const extra = (tab: string) => panelTabDef(tab)
</script>

<template>
  <component :is="extra(tab)!.component" v-if="extra(tab)" class="body" />
  <TeamPanel v-else-if="tab === 'team'" class="body" />
  <MeetingPanel v-else-if="tab === 'meeting'" class="body" />
  <DocumentTab v-else-if="tab === 'document'" class="body" />
  <PlanPanel v-else-if="tab === 'plan' && currentState" :plan="currentState.plan" class="body" />
  <PreviewPane v-else-if="tab === 'preview'" class="body" />
  <ChangesTab v-else-if="tab === 'changes'" class="body" />
  <BrowserTab v-else-if="tab === 'browser'" class="body" />
  <IdeTerminal v-else-if="tab === 'terminal' && interactiveTerminal" class="body panel-terminal" />
  <TerminalTab v-else-if="tab === 'terminal'" class="body" />
  <BackgroundTab v-else-if="tab === 'background'" class="body" />
  <FilesTab v-else-if="tab === 'files'" class="body" />
  <OutputsTab v-else-if="tab === 'outputs'" class="body" />
  <SideChatPanel v-else-if="tab === 'sidechat' && current" docked class="body" />
  <SessionPanel v-else class="body" />
</template>

<style scoped>
.body {
  flex: 1;
  min-height: 0;
}
</style>
