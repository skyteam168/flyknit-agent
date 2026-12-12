<script setup lang="ts">
/**
 * 「转到文件」（Ctrl+P）：在当前对话的工作区里按文件名找（宿主 workspace.search，跳不出工作区）。
 * 没输入时列这个对话里 AI 改过的文件。↑ ↓ 选，回车打开（编码模式里在编辑器打开，平时在侧面板预览，预览不了的用默认程序打开），Esc 关。
 */
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { CornerDownLeft, File, FolderTree, Search } from '@lucide/vue'
import { bridge } from '../bridge'
import { current, fail, launchFile, openPreview, state } from '../store'
import { ideActive, openCodeFile } from '../features/code/store'
import { openPanel } from '../panels'
import { quickOpen } from '../quickOpen'
import type { OutputFile, WorkspaceEntry } from '../types'

const { t } = useI18n()
const input = ref<HTMLInputElement>()
const query = ref('')
const results = ref<WorkspaceEntry[]>([])
const index = ref(0)
const searching = ref(false)

const conv = computed(() => current.value?.id ?? '')
const hasWorkspace = computed(() => current.value?.mode === 'agent' && !!current.value.workspace)
const root = computed(() => (current.value?.workspace ?? '').replace(/[\\/]+$/, ''))

/** 没输入时：这个对话里 AI 改过的文件（新的在前，同一个文件只列一次） */
const recent = computed<WorkspaceEntry[]>(() => {
  const seen = new Set<string>()
  const out: WorkspaceEntry[] = []
  const turns = [...(state.changes[conv.value] ?? [])].reverse()
  for (const turn of turns) {
    for (const f of turn.files) {
      if (seen.has(f.path) || !f.exists || f.reverted) continue
      seen.add(f.path)
      const rel = root.value && f.path.toLowerCase().startsWith(root.value.toLowerCase()) ? f.path.slice(root.value.length + 1) : f.path
      out.push({ name: f.name, path: rel, fullPath: f.path, isDir: false, size: 0, modifiedAt: turn.at, noise: false, previewable: true })
    }
  }
  return out.slice(0, 20)
})

const rows = computed(() => (query.value.trim() ? results.value.filter((x) => !x.isDir) : recent.value))

let timer: ReturnType<typeof setTimeout> | undefined
watch(query, (q) => {
  index.value = 0
  clearTimeout(timer)
  if (!q.trim() || !hasWorkspace.value) {
    results.value = []
    return
  }
  timer = setTimeout(async () => {
    searching.value = true
    try {
      const r = await bridge.searchWorkspace(conv.value, q.trim())
      if (q === query.value) results.value = r.entries
    } catch (e) {
      fail(e)
    } finally {
      searching.value = false
    }
  }, 150)
})

onMounted(async () => {
  await nextTick()
  input.value?.focus()
})

function asOutput(e: WorkspaceEntry): OutputFile {
  const dot = e.name.lastIndexOf('.')
  return { path: e.fullPath, name: e.name, extension: dot > 0 ? e.name.slice(dot).toLowerCase() : '', size: e.size, modifiedAt: e.modifiedAt, previewable: e.previewable, exists: true }
}

async function pick(e: WorkspaceEntry | undefined) {
  if (!e) return
  quickOpen.close()
  if (ideActive.value) await openCodeFile(conv.value, e.path)
  else if (e.previewable) await openPreview(asOutput(e))
  else await launchFile(asOutput(e))
}

function showTree() {
  quickOpen.close()
  openPanel('files')
}

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape') {
    e.preventDefault()
    quickOpen.close()
  } else if (e.key === 'ArrowDown') {
    e.preventDefault()
    index.value = Math.min(index.value + 1, Math.max(0, rows.value.length - 1))
  } else if (e.key === 'ArrowUp') {
    e.preventDefault()
    index.value = Math.max(index.value - 1, 0)
  } else if (e.key === 'Enter') {
    e.preventDefault()
    void pick(rows.value[index.value])
  }
}

function dir(e: WorkspaceEntry) {
  const parts = e.path.split(/[\\/]/)
  parts.pop()
  return parts.join('/')
}
</script>

<template>
  <div class="mask" @mousedown.self="quickOpen.close()">
    <div class="box" role="dialog" :aria-label="t('ui.quickOpen.title')">
      <div class="search">
        <Search :size="15" />
        <input
          ref="input"
          v-model="query"
          type="text"
          :placeholder="hasWorkspace ? t('ui.quickOpen.placeholder') : t('ui.quickOpen.noWorkspace')"
          :disabled="!hasWorkspace"
          spellcheck="false"
          @keydown="onKey"
        />
      </div>
      <p v-if="!hasWorkspace" class="empty">{{ t('ui.quickOpen.noWorkspaceHint') }}</p>
      <template v-else>
        <p v-if="!query.trim()" class="group">{{ recent.length ? t('ui.quickOpen.recent') : t('ui.quickOpen.typeHint') }}</p>
        <ul class="list">
          <li v-for="(e, i) in rows" :key="e.fullPath">
            <button type="button" class="row" :class="{ on: i === index }" @mouseenter="index = i" @click="pick(e)">
              <File :size="14" class="icon" />
              <span class="name">{{ e.name }}</span>
              <span class="dir">{{ dir(e) }}</span>
              <CornerDownLeft v-if="i === index" :size="12" class="enter" />
            </button>
          </li>
        </ul>
        <p v-if="query.trim() && !searching && rows.length === 0" class="empty">{{ t('ui.quickOpen.none') }}</p>
      </template>
      <footer class="foot">
        <span>{{ t('ui.quickOpen.keys') }}</span>
        <button v-if="hasWorkspace" type="button" class="link" @click="showTree"><FolderTree :size="13" /> {{ t('ui.quickOpen.showTree') }}</button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.mask {
  position: fixed;
  inset: 0;
  z-index: 80;
  display: flex;
  justify-content: center;
  padding-top: 12vh;
  background: color-mix(in srgb, var(--ink) 18%, transparent);
}
.box {
  display: flex;
  flex-direction: column;
  width: min(560px, calc(100vw - 32px));
  max-height: 60vh;
  border: 1px solid var(--line);
  border-radius: var(--r-md);
  background: var(--cloth);
  box-shadow: 0 16px 48px rgb(0 0 0 / 0.18);
  overflow: hidden;
}
.search {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 10px 12px;
  border-bottom: 1px solid var(--line);
  color: var(--ink-faint);
}
.search input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: none;
  background: transparent;
  color: var(--ink);
  font-size: var(--t-md, 14px);
}
.group {
  margin: 8px 12px 2px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.list {
  flex: 1;
  margin: 0;
  padding: 4px;
  overflow-y: auto;
  list-style: none;
}
.row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px 8px;
  border-radius: var(--r-sm);
  color: var(--ink);
  font-size: var(--t-sm);
  text-align: left;
}
.row.on {
  background: var(--cloth-sunk);
}
.icon {
  flex: none;
  color: var(--ink-faint);
}
.name {
  flex: none;
  max-width: 50%;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.dir {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  white-space: nowrap;
  text-overflow: ellipsis;
}
.enter {
  flex: none;
  color: var(--ink-faint);
}
.empty {
  margin: 14px 12px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 6px 12px;
  border-top: 1px solid var(--line);
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.link {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  color: var(--indigo);
  font-size: var(--t-xs);
}
</style>
