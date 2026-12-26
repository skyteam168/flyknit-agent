<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Activity, ChevronRight, FileOutput, FilePen, FolderOpen, GitBranch, GitPullRequest, Plug, Shield } from '@lucide/vue'
import { current, loadContextUsage, loadPrs, state } from '../../store'
import { openPanel, changeCount } from '../../panels'
import { convFiles, loadConversationFiles, outputFiles } from '../../conversationFiles'
import { bridge } from '../../bridge'
import { displayKeys, keysFor } from '../../shortcuts'
import type { RepoInfo } from '../../types'
import { activity, toggleActivity } from './store'

const { t } = useI18n()
const root = ref<HTMLElement>()
const conv = computed(() => current.value)
const id = computed(() => conv.value?.id ?? '')

// ---------- 环境 ----------
const repo = ref<RepoInfo | null>(null)
const workspaceName = computed(() => (conv.value?.workspace ?? '').split(/[\\/]/).filter(Boolean).pop() ?? '')

// ---------- 连接器：这个对话里接上的（和「会话信息」同一份数据） ----------
const connectors = computed(() =>
  (state.contextUsage[id.value]?.parts.find((p) => p.key === 'tools')?.items ?? [])
    .filter((g) => g.key.startsWith('mcp:'))
    .map((g) => ({ key: g.key, name: g.label, tools: g.items.length })),
)

// ---------- 输出内容 ----------
const outputs = computed(() => (convFiles.conversationId === id.value ? outputFiles.value : []))

// ---------- 更改：按新建 / 修改 / 删除数（同一个文件改几轮只算一次，以最后一次为准） ----------
const changeKinds = computed(() => {
  const last = new Map<string, string>()
  for (const turn of state.changes[id.value] ?? []) for (const f of turn.files) if (!f.reverted) last.set(f.path, f.kind)
  const n = { created: 0, modified: 0, deleted: 0 }
  for (const k of last.values()) n[k as keyof typeof n]++
  return n
})
const prs = computed(() => state.prs[id.value] ?? [])

/** 打开时现读一遍：仓库分支、上下文（连接器）、本对话文件、PR */
async function refresh() {
  const c = conv.value
  if (!c) return
  void loadContextUsage(c.id)
  void loadConversationFiles(c.id)
  if (c.mode === 'agent') void loadPrs(c.id)
  repo.value = null
  if (c.workspace) {
    try {
      const r = await bridge.repoInfo(c.id)
      if (id.value === c.id) repo.value = r
    } catch {
      // 不是 git 项目、开发者工具关着：不显示分支
    }
  }
}
watch(
  () => activity.open,
  (open) => open && void refresh(),
)
watch(id, () => toggleActivity(false))

function go(tab: string) {
  toggleActivity(false)
  openPanel(tab)
}

// 点外面、按 Esc 关
function onDown(e: PointerEvent) {
  if (activity.open && root.value && !root.value.contains(e.target as Node)) toggleActivity(false)
}
function onKey(e: KeyboardEvent) {
  if (activity.open && e.key === 'Escape') toggleActivity(false)
}
document.addEventListener('pointerdown', onDown, true)
document.addEventListener('keydown', onKey)
onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', onDown, true)
  document.removeEventListener('keydown', onKey)
  toggleActivity(false)
})

const keys = computed(() => displayKeys(keysFor('panel.overview')))
</script>

<template>
  <div ref="root" class="activity">
    <button
      type="button"
      class="act"
      :class="{ on: activity.open }"
      :aria-expanded="activity.open"
      :title="keys ? `${t('ui.overview.title')} (${keys})` : t('ui.overview.title')"
      :aria-label="t('ui.overview.title')"
      @click="toggleActivity()"
    >
      <Activity :size="14" />
    </button>

    <div v-if="activity.open && conv" class="pop" role="dialog" :aria-label="t('ui.overview.title')">
      <!-- 环境 -->
      <section>
        <h4>{{ t('ui.overview.env') }}</h4>
        <button v-if="conv.workspace" type="button" class="row" :title="conv.workspace" @click="go('files')">
          <FolderOpen :size="14" class="ic" />
          <span class="main">{{ workspaceName }}</span>
          <span class="sub">{{ conv.workspace }}</span>
          <ChevronRight :size="13" class="chev" />
        </button>
        <p v-else class="row static"><FolderOpen :size="14" class="ic" /><span class="main muted">{{ t('ui.overview.noWorkspace') }}</span></p>
        <p v-if="repo" class="row static">
          <GitBranch :size="14" class="ic" />
          <span class="main">{{ repo.name }}</span>
          <span class="sub">{{ repo.branch }}<template v-if="repo.changed"> · {{ t('ui.overview.uncommitted', { n: repo.changed }) }}</template></span>
        </p>
        <p class="row static">
          <Shield :size="14" class="ic" />
          <span class="main">{{ t(`ui.permission.${conv.permission}`) }}</span>
        </p>
      </section>

      <!-- 连接器 -->
      <section>
        <h4>{{ t('ui.overview.connectors') }}</h4>
        <p v-if="!connectors.length" class="empty">{{ t('ui.overview.noConnectors') }}</p>
        <button v-for="c in connectors" :key="c.key" type="button" class="row" @click="go('session')">
          <Plug :size="14" class="ic" />
          <span class="main">{{ c.name }}</span>
          <span class="sub">{{ t('ui.overview.tools', { n: c.tools }) }}</span>
        </button>
      </section>

      <!-- 输出内容 -->
      <section>
        <h4>{{ t('ui.overview.outputs') }}</h4>
        <button type="button" class="row" @click="go('outputs')">
          <FileOutput :size="14" class="ic" />
          <span class="main">{{ outputs.length ? t('ui.overview.outputCount', { n: outputs.length }) : t('ui.overview.noOutputs') }}</span>
          <span v-if="outputs.length" class="sub">{{ outputs.slice(0, 2).map((x) => x.name).join('、') }}</span>
          <ChevronRight :size="13" class="chev" />
        </button>
      </section>

      <!-- 更改 -->
      <section>
        <h4>{{ t('ui.overview.changes') }}</h4>
        <button type="button" class="row" @click="go('changes')">
          <FilePen :size="14" class="ic" />
          <span class="main">{{ changeCount ? t('ui.overview.changedFiles', { n: changeCount }) : t('ui.overview.noChanges') }}</span>
          <span v-if="changeCount" class="sub kinds">
            <span v-if="changeKinds.created" class="add">+{{ changeKinds.created }}</span>
            <span v-if="changeKinds.modified" class="mod">~{{ changeKinds.modified }}</span>
            <span v-if="changeKinds.deleted" class="del">−{{ changeKinds.deleted }}</span>
          </span>
          <ChevronRight :size="13" class="chev" />
        </button>
        <a v-for="pr in prs" :key="pr.id" class="row" :href="pr.url" target="_blank" rel="noopener">
          <GitPullRequest :size="14" class="ic" />
          <span class="main">#{{ pr.number }} {{ pr.title }}</span>
          <span class="sub" :class="pr.ci">{{ t(`ui.overview.ci.${pr.ci}`) }}</span>
        </a>
      </section>
    </div>
  </div>
</template>

<style scoped>
.activity {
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
.pop {
  position: absolute;
  top: 30px;
  right: -40px;
  z-index: 40;
  width: 320px;
  max-height: 70vh;
  overflow-y: auto;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: var(--r-md, 10px);
  background: var(--cloth);
  box-shadow: 0 12px 32px rgb(0 0 0 / 16%);
}
section + section {
  margin-top: 4px;
  padding-top: 4px;
  border-top: 1px solid var(--line);
}
h4 {
  margin: 6px 8px 4px;
  color: var(--ink-faint);
  font-size: calc(11.5px * var(--font-scale));
  font-weight: 600;
}
.row {
  display: flex;
  gap: 8px;
  align-items: center;
  width: 100%;
  min-width: 0;
  margin: 0;
  padding: 6px 8px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink);
  font-size: calc(13px * var(--font-scale));
  text-align: left;
  text-decoration: none;
}
button.row,
a.row {
  cursor: pointer;
}
button.row:hover,
a.row:hover {
  background: var(--cloth-sunk);
}
.ic {
  flex: none;
  color: var(--ink-soft);
}
.main {
  flex: none;
  max-width: 60%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.sub {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: calc(12px * var(--font-scale));
  text-overflow: ellipsis;
  white-space: nowrap;
}
.chev {
  flex: none;
  color: var(--ink-faint);
}
.muted,
.empty {
  color: var(--ink-faint);
}
.empty {
  margin: 2px 8px 6px;
  font-size: calc(12.5px * var(--font-scale));
}
.kinds {
  display: flex;
  gap: 6px;
  font-variant-numeric: tabular-nums;
}
.add {
  color: var(--thread);
}
.del {
  color: var(--red);
}
.sub.failure {
  color: var(--red);
}
.sub.success {
  color: var(--thread);
}
</style>
