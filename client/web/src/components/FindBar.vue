<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import { ChevronDown, ChevronUp, X } from '@lucide/vue'
import { useI18n } from 'vue-i18n'
import { closeFind, findNext, findUi } from '../findInChat'

const { t } = useI18n()
const input = ref<HTMLInputElement>()

async function focus() {
  await nextTick()
  input.value?.focus()
  input.value?.select()
}

function go(backwards: boolean) {
  findNext(backwards)
  // window.find 会把选区挪到找到的文字上，焦点留在输入框里接着按 Enter
  input.value?.focus()
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    go(e.shiftKey)
  } else if (e.key === 'Escape') {
    // 全局的 Esc 在输入框里打字时让给输入框，这里自己关
    e.preventDefault()
    closeFind()
  }
}

onMounted(() => window.addEventListener('flyknit:find-focus', focus))
onBeforeUnmount(() => window.removeEventListener('flyknit:find-focus', focus))
</script>

<template>
  <div v-if="findUi.open" class="find-bar" role="search">
    <input
      ref="input"
      v-model="findUi.text"
      :placeholder="t('ui.find.placeholder')"
      :class="{ missed: findUi.missed }"
      @input="findUi.missed = false"
      @keydown="onKey"
    />
    <span v-if="findUi.missed" class="none">{{ t('ui.find.none') }}</span>
    <button type="button" class="icon-btn small" :title="t('ui.find.prev')" @click="go(true)"><ChevronUp :size="15" /></button>
    <button type="button" class="icon-btn small" :title="t('ui.find.next')" @click="go(false)"><ChevronDown :size="15" /></button>
    <button type="button" class="icon-btn small" :title="t('ui.find.close')" @click="closeFind"><X :size="15" /></button>
  </div>
</template>

<style scoped>
.find-bar {
  position: fixed;
  top: 52px;
  right: 16px;
  z-index: 60;
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 6px 8px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.find-bar input {
  width: 200px;
  max-width: 40vw;
  padding: 4px 8px;
  border: 1px solid var(--line-strong);
  border-radius: 6px;
  background: var(--loom);
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
}
.find-bar input.missed {
  border-color: var(--amber);
}
.none {
  color: var(--amber);
  font-size: var(--t-xs);
  white-space: nowrap;
}
</style>
