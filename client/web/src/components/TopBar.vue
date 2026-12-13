<script setup lang="ts">
import EditionBadge from '../features/home/EditionBadge.vue'
import { homeView } from '../features/home/store'
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import CodeModeButton from '../features/code/CodeModeButton.vue'
import { ideActive } from '../features/code/store'
import KnitMark from './KnitMark.vue'
import { useI18n } from 'vue-i18n'
import { Activity, Copy, Languages, Menu, MessageCircleQuestion, MessageSquare, Minus, PanelLeft, PanelRight, Pin, Plus, Puzzle, Square, Wrench, X } from '@lucide/vue'
import { bridge } from '../bridge'
import ConversationFiles from './ConversationFiles.vue'
import { current, fail, newConversation, renameConversation, state, toggleMaximize, toggleSideChat, usedSkills } from '../store'
import { backgroundCount } from '../background'
import { openPanel, panels, togglePanel } from '../panels'
import { displayKeys, isMacHost, keysFor } from '../shortcuts'
import type { Mode } from '../types'

defineProps<{ narrow: boolean; sidebarHidden: boolean }>()
const macLights = isMacHost()
const emit = defineEmits<{ toggleSidebar: []; peekSidebar: [on: boolean] }>()
const { t } = useI18n()

const editing = ref(false)
const text = ref('')
const input = ref<HTMLInputElement>()
const topmost = ref(false)

const modeIcon: Record<Mode, unknown> = { agent: Wrench, chat: MessageSquare, translate: Languages }
const icon = computed(() => (current.value ? modeIcon[current.value.mode] : null))

async function startEdit() {
  if (!current.value) return
  editing.value = true
  text.value = current.value.title || t('sidebar.untitled')
  await nextTick()
  input.value?.select()
}

// 快捷键 F2（conversation.rename）：在标题栏上改名
const onRenameCurrent = () => void startEdit()
onMounted(() => window.addEventListener('flyknit:rename-current', onRenameCurrent))
onBeforeUnmount(() => window.removeEventListener('flyknit:rename-current', onRenameCurrent))

async function commit() {
  if (!editing.value || !current.value) return
  editing.value = false
  await renameConversation(current.value.id, text.value)
}

async function pin() {
  try {
    topmost.value = await bridge.toggleTopmost()
  } catch (e) {
    fail(e)
  }
}

function startNew() {
  newConversation()
  window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
}
/** 打开侧面板的「后台」标签 */
function openBackground() {
  openPanel('background')
}
/** 显示 / 隐藏侧面板（Ctrl+.） */
const panelTitle = computed(() => {
  const keys = displayKeys(keysFor('panel.toggle'))
  const label = t(panels.shown ? 'ui.right.hidePanel' : 'ui.right.showPanel')
  return keys ? `${label} (${keys})` : label
})
</script>

<template>
  <header class="topbar" :class="{ 'mac-lights': macLights && sidebarHidden && !state.fullscreen }" @dblclick.self="toggleMaximize">
    <!-- 编码模式：主侧栏本来就收着，这里放产品标志和名字（像 VS Code、Cursor 左上角），员工知道这是 FlyknitBuddy -->
    <div v-if="ideActive && !narrow" class="brand" :title="t('app.name')">
      <KnitMark :size="22" />
      <strong>{{ t('app.short') }}</strong>
    </div>
    <!-- 侧栏收起时，鼠标移到这个按钮上把侧栏浮出来看一眼（参照 WorkBuddy），点一下才真的展开 -->
    <button v-else type="button" class="icon-btn" :aria-label="t('topbar.menu')" @click="emit('toggleSidebar')"
      @mouseenter="sidebarHidden && !narrow && emit('peekSidebar', true)" @mouseleave="sidebarHidden && !narrow && emit('peekSidebar', false)">
      <component :is="narrow ? Menu : PanelLeft" :size="18" />
    </button>
    <button v-if="sidebarHidden && current" type="button" class="icon-btn" :title="t('sidebar.newChat')" @click="startNew">
      <Plus :size="18" />
    </button>

    <div class="title-wrap">
      <template v-if="current && state.view === 'chat'">
        <span class="mode-chip"><component :is="icon" :size="14" />{{ t(`mode.${current.mode}`) }}</span>
        <input
          v-if="editing"
          ref="input"
          v-model="text"
          class="title-input"
          maxlength="100"
          @keydown.enter.prevent="commit"
          @keydown.esc.prevent="editing = false"
          @blur="commit"
        />
        <h1 v-else :title="t('topbar.rename')" @dblclick="startEdit">{{ current.title || t('sidebar.untitled') }}</h1>
        <span v-for="s in usedSkills" :key="s" class="skill-chip" :title="t('ui.skills.usedHint')">
          <Puzzle :size="12" />{{ s }}
        </span>
      </template>
    </div>

    <ConversationFiles />
    <!-- 编码模式（AI IDE，features/code）：开发者工具开着、办事对话选了工作区时出现 -->
    <CodeModeButton v-if="state.view === 'chat'" />
    <button
      v-if="current && state.view === 'chat' && current.mode !== 'translate'"
      type="button"
      class="icon-btn"
      :class="{ active: state.sideChat.open }"
      :title="t('ui.side.open')"
      :aria-pressed="state.sideChat.open"
      @click="toggleSideChat()"
    >
      <MessageCircleQuestion :size="16" />
    </button>
    <!-- 后台有事在进行（别的对话里的任务、后台命令…）：点开右侧「后台」 -->
    <button
      v-if="current && state.view === 'chat' && backgroundCount > 0"
      type="button"
      class="icon-btn bg-btn"
      :title="t('ui.background.topbar', { n: backgroundCount })"
      @click="openBackground"
    >
      <Activity :size="16" />
      <span class="bg-num">{{ backgroundCount }}</span>
    </button>
    <button
      v-if="current && state.view === 'chat'"
      type="button"
      class="icon-btn"
      :class="{ active: panels.shown }"
      :title="panelTitle"
      :aria-pressed="panels.shown"
      @click="togglePanel(panels.shown)"
    >
      <PanelRight :size="16" />
    </button>

    <!-- 首页：版本标识（企业版 / 以后的个人版） -->
    <EditionBadge v-if="homeView.shown" />
    <div class="window">
      <button type="button" class="icon-btn" :class="{ active: topmost }" :title="t('topbar.pinWindow')" @click="pin"><Pin :size="16" /></button>
      <!-- Mac 版用系统的红绿灯，这三个按钮不要（只留置顶） -->
      <template v-if="!macLights">
      <button type="button" class="icon-btn" :title="t('topbar.minimize')" @click="bridge.minimizeWindow().catch(fail)"><Minus :size="17" /></button>
      <button
        type="button"
        class="icon-btn"
        :title="state.maximized ? t('topbar.restore') : t('topbar.maximize')"
        @click="toggleMaximize"
      >
        <component :is="state.maximized ? Copy : Square" :size="state.maximized ? 14 : 13" :class="{ flip: state.maximized }" />
      </button>
      <button type="button" class="icon-btn" :title="t('topbar.close')" @click="bridge.hideWindow().catch(fail)"><X :size="17" /></button>
      </template>
    </div>
  </header>
</template>

<style scoped>
.bg-btn {
  position: relative;
  color: var(--indigo);
}
.bg-num {
  position: absolute;
  top: 1px;
  right: 0;
  min-width: 14px;
  padding: 0 3px;
  border-radius: 999px;
  background: var(--indigo);
  color: #fff;
  font-size: 9px;
  line-height: 14px;
  text-align: center;
}
.flip {
  transform: scaleX(-1);
}
.skill-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  height: 22px;
  padding: 0 9px;
  border-radius: 11px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: var(--t-xs);
  font-weight: 500;
  white-space: nowrap;
}
.brand {
  display: flex;
  flex: none;
  align-items: center;
  gap: 7px;
  padding: 0 8px 0 4px;
  color: var(--ink);
  font-size: calc(13.5px * var(--font-scale));
  letter-spacing: 0.01em;
  user-select: none;
}
.topbar {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 52px;
  padding: 0 10px;
  /* 标题栏下面一条横线：右侧面板、侧栏的竖线都接到这条线上，框架是闭合的（以前右侧面板的竖线在顶上像断了一截） */
  border-bottom: 1px solid var(--line);
  background: var(--loom);
  app-region: drag;
  -webkit-app-region: drag;
  --app-region: drag;
}
.topbar.mac-lights {
  /* Mac 版侧栏收起时，窗口的红绿灯（标题栏透明）落在顶栏左边：给它们让出位置 */
  padding-left: 80px;
}
.topbar button,
.title-input,
h1 {
  app-region: no-drag;
  -webkit-app-region: no-drag;
  --app-region: no-drag;
}
.title-wrap {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 10px;
  padding-left: 6px;
}
.mode-chip {
  flex: none;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 24px;
  padding: 0 9px;
  border-radius: 12px;
  background: var(--chip);
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 500;
}
h1 {
  min-width: 0;
  margin: 0;
  font-size: var(--t-md);
  font-weight: 600;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  cursor: text;
}
.title-input {
  width: min(360px, 100%);
  height: 30px;
  padding: 0 8px;
  border: 1px solid var(--indigo);
  border-radius: var(--r-sm);
  background: var(--cloth);
  font-weight: 600;
  outline: 0;
}
.window {
  display: flex;
  align-items: center;
  gap: 2px;
}
</style>
