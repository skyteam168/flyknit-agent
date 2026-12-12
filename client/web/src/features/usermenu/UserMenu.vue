<script setup lang="ts">
/**
 * 左下角用户卡片弹出的小菜单：只放最常用的几项（设置、连接手机、外观、语言、帮助、反馈、版本、退出），
 * 完整的设置还是点「设置」再打开大窗口。外观、语言就地切换，不弹二级窗口——侧栏窄，向右飞出的子菜单容易被挡住。
 */
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  BookOpen,
  Check,
  ChevronDown,
  CircleArrowUp,
  Languages,
  Loader,
  LogOut,
  MessageSquareHeart,
  Palette,
  Monitor,
  Moon,
  Settings,
  Smartphone,
  Sun,
} from '@lucide/vue'
import { bridge } from '../../bridge'
import { uiLanguages } from '../../i18n'
import { errorText, fail, setLanguage, setTheme, state, toast } from '../../store'
import { displayKeys, keysFor } from '../../shortcuts'
import type { Theme } from '../../types'
import ConfirmDialog from '../../components/ConfirmDialog.vue'
import FeedbackDialog from '../../components/FeedbackDialog.vue'

const emit = defineEmits<{ close: [] }>()
const { t } = useI18n()

const root = ref<HTMLElement | null>(null)
const langOpen = ref(false)
const feedbackOpen = ref(false)
const logoutAsk = ref(false)
const loggingOut = ref(false)
const checking = ref(false)

const themes: { id: Theme; icon: typeof Sun }[] = [
  { id: 'system', icon: Monitor },
  { id: 'light', icon: Sun },
  { id: 'dark', icon: Moon },
]
const settingsKeys = displayKeys(keysFor('settings.open'))
const currentLang = computed(() => uiLanguages.find((l) => l.code === state.app?.uiLanguage)?.label ?? '')
const initial = computed(() => (state.app?.owner || state.app?.userName || '?').slice(0, 1).toUpperCase())
const anyBusy = computed(() => Object.values(state.byId).some((c) => c.busy))

function openSettings(page = '') {
  state.settingsPage = page
  state.settingsOpen = true
  emit('close')
}

function openHelp() {
  // 帮助中心挂在服务端 /help；主窗口拦下外部链接交给系统浏览器
  const base = (state.app?.serverUrl ?? '').replace(/\/+$/, '')
  if (base) window.open(`${base}/help/`, '_blank')
  emit('close')
}

async function checkUpdate() {
  if (checking.value) return
  checking.value = true
  try {
    const r = await bridge.checkUpdate()
    if (r.outcome === 'failed') {
      toast(r.message === 'timeout' ? t('settings.updateResult.timeout') : t('settings.updateResult.failed', { msg: r.message }))
    } else {
      toast(t(`settings.updateResult.${r.outcome}`, { v: r.outcome === 'upToDate' || r.outcome === 'manual' ? r.current : r.version }))
    }
  } catch (e) {
    toast(t('settings.updateResult.failed', { msg: errorText(e) }))
  } finally {
    checking.value = false
  }
}

async function logout() {
  logoutAsk.value = false
  loggingOut.value = true
  try {
    await bridge.logout()
  } catch (e) {
    loggingOut.value = false
    fail(e)
  }
}

// 点菜单外面、按 Esc 收起；反馈和退出确认开着时不收（它们是菜单打开的）
function onDown(e: MouseEvent) {
  if (feedbackOpen.value || logoutAsk.value) return
  const target = e.target as HTMLElement
  if (root.value?.contains(target) || target.closest('.user-wrap')) return
  emit('close')
}
function onKey(e: KeyboardEvent) {
  if (e.key !== 'Escape' || feedbackOpen.value || logoutAsk.value) return
  e.stopPropagation()
  emit('close')
}
onMounted(() => {
  document.addEventListener('mousedown', onDown, true)
  window.addEventListener('keydown', onKey, true)
  root.value?.querySelector<HTMLElement>('[role=menuitem]')?.focus({ preventScroll: true })
})
onBeforeUnmount(() => {
  document.removeEventListener('mousedown', onDown, true)
  window.removeEventListener('keydown', onKey, true)
})

/** 上下方向键在菜单项之间移动 */
function onArrow(e: KeyboardEvent) {
  if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return
  e.preventDefault()
  const items = [...(root.value?.querySelectorAll<HTMLElement>('[role=menuitem],[role=menuitemradio]') ?? [])]
  const i = items.indexOf(document.activeElement as HTMLElement)
  items[(i + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length]?.focus()
}
</script>

<template>
  <div ref="root" class="user-menu" role="menu" :aria-label="t('ui.userMenu.title')" @keydown="onArrow">
    <div class="who">
      <span class="avatar">{{ initial }}</span>
      <span class="names">
        <strong>{{ state.app?.owner || state.app?.userName }}</strong>
        <small>{{ [state.app?.department, state.app?.machineName].filter(Boolean).join(' · ') }}</small>
      </span>
    </div>

    <div class="group">
      <button type="button" role="menuitem" class="item" style="--d: 0" @click="openSettings()">
        <Settings :size="16" /><span>{{ t('ui.userMenu.settings') }}</span>
        <kbd v-if="settingsKeys">{{ settingsKeys }}</kbd>
      </button>
      <button type="button" role="menuitem" class="item" style="--d: 1" @click="openSettings('mobile')">
        <Smartphone :size="16" /><span>{{ t('ui.userMenu.mobile') }}</span>
      </button>
    </div>

    <div class="group">
      <div class="theme-row" style="--d: 2">
        <Palette :size="16" />
        <span class="row-label">{{ t('ui.userMenu.theme') }}</span>
        <div class="theme-seg" role="radiogroup" :aria-label="t('ui.userMenu.theme')">
          <button
            v-for="th in themes"
            :key="th.id"
            type="button"
            role="menuitemradio"
            :aria-checked="state.app?.theme === th.id"
            :class="{ on: state.app?.theme === th.id }"
            :title="t(`settings.themes.${th.id}`)"
            @click="setTheme(th.id)"
          >
            <component :is="th.icon" :size="14" />
          </button>
        </div>
      </div>
      <button type="button" role="menuitem" class="item" style="--d: 3" :aria-expanded="langOpen" @click="langOpen = !langOpen">
        <Languages :size="16" /><span>{{ t('ui.userMenu.language') }}</span>
        <small class="value">{{ currentLang }}</small>
        <ChevronDown :size="14" class="chev" :class="{ up: langOpen }" />
      </button>
      <div class="langs" :class="{ open: langOpen }">
        <div>
          <button
            v-for="l in uiLanguages"
            :key="l.code"
            type="button"
            role="menuitemradio"
            :aria-checked="state.app?.uiLanguage === l.code"
            class="lang"
            :tabindex="langOpen ? 0 : -1"
            @click="setLanguage(l.code)"
          >
            <span>{{ l.label }}</span>
            <Check v-if="state.app?.uiLanguage === l.code" :size="14" />
          </button>
        </div>
      </div>
    </div>

    <div class="group">
      <button v-if="state.app?.serverUrl" type="button" role="menuitem" class="item" style="--d: 4" @click="openHelp">
        <BookOpen :size="16" /><span>{{ t('ui.userMenu.help') }}</span>
      </button>
      <button type="button" role="menuitem" class="item" style="--d: 5" @click="feedbackOpen = true">
        <MessageSquareHeart :size="16" /><span>{{ t('ui.userMenu.feedback') }}</span>
      </button>
    </div>

    <div class="group">
      <button type="button" role="menuitem" class="item" style="--d: 6" :disabled="checking" @click="checkUpdate">
        <Loader v-if="checking" :size="16" class="spin" />
        <CircleArrowUp v-else :size="16" />
        <span>{{ checking ? t('settings.checkingUpdate') : t('settings.checkUpdate') }}</span>
        <small class="value">v{{ state.app?.version }}</small>
      </button>
      <button type="button" role="menuitem" class="item danger" style="--d: 7" :disabled="loggingOut" @click="logoutAsk = true">
        <Loader v-if="loggingOut" :size="16" class="spin" />
        <LogOut v-else :size="16" />
        <span>{{ t('settings.logout') }}</span>
      </button>
    </div>

    <Teleport to="body">
      <FeedbackDialog v-if="feedbackOpen" @close="((feedbackOpen = false), emit('close'))" />
      <ConfirmDialog
        v-if="logoutAsk"
        :title="t('settings.logoutTitle')"
        :body="anyBusy ? t('settings.logoutBusy') : t('settings.logoutBody')"
        :ok="t('settings.logout')"
        danger
        @ok="logout"
        @cancel="logoutAsk = false"
      />
    </Teleport>
  </div>
</template>

<style scoped>
.user-menu {
  position: absolute;
  left: 0;
  right: 0;
  bottom: calc(100% + 8px);
  z-index: 30;
  min-width: 240px;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  transform-origin: bottom left;
  animation: menu-in 220ms cubic-bezier(0.2, 0.9, 0.3, 1.1) both;
}
.who {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 4px;
  padding: 10px 10px 12px;
  border-radius: 12px;
  background: linear-gradient(135deg, var(--indigo-wash), color-mix(in srgb, var(--thread) 10%, transparent));
}
.avatar {
  flex: none;
  display: grid;
  place-items: center;
  width: 36px;
  height: 36px;
  border-radius: 12px;
  background: linear-gradient(135deg, var(--indigo), color-mix(in srgb, var(--indigo) 50%, var(--thread)));
  color: #fff;
  font-weight: 650;
}
.names {
  min-width: 0;
  display: flex;
  flex-direction: column;
  line-height: 1.35;
}
.names strong {
  font-size: var(--t-sm);
  font-weight: 600;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.names small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.group {
  padding: 4px 0;
  border-top: 1px solid var(--line);
}
.who + .group {
  border-top: 0;
}
.item,
.theme-row {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  height: 36px;
  padding: 0 10px;
  border-radius: 9px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
  text-align: left;
  animation: item-in 260ms cubic-bezier(0.2, 0.8, 0.2, 1) both;
  animation-delay: calc(40ms + var(--d, 0) * 22ms);
}
.item > span {
  flex: 1;
  min-width: 0;
}
.item:hover,
.item:focus-visible {
  background: var(--chip);
  color: var(--ink);
  outline: none;
}
.item svg:first-child {
  flex: none;
  transition: transform 220ms cubic-bezier(0.3, 1.4, 0.5, 1);
}
.item:hover svg:first-child {
  transform: scale(1.12);
}
kbd {
  font-family: var(--font-code);
  font-size: calc(11px * var(--font-scale));
  color: var(--ink-faint);
}
.value {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.chev {
  flex: none;
  color: var(--ink-faint);
  transition: transform 200ms;
}
.chev.up {
  transform: rotate(180deg);
}
.row-label {
  flex: 1;
}
.theme-seg {
  position: relative;
  display: flex;
  gap: 2px;
  padding: 2px;
  border-radius: 9px;
  background: var(--cloth-sunk);
}
.theme-seg button {
  display: grid;
  place-items: center;
  width: 30px;
  height: 24px;
  border-radius: 7px;
  color: var(--ink-faint);
  transition:
    background 160ms,
    color 160ms,
    box-shadow 160ms;
}
.theme-seg button:hover {
  color: var(--ink);
}
.theme-seg button.on {
  background: var(--cloth);
  color: var(--indigo);
  box-shadow: var(--seg-shadow);
}
.theme-seg button.on svg {
  animation: spin-in 420ms cubic-bezier(0.3, 1.4, 0.5, 1);
}
/* 语言就地展开：grid 行高从 0fr 到 1fr，高度不用写死 */
.langs {
  display: grid;
  grid-template-rows: 0fr;
  transition: grid-template-rows 240ms cubic-bezier(0.2, 0.8, 0.2, 1);
}
.langs.open {
  grid-template-rows: 1fr;
}
.langs > div {
  overflow: hidden;
  padding-left: 26px;
}
.value {
  white-space: nowrap;
}
.lang {
  display: flex;
  align-items: center;
  justify-content: space-between;
  width: 100%;
  height: 32px;
  padding: 0 10px;
  border-radius: 8px;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.lang:hover,
.lang:focus-visible {
  background: var(--chip);
  color: var(--ink);
  outline: none;
}
.lang[aria-checked='true'] {
  color: var(--indigo);
  font-weight: 550;
}
.item.danger {
  color: var(--red);
}
.item.danger:hover,
.item.danger:focus-visible {
  background: var(--red-wash);
  color: var(--red);
}
.item:disabled {
  cursor: default;
}
.spin {
  animation: spin 900ms linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@keyframes menu-in {
  from {
    opacity: 0;
    transform: translateY(8px) scale(0.96);
  }
}
@keyframes item-in {
  from {
    opacity: 0;
    transform: translateY(4px);
  }
}
@keyframes spin-in {
  from {
    transform: rotate(-90deg) scale(0.6);
  }
}
@media (prefers-reduced-motion: reduce) {
  .user-menu,
  .item,
  .theme-row,
  .theme-seg button.on svg {
    animation: none;
  }
  .langs {
    transition: none;
  }
}
</style>
