<script setup lang="ts">
/**
 * 密码保管箱（设置 → 安全中心）：IT 打开 password_vault 才显示。
 * 员工存常用系统的账号，登记只能用在哪些网站 / 程序上；勾「以后直接用，不再问」后 AI 代填前不再确认。
 * 密码只往宿主送，界面永远拿不回来；修改时密码留空 = 不改。
 */
import { computed, onMounted, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { KeyRound, Pencil, Trash2 } from '@lucide/vue'
import { toast } from '../../store'
import { deleteVault, loadVault, saveVault, splitTargets, type VaultItem } from './store'

const { t } = useI18n()
const enabled = ref(false)
const items = ref<VaultItem[]>([])
const editing = ref(false)
const busy = ref(false)
const form = reactive({ id: '', name: '', username: '', password: '', sites: '', apps: '', autoUse: false })

async function load() {
  try {
    const r = await loadVault()
    enabled.value = r.enabled
    items.value = r.items ?? []
  } catch {
    enabled.value = false
  }
}
onMounted(load)

function startNew() {
  Object.assign(form, { id: '', name: '', username: '', password: '', sites: '', apps: '', autoUse: false })
  editing.value = true
}

function startEdit(x: VaultItem) {
  Object.assign(form, { id: x.id, name: x.name, username: x.username, password: '', sites: x.sites.join('\n'), apps: x.apps.join('\n'), autoUse: x.autoUse })
  editing.value = true
}

const canSave = computed(() => form.name.trim().length > 0 && (form.id || form.password.length > 0) && (form.sites.trim() || form.apps.trim()))

async function save() {
  if (!canSave.value || busy.value) return
  busy.value = true
  try {
    const r = await saveVault({
      id: form.id || undefined,
      name: form.name.trim(),
      username: form.username.trim(),
      password: form.password,
      sites: splitTargets(form.sites),
      apps: splitTargets(form.apps),
      autoUse: form.autoUse,
    })
    form.password = ''
    if (!r.ok) return toast(t(`ui.vault.error.${r.error ?? 'failed'}`))
    editing.value = false
    toast(t('ui.vault.saved'))
    await load()
  } finally {
    busy.value = false
  }
}

async function remove(x: VaultItem) {
  if (!window.confirm(t('ui.vault.confirmDelete', { name: x.name }))) return
  const r = await deleteVault(x.id)
  if (!r.ok) return toast(t('ui.vault.error.failed'))
  await load()
}

function cancel() {
  form.password = ''
  editing.value = false
}

const targets = (x: VaultItem) => [...x.sites, ...x.apps.map((a) => `${a}.exe`)].join(' · ')
</script>

<template>
  <section v-if="enabled" class="card vault">
    <h3 class="head">
      <span><KeyRound :size="16" /> {{ t('ui.vault.title') }}</span>
      <button v-if="!editing" type="button" class="btn" @click="startNew">{{ t('ui.vault.add') }}</button>
    </h3>
    <p class="hint">{{ t('ui.vault.hint') }}</p>

    <form v-if="editing" class="form" autocomplete="off" @submit.prevent="save">
      <label>
        <span>{{ t('ui.vault.name') }}</span>
        <input v-model="form.name" maxlength="40" :placeholder="t('ui.vault.namePh')" />
      </label>
      <label>
        <span>{{ t('ui.vault.username') }}</span>
        <input v-model="form.username" maxlength="200" autocomplete="off" />
      </label>
      <label>
        <span>{{ t('ui.vault.password') }}</span>
        <input v-model="form.password" type="password" maxlength="500" autocomplete="new-password" :placeholder="form.id ? t('ui.vault.keepPassword') : ''" />
      </label>
      <label>
        <span>{{ t('ui.vault.sites') }}</span>
        <textarea v-model="form.sites" rows="2" :placeholder="t('ui.vault.sitesPh')" />
      </label>
      <label>
        <span>{{ t('ui.vault.apps') }}</span>
        <textarea v-model="form.apps" rows="2" :placeholder="t('ui.vault.appsPh')" />
      </label>
      <label class="check">
        <input v-model="form.autoUse" type="checkbox" />
        <span>
          <b>{{ t('ui.vault.autoUse') }}</b>
          <small>{{ t('ui.vault.autoUseHint') }}</small>
        </span>
      </label>
      <div class="actions">
        <button type="button" class="btn" @click="cancel">{{ t('ui.vault.cancel') }}</button>
        <button type="submit" class="btn primary" :disabled="!canSave || busy">{{ t('ui.vault.save') }}</button>
      </div>
    </form>

    <ul v-if="items.length" class="list">
      <li v-for="x in items" :key="x.id">
        <div class="main">
          <div class="name">
            {{ x.name }}
            <span v-if="x.autoUse" class="tag">{{ t('ui.vault.direct') }}</span>
          </div>
          <div class="meta">{{ x.username || t('ui.vault.noUsername') }} · {{ targets(x) }}</div>
        </div>
        <button type="button" class="icon" :title="t('ui.vault.edit')" :aria-label="t('ui.vault.edit')" @click="startEdit(x)"><Pencil :size="14" /></button>
        <button type="button" class="icon danger" :title="t('ui.vault.delete')" :aria-label="t('ui.vault.delete')" @click="remove(x)"><Trash2 :size="14" /></button>
      </li>
    </ul>
    <p v-else-if="!editing" class="hint empty">{{ t('ui.vault.empty') }}</p>
  </section>
</template>

<style scoped>
.head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.head span {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.form {
  display: grid;
  gap: 10px;
  margin: 12px 0;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
}
.form label {
  display: grid;
  gap: 4px;
  font-size: var(--t-sm);
  color: var(--ink-soft);
}
.form input:not([type='checkbox']),
.form textarea {
  padding: 6px 10px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
  font: inherit;
}
.form textarea {
  resize: vertical;
}
.form .check {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  cursor: pointer;
}
.check b {
  display: block;
  color: var(--ink);
  font-weight: 600;
}
.check small {
  color: var(--ink-faint);
}
.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
.list {
  display: grid;
  gap: 6px;
  margin: 12px 0 0;
  padding: 0;
  list-style: none;
}
.list li {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 8px 10px;
  border: 1px solid var(--line);
  border-radius: 10px;
}
.main {
  flex: 1;
  min-width: 0;
}
.name {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
}
.tag {
  padding: 0 6px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: var(--t-xs);
  font-weight: 500;
}
.meta {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.icon {
  display: grid;
  place-items: center;
  width: 26px;
  height: 26px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-soft);
  cursor: pointer;
}
.icon:hover {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
}
.icon.danger:hover {
  color: var(--red);
}
.empty {
  margin-top: 10px;
}
</style>
