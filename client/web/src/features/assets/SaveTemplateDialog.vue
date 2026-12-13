<script setup lang="ts">
/**
 * 「存为我的模板」：起个名字、写一句什么时候用。文件复制一份进资料库（只在本机），原文件以后改了删了都不影响。
 */
import { nextTick, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { X } from '@lucide/vue'
import { assets, saveTemplate } from './store'

const { t } = useI18n()
const file = assets.saving!
const name = ref(file.name.replace(/\.[^.]+$/, '').slice(0, 40))
const usage = ref('')
const busy = ref(false)
const input = ref<HTMLInputElement | null>(null)

function close() {
  assets.saving = null
}
async function save() {
  if (!name.value.trim() || busy.value) return
  busy.value = true
  try {
    if (await saveTemplate(file.path, name.value.trim(), usage.value.trim())) close()
  } finally {
    busy.value = false
  }
}
onMounted(async () => {
  await nextTick()
  input.value?.focus()
  input.value?.select()
})
</script>

<template>
  <Teleport to="body">
    <div class="scrim" @mousedown.self="close">
      <form class="dialog" role="dialog" aria-modal="true" :aria-label="t('ui.assets.template.saveTitle')" @submit.prevent="save" @keydown.esc.stop="close">
        <header>
          <h2>{{ t('ui.assets.template.saveTitle') }}</h2>
          <button type="button" class="x" :aria-label="t('ui.assets.close')" @click="close"><X :size="16" /></button>
        </header>
        <p class="file">{{ file.name }}</p>
        <label>
          <span>{{ t('ui.assets.template.name') }}</span>
          <input ref="input" v-model="name" maxlength="40" required />
        </label>
        <label>
          <span>{{ t('ui.assets.template.usage') }}</span>
          <textarea v-model="usage" maxlength="300" rows="3" :placeholder="t('ui.assets.template.usagePlaceholder')" />
        </label>
        <p class="note">{{ t('ui.assets.template.saveNote') }}</p>
        <footer>
          <button type="button" class="ghost" @click="close">{{ t('ui.assets.cancel') }}</button>
          <button type="submit" class="primary" :disabled="busy || !name.trim()">{{ t('ui.assets.template.save') }}</button>
        </footer>
      </form>
    </div>
  </Teleport>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  padding: 16px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
  app-region: no-drag;
  -webkit-app-region: no-drag;
  --app-region: no-drag;
}
.dialog {
  display: flex;
  flex-direction: column;
  gap: 10px;
  width: min(420px, 100%);
  padding: 16px 18px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
header {
  display: flex;
  align-items: center;
  justify-content: space-between;
}
h2 {
  margin: 0;
  font-size: var(--t-md, 15px);
}
.x {
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.file {
  margin: 0;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
label {
  display: flex;
  flex-direction: column;
  gap: 4px;
  font-size: var(--t-sm);
}
input,
textarea {
  padding: 7px 9px;
  border: 1px solid var(--line-strong);
  border-radius: 8px;
  background: var(--paper, var(--cloth));
  color: inherit;
  font: inherit;
  resize: vertical;
}
.note {
  margin: 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
footer {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
footer button {
  padding: 6px 14px;
  border-radius: 8px;
  font-size: var(--t-sm);
}
.ghost {
  border: 1px solid var(--line);
  background: none;
  color: inherit;
}
.primary {
  border: 0;
  background: var(--indigo);
  color: #fff;
}
.primary:disabled {
  opacity: 0.5;
}
</style>
