<script setup lang="ts">
/**
 * 设置 →「数据」里的「换电脑」：导出迁移包（设密码，可选带上记忆）、导入迁移包、导入记录。
 * IT 没打开「数据迁移」时只显示一句说明。
 */
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Download, Upload } from '@lucide/vue'
import { exportPackage, importPackage, loadMigration, migration, type MigrationHistoryEntry } from './store'

const { t } = useI18n()
onMounted(() => void loadMigration())

const password = ref('')
const password2 = ref('')
const memory = ref(false)
const importPassword = ref('')
const exported = ref<{ path?: string; conversations?: number; schedules?: number; projects?: number } | null>(null)
const imported = ref<MigrationHistoryEntry | null>(null)

const canExport = computed(() => password.value.length >= 6 && password.value === password2.value && !migration.busy)
const mismatch = computed(() => password2.value.length > 0 && password.value !== password2.value)

async function doExport() {
  exported.value = await exportPackage(password.value, memory.value)
  if (exported.value) password.value = password2.value = ''
}
async function doImport() {
  imported.value = await importPackage(importPassword.value)
  if (imported.value) importPassword.value = ''
}
const when = (at: string) => {
  const d = new Date(at)
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleString(undefined, { year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}
</script>

<template>
  <section v-if="migration.loaded" class="card migration">
    <h3>{{ t('ui.migration.title') }}</h3>
    <p class="hint">{{ t('ui.migration.hint') }}</p>
    <p v-if="!migration.allowed" class="hint off">{{ t('ui.migration.notAllowed') }}</p>
    <template v-else>
      <div class="block">
        <strong>{{ t('ui.migration.exportTitle') }}</strong>
        <small>{{ t('ui.migration.exportHint') }}</small>
        <div class="row">
          <input v-model="password" type="password" autocomplete="new-password" :placeholder="t('ui.migration.password')" />
          <input v-model="password2" type="password" autocomplete="new-password" :placeholder="t('ui.migration.password2')" :class="{ bad: mismatch }" />
        </div>
        <label class="check">
          <input v-model="memory" type="checkbox" />
          <span>{{ t('ui.migration.withMemory') }}</span>
        </label>
        <div class="row">
          <button type="button" class="btn primary" :disabled="!canExport" @click="doExport">
            <Download :size="14" /> {{ migration.busy === 'export' ? t('ui.migration.exporting') : t('ui.migration.export') }}
          </button>
          <small v-if="mismatch" class="bad-text">{{ t('ui.migration.mismatch') }}</small>
        </div>
        <p v-if="exported" class="done">{{ t('ui.migration.exported', { n: exported.conversations ?? 0, s: exported.schedules ?? 0, p: exported.projects ?? 0, path: exported.path ?? '' }) }}</p>
      </div>

      <div class="block">
        <strong>{{ t('ui.migration.importTitle') }}</strong>
        <small>{{ t('ui.migration.importHint') }}</small>
        <div class="row">
          <input v-model="importPassword" type="password" autocomplete="off" :placeholder="t('ui.migration.password')" @keydown.enter="importPassword && doImport()" />
          <button type="button" class="btn" :disabled="!importPassword || !!migration.busy" @click="doImport">
            <Upload :size="14" /> {{ migration.busy === 'import' ? t('ui.migration.importing') : t('ui.migration.import') }}
          </button>
        </div>
        <p v-if="imported" class="done">{{ t('ui.migration.imported', { n: imported.conversations, s: imported.schedules, p: imported.projects, k: imported.skipped }) }}</p>
      </div>

      <div v-if="migration.history.length" class="block">
        <strong>{{ t('ui.migration.history') }}</strong>
        <ul class="history">
          <li v-for="h in migration.history" :key="h.at">
            <span class="at">{{ when(h.at) }}</span>
            <span>{{ t('ui.migration.historyRow', { from: h.fromMachine, n: h.conversations, s: h.schedules, p: h.projects, m: h.memories, k: h.skipped }) }}</span>
          </li>
        </ul>
      </div>
    </template>
  </section>
</template>

<style scoped>
.migration .block {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-top: 12px;
  padding-top: 12px;
  border-top: 1px solid var(--line);
}
.migration small,
.hint.off {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.row input {
  flex: 1;
  min-width: 160px;
  height: 32px;
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
}
.row input.bad {
  border-color: var(--red);
}
.bad-text {
  color: var(--red) !important;
}
.check {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: var(--t-sm);
}
.btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.done {
  margin: 0;
  color: var(--green, #2f9e6b);
  font-size: var(--t-sm);
  word-break: break-all;
}
.history {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin: 0;
  padding: 0;
  list-style: none;
  font-size: var(--t-sm);
}
.history .at {
  margin-right: 8px;
  color: var(--ink-faint);
}
</style>
