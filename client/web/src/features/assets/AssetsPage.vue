<script setup lang="ts">
/**
 * 「我的」（docs/personal-assets.md）：用得越久，这里攒得越多。
 * 我的模板在这里管；快捷指令、AI 学会的技能、记住的偏好、收藏的文件、定时任务只汇总，点「管理」去原来的地方改。
 * 都只在这台电脑上；换电脑用「设置 → 数据管理」的迁移包一起带走。
 */
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { BookMarked, Brain, CalendarClock, FilePlus2, Pencil, Play, Puzzle, Star, Trash2, Zap } from '@lucide/vue'
import { bridge } from '../../bridge'
import { loadCommands, loadSchedules, openSchedules, state } from '../../store'
import { openLibrary, setTab } from '../../library'
import type { AssetTemplate, LearnedSkillInfo, LibraryItem, MemoryItem } from '../../types'
import { assets, deleteTemplate, loadTemplates, openSettingsPage, updateTemplate, useCommand, useTemplate } from './store'

const { t } = useI18n()

const skills = ref<LearnedSkillInfo[]>([])
const memories = ref<MemoryItem[]>([])
const favorites = ref<LibraryItem[]>([])
const editing = ref<{ id: string; name: string; usage: string } | null>(null)
const confirming = ref<string | null>(null)

onMounted(async () => {
  void loadTemplates()
  void loadCommands()
  if (!state.schedules.length) void loadSchedules()
  try {
    const m = await bridge.memoryOverview()
    skills.value = m.skills ?? []
    memories.value = m.items ?? []
  } catch {
    // 老宿主：这两块显示 0
  }
  try {
    favorites.value = (await bridge.libraryList({ tab: 'favorites' })).items
  } catch {
    favorites.value = []
  }
})

const commands = computed(() => state.commands.mine)
const counts = computed(() => [
  { key: 'templates', n: assets.templates.length },
  { key: 'commands', n: commands.value.length },
  { key: 'skills', n: skills.value.filter((s) => s.status !== 'retired').length },
  { key: 'memories', n: memories.value.length },
  { key: 'favorites', n: favorites.value.length },
  { key: 'schedules', n: state.schedules.length },
])

function startEdit(x: AssetTemplate) {
  editing.value = { id: x.id, name: x.name, usage: x.usage }
}
async function saveEdit() {
  const e = editing.value
  if (!e || !e.name.trim()) return
  await updateTemplate(e.id, e.name.trim(), e.usage.trim())
  editing.value = null
}
async function remove(id: string) {
  confirming.value = null
  await deleteTemplate(id)
}
function openFavorites() {
  openLibrary()
  setTab('favorites')
}
const snippet = (s: string, n = 60) => (s.length > n ? s.slice(0, n) + '…' : s)
</script>

<template>
  <div class="page-root">
    <div class="page">
      <header>
        <h2>{{ t('ui.assets.title') }}</h2>
      </header>
      <p class="sub">{{ t('ui.assets.subtitle') }}</p>

      <div class="counts">
        <div v-for="c in counts" :key="c.key" class="count">
          <b>{{ c.n }}</b>
          <small>{{ t(`ui.assets.kinds.${c.key}`) }}</small>
        </div>
      </div>

      <!-- 我的模板 -->
      <section>
        <div class="sec-head">
          <h3><BookMarked :size="15" /> {{ t('ui.assets.kinds.templates') }}</h3>
        </div>
        <p v-if="assets.loaded && !assets.templates.length" class="empty">{{ t('ui.assets.template.empty') }}</p>
        <ul v-else class="rows">
          <li v-for="x in assets.templates" :key="x.id" :class="{ gone: !x.exists }">
            <template v-if="editing?.id === x.id">
              <form class="edit" @submit.prevent="saveEdit" @keydown.esc="editing = null">
                <input v-model="editing.name" maxlength="40" :aria-label="t('ui.assets.template.name')" />
                <input v-model="editing.usage" maxlength="300" :placeholder="t('ui.assets.template.usagePlaceholder')" :aria-label="t('ui.assets.template.usage')" />
                <button type="submit" class="act">{{ t('ui.assets.save') }}</button>
                <button type="button" class="act ghost" @click="editing = null">{{ t('ui.assets.cancel') }}</button>
              </form>
            </template>
            <template v-else>
              <span class="main">
                <b>{{ x.name }}</b>
                <small>
                  {{ x.fileName }}
                  <template v-if="x.usage"> · {{ x.usage }}</template>
                  · {{ x.exists ? t('ui.assets.template.used', { n: x.usedCount }) : t('ui.assets.template.missing') }}
                </small>
              </span>
              <button v-if="x.exists" type="button" class="act" @click="useTemplate(x)"><Play :size="13" /> {{ t('ui.assets.template.use') }}</button>
              <button type="button" class="icon" :title="t('ui.assets.edit')" :aria-label="t('ui.assets.edit')" @click="startEdit(x)"><Pencil :size="14" /></button>
              <template v-if="confirming === x.id">
                <button type="button" class="act danger" @click="remove(x.id)">{{ t('ui.assets.template.confirmDelete') }}</button>
                <button type="button" class="act ghost" @click="confirming = null">{{ t('ui.assets.cancel') }}</button>
              </template>
              <button v-else type="button" class="icon" :title="t('ui.assets.delete')" :aria-label="t('ui.assets.delete')" @click="confirming = x.id"><Trash2 :size="14" /></button>
            </template>
          </li>
        </ul>
      </section>

      <!-- 快捷指令 -->
      <section>
        <div class="sec-head">
          <h3><Zap :size="15" /> {{ t('ui.assets.kinds.commands') }}</h3>
          <button type="button" class="link" @click="openSettingsPage('commands')">{{ t('ui.assets.manage') }}</button>
        </div>
        <p v-if="!commands.length" class="empty">{{ t('ui.assets.commandsEmpty') }}</p>
        <ul v-else class="rows">
          <li v-for="c in commands" :key="c.name">
            <span class="main">
              <b>/{{ c.name }}<template v-if="c.title && c.title !== c.name"> · {{ c.title }}</template></b>
              <small>{{ snippet(c.template) }}</small>
            </span>
            <button type="button" class="act" @click="useCommand(c.template)"><Play :size="13" /> {{ t('ui.assets.useCommand') }}</button>
          </li>
        </ul>
      </section>

      <!-- AI 学会的技能 -->
      <section>
        <div class="sec-head">
          <h3><Puzzle :size="15" /> {{ t('ui.assets.kinds.skills') }}</h3>
          <button type="button" class="link" @click="state.memoryOpen = true">{{ t('ui.assets.manage') }}</button>
        </div>
        <p v-if="!skills.length" class="empty">{{ t('ui.assets.skillsEmpty') }}</p>
        <ul v-else class="rows">
          <li v-for="s in skills" :key="s.name">
            <span class="main">
              <b>{{ s.name }}</b>
              <small>{{ snippet(s.description, 80) }}</small>
            </span>
            <span class="tag" :class="s.status">{{ t(`ui.assets.skillStatus.${s.status}`) }}</span>
            <small class="faint">{{ t('ui.assets.template.used', { n: s.uses }) }}</small>
          </li>
        </ul>
      </section>

      <div class="pair">
        <!-- 记住的偏好 -->
        <section>
          <div class="sec-head">
            <h3><Brain :size="15" /> {{ t('ui.assets.kinds.memories') }}</h3>
            <button type="button" class="link" @click="state.memoryOpen = true">{{ t('ui.assets.manage') }}</button>
          </div>
          <p v-if="!memories.length" class="empty">{{ t('ui.assets.memoriesEmpty') }}</p>
          <ul v-else class="plain">
            <li v-for="m in memories.slice(0, 5)" :key="m.id">{{ snippet(m.text, 50) }}</li>
          </ul>
        </section>
        <!-- 收藏的文件 -->
        <section>
          <div class="sec-head">
            <h3><Star :size="15" /> {{ t('ui.assets.kinds.favorites') }}</h3>
            <button type="button" class="link" @click="openFavorites">{{ t('ui.assets.manage') }}</button>
          </div>
          <p v-if="!favorites.length" class="empty">{{ t('ui.assets.favoritesEmpty') }}</p>
          <ul v-else class="plain">
            <li v-for="f in favorites.slice(0, 5)" :key="f.id">{{ f.name }}</li>
          </ul>
        </section>
        <!-- 定时任务 -->
        <section>
          <div class="sec-head">
            <h3><CalendarClock :size="15" /> {{ t('ui.assets.kinds.schedules') }}</h3>
            <button type="button" class="link" @click="openSchedules()">{{ t('ui.assets.manage') }}</button>
          </div>
          <p v-if="!state.schedules.length" class="empty">{{ t('ui.assets.schedulesEmpty') }}</p>
          <ul v-else class="plain">
            <li v-for="s in state.schedules.slice(0, 5)" :key="s.id">{{ s.name }}</li>
          </ul>
        </section>
      </div>

      <p class="move">
        <FilePlus2 :size="14" />
        {{ t('ui.assets.moveNote') }}
        <button type="button" class="link" @click="openSettingsPage('data')">{{ t('ui.assets.moveGo') }}</button>
      </p>
    </div>
  </div>
</template>

<style scoped>
.page-root {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow-y: auto;
  background: var(--loom);
}
.page {
  width: 100%;
  max-width: 980px;
  margin: 0 auto;
  padding: 22px 28px 28px;
}
h2 {
  margin: 0;
  font-size: var(--t-lg, 18px);
}
.sub {
  margin: 4px 0 16px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.counts {
  display: grid;
  grid-template-columns: repeat(6, minmax(0, 1fr));
  gap: 8px;
  margin-bottom: 18px;
}
.count {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 10px 4px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
}
.count b {
  font-size: var(--t-lg, 18px);
}
.count small,
.empty,
.faint,
.rows small {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
section {
  margin-bottom: 14px;
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
}
.sec-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 6px;
}
h3 {
  display: inline-flex;
  gap: 6px;
  align-items: center;
  margin: 0;
  font-size: var(--t-sm);
}
.empty {
  margin: 4px 0;
}
.rows,
.plain {
  margin: 0;
  padding: 0;
  list-style: none;
}
.rows li {
  display: flex;
  gap: 8px;
  align-items: center;
  padding: 7px 0;
  border-top: 1px solid var(--line);
}
.rows li:first-child {
  border-top: 0;
}
.rows li.gone .main b {
  color: var(--ink-faint);
  text-decoration: line-through;
}
.main {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
.main b,
.main small {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.main b {
  font-size: var(--t-sm);
  font-weight: 600;
}
.plain li {
  overflow: hidden;
  padding: 3px 0;
  font-size: var(--t-sm);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.act {
  display: inline-flex;
  flex: none;
  gap: 4px;
  align-items: center;
  padding: 3px 10px;
  border: 1px solid var(--line-strong);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-xs);
}
.act.ghost {
  color: var(--ink-faint);
}
.act.danger {
  border-color: var(--red);
  color: var(--red);
}
.icon {
  display: grid;
  flex: none;
  place-items: center;
  width: 26px;
  height: 26px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.icon:hover {
  background: var(--indigo-wash);
  color: var(--ink);
}
.link {
  border: 0;
  background: none;
  color: var(--indigo);
  font-size: var(--t-xs);
}
.tag {
  flex: none;
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: 11px;
}
.tag.candidate {
  background: color-mix(in srgb, #c98a00 14%, transparent);
  color: var(--amber);
}
.tag.retired {
  background: var(--line);
  color: var(--ink-faint);
}
.edit {
  display: flex;
  flex: 1;
  flex-wrap: wrap;
  gap: 6px;
}
.edit input {
  flex: 1;
  min-width: 120px;
  padding: 5px 8px;
  border: 1px solid var(--line-strong);
  border-radius: 8px;
  background: var(--paper, var(--cloth));
  color: inherit;
  font: inherit;
  font-size: var(--t-sm);
}
.pair {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 14px;
}
.pair section {
  margin-bottom: 0;
}
.move {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  align-items: center;
  margin: 16px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
@media (max-width: 760px) {
  .page {
    padding: 16px;
  }
  .counts {
    grid-template-columns: repeat(3, minmax(0, 1fr));
  }
  .pair {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
