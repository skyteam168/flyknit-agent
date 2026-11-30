<script setup lang="ts">
/**
 * 分享会话（参照截图）：邀请协作者（人 / 部门，可阅读 / 可管理）、链接范围、复制链接；
 * 右上角「权限设置」：允许分享到部门外、只有可管理的人能分享到部门外、谁可以查看 / 添加 / 移除协作者。
 * 按钮能不能点按服务端回的角色；真正的检查在服务端。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Building2, ChevronLeft, Clock, Copy, FileText, Link2, Loader2, Plus, Settings2, Trash2, User, X } from '@lucide/vue'
import { openConversation, state, toast } from '../../store'
import { call, copyLink, formatSize, loadMine, share, type ShareFile, type DirectoryEntry, type ShareDetail, type ShareMember, type ShareScope } from './store'

const { t } = useI18n()
const m = computed(() => share.managing!)
const data = ref<ShareDetail | null>(null)
const error = ref('')
const showSettings = ref(false)
const query = ref('')
const results = ref<DirectoryEntry[]>([])
const searching = ref(false)
const role = ref<'reader' | 'manager'>('reader')

const canManage = computed(() => data.value?.role === 'owner' || data.value?.role === 'manager')
const canMembers = computed(() => canManage.value || data.value?.settings.member_admin === 'reader')
const outsideOk = computed(() => share.outsideAllowed && !!data.value?.settings.allow_outside &&
  (canManage.value || !data.value?.settings.outside_managers_only))

async function load() {
  const r = await call<ShareDetail>('open', { id: m.value.id })
  if (!r.ok || !r.data) {
    error.value = r.message || t('ui.share.cannotOpen')
    return
  }
  data.value = r.data
  if (r.link) m.value.link = r.link
}
onMounted(load)

let timer = 0
watch(query, (q) => {
  clearTimeout(timer)
  timer = window.setTimeout(() => void search(q), 250)
})
async function search(q: string) {
  searching.value = true
  const r = await call<{ people: DirectoryEntry[]; departments: DirectoryEntry[] }>('directory', { q })
  searching.value = false
  const taken = new Set((data.value?.members ?? []).map((x) => x.kind + ':' + x.key))
  results.value = r.ok && r.data ? [...r.data.people, ...r.data.departments].filter((x) => !taken.has(x.kind + ':' + x.key)) : []
}
function onFocus() {
  if (!results.value.length) void search(query.value)
}

async function add(entry: DirectoryEntry) {
  const r = await call<ShareMember[]>('addMember', { id: m.value.id, kind: entry.kind, key: entry.key, role: role.value })
  if (!r.ok) return toast(r.message || t('ui.share.failed'))
  if (data.value) data.value.members = r.data ?? []
  results.value = results.value.filter((x) => x !== entry)
  query.value = ''
}
async function setRole(member: ShareMember, next: 'reader' | 'manager') {
  const r = await call<ShareMember[]>('addMember', { id: m.value.id, kind: member.kind, key: member.key, role: next })
  if (!r.ok) return toast(r.message || t('ui.share.failed'))
  if (data.value) data.value.members = r.data ?? []
}
async function remove(member: ShareMember) {
  const r = await call<ShareMember[]>('removeMember', { id: m.value.id, memberId: member.id })
  if (!r.ok) return toast(r.message || t('ui.share.failed'))
  if (data.value) data.value.members = r.data ?? []
}
async function setScope(scope: ShareScope) {
  if (!data.value) return
  const before = data.value.scope
  data.value.scope = scope
  const r = await call('patch', { id: m.value.id, scope })
  if (!r.ok) {
    data.value.scope = before
    toast(r.message || t('ui.share.failed'))
  }
}
async function setSetting(key: 'allow_outside' | 'outside_managers_only' | 'member_admin', value: boolean | string) {
  if (!data.value) return
  const r = await call<{ settings: ShareDetail['settings'] }>('patch', { id: m.value.id, settings: { [key]: value } })
  if (!r.ok || !r.data) return toast(r.message || t('ui.share.failed'))
  data.value.settings = r.data.settings
}
/** 有效期：0 = 一直有效，其余从现在起算 */
async function setExpiry(days: number) {
  if (!data.value) return
  const r = await call<ShareDetail>('patch', { id: m.value.id, expiryDays: days })
  if (!r.ok || !r.data) return toast(r.message || t('ui.share.failed'))
  data.value.expires_at = r.data.expires_at ?? null
  data.value.expired = !!r.data.expired
}
const expiryLabel = computed(() => {
  const at = data.value?.expires_at
  if (!at) return t('ui.share.expiryNever')
  return (data.value?.expired ? t('ui.share.expiredAt') : t('ui.share.expiresAt')) + ' ' + new Date(at).toLocaleString()
})
async function removeFile(f: ShareFile) {
  const r = await call('deleteFile', { id: m.value.id, fileId: f.id })
  if (!r.ok) return toast(r.message || t('ui.share.failed'))
  if (data.value) data.value.files = (data.value.files ?? []).filter((x) => x.id !== f.id)
}

async function stop() {
  if (!window.confirm(t('ui.share.stopConfirm'))) return
  const r = await call('revoke', { id: m.value.id })
  if (!r.ok) return toast(r.message || t('ui.share.failed'))
  toast(t('ui.share.stopped'))
  share.managing = null
  if (share.viewing?.id === m.value.id) share.viewing = null
  void loadMine()
}
/** 换内容：回到原来那段对话里重新勾选（分享人打开时服务端回 conversation_id；对话要在这台电脑上） */
async function editContent() {
  const conversationId = data.value?.conversation_id
  if (!conversationId || !state.conversations.some((c) => c.id === conversationId)) return toast(t('ui.share.contentElsewhere'))
  share.managing = null
  state.view = 'chat'
  await openConversation(conversationId)
  share.picking = { conversationId, preselect: null, shareId: m.value.id }
}
</script>

<template>
  <div class="scrim" @mousedown.self="share.managing = null">
    <section class="dlg" role="dialog" aria-modal="true" :aria-label="t('ui.share.dialogTitle')">
      <header>
        <button v-if="showSettings" type="button" class="icon" :title="t('ui.share.back')" @click="showSettings = false"><ChevronLeft :size="16" /></button>
        <h2>{{ showSettings ? t('ui.share.settingsTitle') : t('ui.share.dialogTitle') }}</h2>
        <button v-if="!showSettings && canManage" type="button" class="link-btn" @click="showSettings = true">
          <Settings2 :size="14" /> {{ t('ui.share.settingsTitle') }}
        </button>
        <button type="button" class="icon" :title="t('ui.share.close')" @click="share.managing = null"><X :size="16" /></button>
      </header>

      <div v-if="error" class="empty">{{ error }}</div>
      <div v-else-if="!data" class="empty"><Loader2 :size="18" class="spin" /></div>

      <!-- 权限设置 -->
      <div v-else-if="showSettings" class="body">
        <h3>{{ t('ui.share.outsideTitle') }}</h3>
        <label class="check" :class="{ off: !share.outsideAllowed }">
          <input type="checkbox" :checked="data.settings.allow_outside" :disabled="!share.outsideAllowed"
                 @change="setSetting('allow_outside', ($event.target as HTMLInputElement).checked)" />
          {{ t('ui.share.allowOutside') }}
        </label>
        <p v-if="!share.outsideAllowed" class="note">{{ t('ui.share.outsideBlockedByIt') }}</p>
        <label class="check" :class="{ off: !data.settings.allow_outside }">
          <input type="checkbox" :checked="data.settings.outside_managers_only" :disabled="!data.settings.allow_outside"
                 @change="setSetting('outside_managers_only', ($event.target as HTMLInputElement).checked)" />
          {{ t('ui.share.outsideManagersOnly') }}
        </label>
        <h3>{{ t('ui.share.memberAdminTitle') }}</h3>
        <select :value="data.settings.member_admin" @change="setSetting('member_admin', ($event.target as HTMLSelectElement).value)">
          <option value="manager">{{ t('ui.share.memberAdmin.manager') }}</option>
          <option value="reader">{{ t('ui.share.memberAdmin.reader') }}</option>
        </select>
        <p class="note">{{ t('ui.share.memberAdminHint') }}</p>
      </div>

      <div v-else class="body">
        <p class="what">「{{ data.title }}」· {{ t('ui.share.messageCount', { n: data.message_count }) }}</p>

        <template v-if="canMembers">
          <h3>{{ t('ui.share.invite') }}</h3>
          <div class="invite">
            <input v-model="query" type="search" :placeholder="t('ui.share.searchPlaceholder')" @focus="onFocus" />
            <select v-model="role" :disabled="!canManage" :title="t('ui.share.roleOfNew')">
              <option value="reader">{{ t('ui.share.role.reader') }}</option>
              <option v-if="canManage" value="manager">{{ t('ui.share.role.manager') }}</option>
            </select>
          </div>
          <ul v-if="results.length || searching" class="results">
            <li v-if="searching" class="muted"><Loader2 :size="13" class="spin" /></li>
            <li v-for="r in results" :key="r.kind + r.key">
              <component :is="r.kind === 'person' ? User : Building2" :size="14" class="k" />
              <span class="name">{{ r.display }}</span>
              <small>{{ r.kind === 'person' ? r.department || r.account : t('ui.share.wholeDepartment') }}</small>
              <button type="button" class="add" :title="t('ui.share.add')" @click="add(r)"><Plus :size="14" /></button>
            </li>
          </ul>
          <ul class="members">
            <li>
              <User :size="14" class="k" />
              <span class="name">{{ data.owner }}</span>
              <small>{{ data.owner_department }}</small>
              <span class="tag">{{ t('ui.share.role.owner') }}</span>
            </li>
            <li v-for="x in data.members ?? []" :key="x.id">
              <component :is="x.kind === 'person' ? User : Building2" :size="14" class="k" />
              <span class="name">{{ x.display }}</span>
              <select :value="x.role" :disabled="!canManage" @change="setRole(x, ($event.target as HTMLSelectElement).value as 'reader' | 'manager')">
                <option value="reader">{{ t('ui.share.role.reader') }}</option>
                <option value="manager">{{ t('ui.share.role.manager') }}</option>
              </select>
              <button v-if="canManage || x.role === 'reader'" type="button" class="icon" :title="t('ui.share.remove')" @click="remove(x)"><Trash2 :size="13" /></button>
            </li>
          </ul>
        </template>

        <h3>{{ t('ui.share.linkTitle') }}</h3>
        <div class="scope">
          <Link2 :size="15" class="k" />
          <select :value="data.scope" :disabled="!canManage" @change="setScope(($event.target as HTMLSelectElement).value as ShareScope)">
            <option value="invited">{{ t('ui.share.scope.invited') }}</option>
            <option value="department" :disabled="!data.owner_department">{{ t('ui.share.scope.department', { dept: data.owner_department || '—' }) }}</option>
            <option value="company" :disabled="!outsideOk">{{ t('ui.share.scope.company') }}</option>
          </select>
        </div>
        <p class="note">{{ t('ui.share.scopeHint') }}</p>

        <h3>{{ t('ui.share.expiry') }}</h3>
        <div class="scope">
          <Clock :size="15" class="k" />
          <span class="exp" :class="{ expired: data.expired }">{{ expiryLabel }}</span>
          <select v-if="canManage" value="" @change="setExpiry(Number(($event.target as HTMLSelectElement).value)); ($event.target as HTMLSelectElement).value = ''">
            <option value="" disabled>{{ t('ui.share.changeExpiry') }}</option>
            <option v-for="d in [0, 1, 7, 30, 90]" :key="d" :value="d">{{ d ? t('ui.share.expiryDays', { n: d }) : t('ui.share.expiryNever') }}</option>
          </select>
        </div>

        <template v-if="data.files?.length">
          <h3>{{ t('ui.share.files', { n: data.files.length }) }}</h3>
          <ul class="members">
            <li v-for="f in data.files" :key="f.id">
              <FileText :size="14" class="k" />
              <span class="name">{{ f.name }}</span>
              <small>{{ formatSize(f.size) }}</small>
              <button v-if="data.role === 'owner'" type="button" class="icon" :title="t('ui.share.remove')" @click="removeFile(f)"><Trash2 :size="13" /></button>
            </li>
          </ul>
        </template>
      </div>

      <footer v-if="data && !showSettings">
        <button type="button" class="btn primary" @click="copyLink(m.link)"><Copy :size="14" /> {{ t('ui.share.copyLink') }}</button>
        <button v-if="data.role === 'owner'" type="button" class="btn" @click="editContent">{{ t('ui.share.editContent') }}</button>
        <button v-if="canManage" type="button" class="btn danger-text" @click="stop">{{ t('ui.share.stop') }}</button>
      </footer>
    </section>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 61;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 40px 24px;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
}
.dlg {
  display: flex;
  flex-direction: column;
  width: min(520px, 100%);
  max-height: min(640px, 100%);
  overflow: hidden;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
header {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 14px 16px;
  border-bottom: 1px solid var(--line);
}
h2 {
  margin: 0;
  margin-right: auto;
  font-size: var(--t-lg);
  font-weight: 600;
}
h3 {
  margin: 14px 0 8px;
  font-size: var(--t-sm);
  font-weight: 600;
}
.body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 4px 16px 12px;
}
.what {
  margin: 10px 0 0;
  color: var(--ink-soft);
  font-size: var(--t-sm);
}
.icon,
.link-btn,
.add {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  border: 0;
  background: none;
  color: var(--ink-soft);
  cursor: pointer;
  font-size: var(--t-sm);
}
.link-btn:hover,
.icon:hover,
.add:hover {
  color: var(--indigo);
}
.invite,
.scope {
  display: flex;
  align-items: center;
  gap: 8px;
}
.invite input {
  flex: 1;
  min-width: 0;
}
input[type='search'],
select {
  height: 32px;
  padding: 0 8px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--paper);
  color: var(--ink);
  font: inherit;
  font-size: var(--t-sm);
}
.scope select {
  flex: 1;
}
.exp {
  flex: 1;
  font-size: var(--t-sm);
}
.exp.expired {
  color: var(--red, #c4362d);
}
.results,
.members {
  margin: 6px 0 0;
  padding: 0;
  list-style: none;
}
.results {
  max-height: 180px;
  overflow: auto;
  border: 1px solid var(--line);
  border-radius: 8px;
}
.results li,
.members li {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 8px;
  font-size: var(--t-sm);
}
.results li + li {
  border-top: 1px solid var(--line);
}
.members li {
  border-radius: 8px;
}
.members li:hover {
  background: var(--paper);
}
.name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
small {
  flex: 1;
  min-width: 0;
  color: var(--ink-faint);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.members select {
  margin-left: auto;
  height: 26px;
}
.tag {
  margin-left: auto;
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: var(--t-xs);
}
.k {
  flex: none;
  color: var(--ink-faint);
}
.muted {
  color: var(--ink-faint);
}
.check {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 6px 0;
  font-size: var(--t-sm);
}
.check.off {
  color: var(--ink-faint);
}
.note {
  margin: 6px 0 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  line-height: 1.5;
}
.empty {
  display: grid;
  place-items: center;
  min-height: 160px;
  padding: 16px;
  color: var(--ink-soft);
}
footer {
  display: flex;
  gap: 8px;
  padding: 12px 16px;
  border-top: 1px solid var(--line);
}
footer .danger-text {
  margin-left: auto;
  color: var(--danger, #c4362d);
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
</style>
