<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { History, RotateCcw, Trash2 } from '@lucide/vue'
import { current } from '../../store'
import { clearSnapshots, loadSnapshots, restoreSnapshot, snapshots } from './store'

/** 侧面板「快照」：这个工作区拍过的快照，点「回到这里」恢复（features/snapshots/store.ts） */
const { t, locale } = useI18n()
const busy = ref('')
const message = ref('')
const kept = ref<string[]>([])
const confirming = ref('')

const ws = computed(() => current.value?.workspace ?? '')
onMounted(() => void loadSnapshots())
watch(ws, () => {
  message.value = ''
  kept.value = []
  void loadSnapshots()
})

function time(at: string) {
  return new Date(at).toLocaleString(locale.value, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}

async function restore(id: string) {
  if (confirming.value !== id) {
    confirming.value = id
    return
  }
  confirming.value = ''
  busy.value = id
  try {
    const r = await restoreSnapshot(id)
    message.value = r.ok ? t('ui.snapshots.restored', { n: r.restored }) : r.message
    kept.value = r.ok ? r.keptNewFiles : []
  } catch {
    message.value = t('ui.snapshots.failed')
  } finally {
    busy.value = ''
  }
}

async function clearAll() {
  if (confirming.value !== '*') {
    confirming.value = '*'
    return
  }
  confirming.value = ''
  await clearSnapshots()
  message.value = ''
  kept.value = []
}
</script>

<template>
  <div class="snapshots">
    <p class="hint">{{ t('ui.snapshots.hint') }}</p>
    <div v-if="message" class="message" role="status">
      {{ message }}
      <template v-if="kept.length">
        <div class="kept">{{ t('ui.snapshots.kept', { n: kept.length }) }}</div>
        <ul class="kept-list">
          <li v-for="f in kept.slice(0, 20)" :key="f">{{ f }}</li>
        </ul>
      </template>
    </div>
    <p v-if="snapshots.loading && !snapshots.list.length" class="empty">{{ t('ui.snapshots.loading') }}</p>
    <p v-else-if="!snapshots.list.length" class="empty">{{ t('ui.snapshots.empty') }}</p>
    <ul v-else class="list">
      <li v-for="s in snapshots.list" :key="s.id" class="item">
        <History :size="14" class="icon" aria-hidden="true" />
        <div class="body">
          <div class="label" :title="s.label">{{ s.label }}</div>
          <div class="meta">{{ time(s.at) }}<template v-if="s.conversationId === current?.id"> · {{ t('ui.snapshots.thisTask') }}</template></div>
        </div>
        <button class="btn" :disabled="!!busy" @click="restore(s.id)">
          <RotateCcw :size="13" aria-hidden="true" />
          {{ confirming === s.id ? t('ui.snapshots.confirm') : t('ui.snapshots.restore') }}
        </button>
      </li>
    </ul>
    <button v-if="snapshots.list.length" class="clear" @click="clearAll">
      <Trash2 :size="13" aria-hidden="true" />
      {{ confirming === '*' ? t('ui.snapshots.confirmClear') : t('ui.snapshots.clear') }}
    </button>
  </div>
</template>

<style scoped>
.snapshots { padding: 12px; display: flex; flex-direction: column; gap: 10px; overflow-y: auto; height: 100%; box-sizing: border-box; }
.hint, .empty { color: var(--text-secondary); font-size: calc(12px * var(--font-scale, 1)); margin: 0; line-height: 1.5; }
.message { background: var(--bg-secondary); border-radius: 8px; padding: 8px 10px; font-size: calc(12px * var(--font-scale, 1)); }
.kept { margin-top: 6px; color: var(--text-secondary); }
.kept-list { margin: 4px 0 0; padding-left: 18px; color: var(--text-secondary); word-break: break-all; }
.list { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 6px; }
.item { display: flex; align-items: center; gap: 8px; padding: 8px; border: 1px solid var(--border); border-radius: 8px; }
.icon { color: var(--text-secondary); flex: none; }
.body { flex: 1; min-width: 0; }
.label { font-size: calc(13px * var(--font-scale, 1)); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.meta { font-size: calc(11px * var(--font-scale, 1)); color: var(--text-secondary); }
.btn, .clear { display: inline-flex; align-items: center; gap: 4px; border: 1px solid var(--border); background: transparent; color: var(--text); border-radius: 6px; padding: 4px 8px; cursor: pointer; font-size: calc(12px * var(--font-scale, 1)); flex: none; }
.btn:disabled { opacity: 0.5; cursor: default; }
.clear { align-self: flex-start; color: var(--text-secondary); }
</style>
