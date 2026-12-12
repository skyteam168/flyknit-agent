<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { ArrowRight, ExternalLink, Globe } from '@lucide/vue'
import { bridge } from '../bridge'
import { fail, state, toast } from '../store'

/**
 * 侧面板「浏览器」：
 * - AI 正在操作的网页（地址、标题、最近一张截图），可以把浏览器窗口叫到前面；
 * - 员工也可以在这里输入网址，在浏览器窗口里自己打开（和窗口地址栏一样，只开 http / https，不经过 AI）。
 *   AI 正在操作时不抢，只把窗口叫到前面。登录状态和 AI 浏览器共用。
 */
const { t } = useI18n()
const url = ref('')
const opening = ref(false)

async function open() {
  if (opening.value) return
  opening.value = true
  try {
    const r = await bridge.openBrowser(url.value.trim())
    if (!r.ok) toast(t(r.error === 'busy' ? 'ui.browser.aiBusy' : 'ui.browser.unavailable'))
    else url.value = ''
  } catch (e) {
    fail(e)
  } finally {
    opening.value = false
  }
}
</script>

<template>
  <aside class="browser">
    <form class="address" @submit.prevent="open">
      <Globe :size="14" class="globe" />
      <input v-model="url" type="text" spellcheck="false" :placeholder="t('ui.browser.addressPlaceholder')" :aria-label="t('ui.browser.addressPlaceholder')" />
      <button type="submit" class="go" :disabled="opening" :title="t('ui.browser.go')" :aria-label="t('ui.browser.go')"><ArrowRight :size="14" /></button>
    </form>
    <template v-if="state.browser.active">
      <div class="head">
        <strong>{{ state.browser.title || t('ui.browser.untitled') }}</strong>
      </div>
      <p class="url" :title="state.browser.url">{{ state.browser.url }}</p>
      <p v-if="state.browser.action" class="action">{{ state.browser.action }}</p>
      <img v-if="state.browser.shot" :src="state.browser.shot" alt="" class="shot" />
      <p class="hint">{{ t('ui.browser.hint') }}</p>
      <button type="button" class="btn" @click="bridge.showBrowser().catch(() => {})"><ExternalLink :size="14" /> {{ t('ui.browser.show') }}</button>
    </template>
    <p v-else class="hint empty">{{ t('ui.browser.emptyHint') }}</p>
  </aside>
</template>

<style scoped>
.browser {
  width: 320px;
  overflow-y: auto;
  padding: 12px;
  border-left: 1px solid var(--line);
  background: var(--loom);
  font-size: var(--t-sm);
}
.address {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-bottom: 12px;
  padding: 4px 4px 4px 8px;
  border: 1px solid var(--line);
  border-radius: var(--r-sm);
  background: var(--cloth);
}
.address:focus-within {
  border-color: var(--indigo);
}
.globe {
  flex: none;
  color: var(--ink-faint);
}
.address input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: none;
  background: transparent;
  color: var(--ink);
  font-size: var(--t-sm);
}
.go {
  display: grid;
  flex: none;
  place-items: center;
  width: 24px;
  height: 24px;
  border-radius: 6px;
  color: var(--ink-soft);
}
.go:hover {
  background: var(--cloth-sunk);
}
.head {
  display: flex;
  align-items: center;
  gap: 6px;
}
.head strong {
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.url {
  margin: 4px 0 8px;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
  text-overflow: ellipsis;
}
.action {
  margin: 0 0 8px;
  color: var(--indigo);
}
.shot {
  width: 100%;
  border: 1px solid var(--line);
  border-radius: var(--r-sm);
}
.hint {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.hint.empty {
  line-height: 1.6;
}
.btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 12px;
  border: 1px solid var(--line);
  border-radius: var(--r-sm);
  background: var(--cloth);
  font-size: var(--t-sm);
}
</style>
