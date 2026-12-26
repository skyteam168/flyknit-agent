<script setup lang="ts">
/**
 * 面板顶栏的「分享」（task.md B7，图三左上角）：
 * - 分享这个对话：打开现有的选消息弹窗（IT 开了分享才有）；
 * - 预览里开着文件时：在文件夹中显示、复制路径——分享系统只收对话里的消息和附件，
 *   单独发一个文件给同事走员工自己的微信 / 邮件，这里帮他找到文件。
 */
import { computed, onBeforeUnmount, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Copy, FolderOpen, MessageSquareShare, Share2 } from '@lucide/vue'
import { current, state, toast } from '../../store'
import { bridge } from '../../bridge'
import { share, startShare } from './store'
import { panelWindow } from '../../windowMode'

const { t } = useI18n()
const open = ref(false)
const root = ref<HTMLElement>()

// 选消息的弹窗只在主窗口里：面板窗口不给「分享对话」
const canConv = computed(() => !panelWindow && share.allowed && !!current.value && (state.byId[current.value.id]?.messages.length ?? 0) > 0)
const file = computed(() => (state.rightTab === 'preview' ? state.preview?.file ?? null : null))
const fileName = computed(() => file.value?.name || file.value?.path.split(/[\\/]/).pop() || '')
const visible = computed(() => canConv.value || !!file.value)

function shareConv() {
  open.value = false
  if (current.value) startShare(current.value.id)
}
async function reveal() {
  open.value = false
  if (!file.value) return
  const r = await bridge.revealFile(file.value.path).catch(() => null)
  if (r && !r.ok) toast(r.message)
}
async function copyPath() {
  open.value = false
  if (!file.value) return
  try {
    await navigator.clipboard.writeText(file.value.path)
    toast(t('ui.preview.copiedPath'))
  } catch {
    toast(t('ui.preview.copyFailed'))
  }
}

function onDown(e: PointerEvent) {
  if (open.value && root.value && !root.value.contains(e.target as Node)) open.value = false
}
function onKey(e: KeyboardEvent) {
  if (open.value && e.key === 'Escape') open.value = false
}
document.addEventListener('pointerdown', onDown, true)
document.addEventListener('keydown', onKey)
onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', onDown, true)
  document.removeEventListener('keydown', onKey)
})
</script>

<template>
  <div v-if="visible" ref="root" class="pshare">
    <button
      type="button"
      class="act"
      :class="{ on: open }"
      :aria-expanded="open"
      :title="t('ui.panelShare.title')"
      :aria-label="t('ui.panelShare.title')"
      @click="open = !open"
    >
      <Share2 :size="14" />
    </button>
    <div v-if="open" class="menu" role="menu">
      <button v-if="canConv" type="button" role="menuitem" @click="shareConv">
        <MessageSquareShare :size="14" />
        <span>{{ t('ui.panelShare.conversation') }}</span>
      </button>
      <template v-if="file">
        <p class="label" :title="file.path">{{ t('ui.panelShare.file', { name: fileName }) }}</p>
        <button type="button" role="menuitem" @click="reveal">
          <FolderOpen :size="14" />
          <span>{{ t('ui.panelShare.reveal') }}</span>
        </button>
        <button type="button" role="menuitem" @click="copyPath">
          <Copy :size="14" />
          <span>{{ t('ui.preview.copyPath') }}</span>
        </button>
      </template>
    </div>
  </div>
</template>

<style scoped>
.pshare {
  position: relative;
}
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
.act:hover,
.act.on {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.menu {
  position: absolute;
  top: 30px;
  right: -60px;
  z-index: 40;
  min-width: 220px;
  padding: 4px;
  border: 1px solid var(--line);
  border-radius: var(--r-md, 10px);
  background: var(--cloth);
  box-shadow: 0 12px 32px rgb(0 0 0 / 16%);
}
.menu button {
  display: flex;
  gap: 8px;
  align-items: center;
  width: 100%;
  padding: 7px 10px;
  border-radius: 6px;
  color: var(--ink);
  font-size: calc(13px * var(--font-scale));
  text-align: left;
}
.menu button:hover,
.menu button:focus-visible {
  background: var(--cloth-sunk);
}
.label {
  overflow: hidden;
  margin: 6px 10px 2px;
  padding-top: 6px;
  border-top: 1px solid var(--line);
  color: var(--ink-faint);
  font-size: calc(11.5px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
}
.menu > .label:first-child {
  padding-top: 0;
  border-top: 0;
}
</style>
