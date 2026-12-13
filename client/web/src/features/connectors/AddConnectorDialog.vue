<script setup lang="ts">
/**
 * 添加 / 修改自己的连接器（docs/user-connectors.md）。两种来源：
 * - 在 MCP 官方目录里搜（服务端代查，只列在线服务），选中后填进表单；
 * - 自己填网址。
 * 密钥不在这里填：表单只生成 ${API_KEY} 这样的占位符，值在连接时填、只存在这台电脑上。
 */
import { computed, onMounted, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Globe, KeyRound, Link2, Loader2, Plus, Search, ShieldCheck, TriangleAlert, X } from '@lucide/vue'
import { bridge } from '../../bridge'
import VendorIcon from '../../components/VendorIcon.vue'
import type { McpRegistryItem, UserConnector, UserConnectorInput } from '../../types'
import { myConnectors, saveMyConnector } from './store'

const props = defineProps<{ editing?: UserConnector | null; categories: string[] }>()
const emit = defineEmits<{ close: []; saved: [id: string] }>()
const { t } = useI18n()

type AuthMode = 'none' | 'key' | 'oauth' | 'custom'

const tab = ref<'search' | 'form'>(props.editing ? 'form' : 'search')
const form = reactive({
  name: '',
  url: '',
  description: '',
  category: '',
  homepage: '',
  icon: '',
  transport: 'auto' as 'auto' | 'http' | 'sse',
  auth: 'none' as AuthMode,
  keyHeader: 'Authorization',
  keyPrefix: 'Bearer',
  source: 'manual',
  registryName: '',
})
/** 从目录带来的请求头和填写项（「其他方式」时原样保留） */
let custom: Pick<UserConnectorInput, 'headers' | 'fields' | 'auth'> = { headers: {}, fields: [], auth: 'none' }
const error = ref('')
const saving = ref(false)

const KEY_HEADER = /^(?:(Bearer|Token|Basic|Bot)\s+)?\$\{API_KEY\}$/

/** 把已有的配置拆回表单（判断成「不用登录 / 一个 API Key / 浏览器登录 / 其他」） */
function fill(c: UserConnectorInput) {
  form.name = c.name
  form.url = c.url
  form.description = c.description ?? ''
  form.category = c.category ?? ''
  form.homepage = c.homepage ?? ''
  form.icon = c.icon ?? ''
  form.transport = c.transport === 'sse' ? 'sse' : 'http'
  form.source = c.source ?? 'manual'
  form.registryName = c.registryName ?? ''
  custom = { headers: { ...c.headers }, fields: [...c.fields], auth: c.auth }
  const headers = Object.entries(c.headers ?? {})
  if (!c.fields.length && !headers.length) {
    form.auth = c.auth === 'oauth' ? 'oauth' : 'none'
  } else if (c.fields.length === 1 && c.fields[0].key === 'API_KEY' && headers.length === 1 && KEY_HEADER.test(headers[0][1])) {
    form.auth = 'key'
    form.keyHeader = headers[0][0]
    form.keyPrefix = KEY_HEADER.exec(headers[0][1])?.[1] ?? ''
  } else {
    form.auth = 'custom'
  }
}

onMounted(() => {
  if (props.editing) fill(props.editing)
  else void search()
})

const detectedTransport = computed(() => (form.transport !== 'auto' ? form.transport : /\/sse\/?(\?|$)/i.test(form.url.trim()) ? 'sse' : 'http'))
const urlOk = computed(() => /^https?:\/\/[^\s/]+/i.test(form.url.trim()))
const canSave = computed(() => !!form.name.trim() && urlOk.value && !saving.value)
const customKeys = computed(() => custom.fields.map((f) => f.label || f.key))

function build(): UserConnectorInput {
  const base = {
    name: form.name.trim(),
    url: form.url.trim(),
    description: form.description.trim(),
    category: form.category.trim(),
    homepage: form.homepage.trim(),
    icon: form.icon,
    transport: detectedTransport.value,
    source: form.source,
    registryName: form.registryName,
  }
  if (form.auth === 'key') {
    const header = form.keyHeader.trim() || 'Authorization'
    const prefix = form.keyPrefix.trim()
    return {
      ...base,
      auth: 'fields',
      headers: { [header]: `${prefix ? prefix + ' ' : ''}\${API_KEY}` },
      fields: [{ key: 'API_KEY', label: 'API Key', secret: true, required: true }],
    }
  }
  if (form.auth === 'custom') return { ...base, ...custom }
  return { ...base, auth: form.auth, headers: {}, fields: [] }
}

async function save() {
  if (!canSave.value) return
  saving.value = true
  error.value = ''
  try {
    const id = await saveMyConnector(build(), props.editing?.id)
    emit('saved', id)
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e)
  } finally {
    saving.value = false
  }
}

// ---------- 搜索 MCP 官方目录 ----------
const query = ref('')
const results = ref<McpRegistryItem[]>([])
const searching = ref(false)
const searchError = ref('')
const picking = ref('')
let seq = 0

async function search() {
  const mine = ++seq
  searching.value = true
  searchError.value = ''
  try {
    const r = await bridge.searchMcpRegistry(query.value.trim())
    if (mine === seq) results.value = r
  } catch (e) {
    if (mine === seq) {
      results.value = []
      searchError.value = e instanceof Error ? e.message : String(e)
    }
  } finally {
    if (mine === seq) searching.value = false
  }
}

async function pick(item: McpRegistryItem) {
  picking.value = item.name
  searchError.value = ''
  try {
    const draft = await bridge.mcpRegistryDraft(item.name)
    fill({ ...draft, icon: draft.icon || item.icon })
    tab.value = 'form'
  } catch (e) {
    searchError.value = e instanceof Error ? e.message : String(e)
  } finally {
    picking.value = ''
  }
}

function manual() {
  fill({ name: '', url: '', transport: 'http', headers: {}, fields: [], auth: 'none', source: 'manual' })
  form.transport = 'auto'
  tab.value = 'form'
}

const full = computed(() => !props.editing && myConnectors.max > 0 && myConnectors.items.length >= myConnectors.max)
</script>

<template>
  <div class="scrim" @mousedown.self="emit('close')">
    <div class="dialog" role="dialog" aria-modal="true" :aria-label="editing ? t('ui.mcp.custom.editTitle') : t('ui.mcp.custom.addTitle')">
      <header class="head">
        <div>
          <h2>{{ editing ? t('ui.mcp.custom.editTitle') : t('ui.mcp.custom.addTitle') }}</h2>
          <p>{{ t('ui.mcp.custom.addHint') }}</p>
        </div>
        <button type="button" class="icon-btn" :aria-label="t('settings.close')" @click="emit('close')"><X :size="18" /></button>
      </header>

      <nav v-if="!editing" class="tabs" role="tablist">
        <button type="button" role="tab" :class="{ on: tab === 'search' }" :aria-selected="tab === 'search'" @click="tab = 'search'">
          <Search :size="14" /> {{ t('ui.mcp.custom.tabSearch') }}
        </button>
        <button type="button" role="tab" :class="{ on: tab === 'form' }" :aria-selected="tab === 'form'" @click="tab === 'form' || manual()">
          <Link2 :size="14" /> {{ t('ui.mcp.custom.tabUrl') }}
        </button>
      </nav>

      <p v-if="full" class="warn"><TriangleAlert :size="14" /> {{ t('ui.mcp.custom.full', { n: myConnectors.max }) }}</p>

      <!-- 搜索 -->
      <section v-if="tab === 'search'" class="body">
        <form class="searchbar" @submit.prevent="search">
          <Search :size="15" />
          <input v-model="query" type="search" :placeholder="t('ui.mcp.custom.searchPlaceholder')" />
          <button type="submit" class="btn primary sm" :disabled="searching">{{ t('ui.mcp.custom.searchBtn') }}</button>
        </form>
        <p class="note"><Globe :size="13" /> {{ t('ui.mcp.custom.registryNote') }}</p>
        <p v-if="searchError" class="error"><TriangleAlert :size="14" /> {{ searchError }}</p>
        <div v-if="searching" class="loading"><Loader2 :size="18" class="spin" /> {{ t('ui.mcp.custom.searching') }}</div>
        <div v-else-if="!results.length && !searchError" class="empty">
          <p>{{ t('ui.mcp.custom.noResults') }}</p>
          <button type="button" class="btn" @click="manual"><Link2 :size="14" /> {{ t('ui.mcp.custom.tabUrl') }}</button>
        </div>
        <ul v-else class="results">
          <li v-for="r in results" :key="r.name">
            <VendorIcon :icon="r.icon" :name="r.title" :id="r.name" :size="40" />
            <div class="r-body">
              <strong>{{ r.title }}</strong>
              <code>{{ r.name }}</code>
              <small>{{ r.description }}</small>
            </div>
            <span v-if="r.needsKey" class="tag"><KeyRound :size="12" /> {{ t('ui.mcp.custom.needsKey') }}</span>
            <button type="button" class="btn sm" :disabled="!!picking || full" @click="pick(r)">
              <Loader2 v-if="picking === r.name" :size="13" class="spin" />
              <Plus v-else :size="13" />
              {{ t('ui.mcp.custom.pick') }}
            </button>
          </li>
        </ul>
      </section>

      <!-- 表单 -->
      <form v-else class="body form" @submit.prevent="save">
        <label>
          <span>{{ t('ui.mcp.custom.name') }}<em>*</em></span>
          <input v-model="form.name" maxlength="100" :placeholder="t('ui.mcp.custom.namePlaceholder')" />
        </label>
        <label>
          <span>{{ t('ui.mcp.custom.url') }}<em>*</em></span>
          <input v-model="form.url" maxlength="1000" placeholder="https://mcp.example.com/mcp" spellcheck="false" />
          <small v-if="form.url && !urlOk" class="bad">{{ t('ui.mcp.custom.urlBad') }}</small>
          <small v-else class="help">{{ t('ui.mcp.custom.urlHelp') }}</small>
        </label>
        <div class="row2">
          <label>
            <span>{{ t('ui.mcp.custom.category') }}</span>
            <input v-model="form.category" maxlength="50" list="flyknit-mcp-categories" :placeholder="t('ui.mcp.custom.categoryPlaceholder')" />
            <datalist id="flyknit-mcp-categories">
              <option v-for="c in categories" :key="c" :value="c" />
            </datalist>
          </label>
          <label>
            <span>{{ t('ui.mcp.custom.transport') }}</span>
            <select v-model="form.transport">
              <option value="auto">{{ t('ui.mcp.custom.transportAuto', { kind: detectedTransport === 'sse' ? 'SSE' : 'HTTP' }) }}</option>
              <option value="http">Streamable HTTP</option>
              <option value="sse">SSE</option>
            </select>
          </label>
        </div>
        <label>
          <span>{{ t('ui.mcp.custom.description') }}</span>
          <input v-model="form.description" maxlength="300" :placeholder="t('ui.mcp.custom.descriptionPlaceholder')" />
        </label>

        <fieldset class="auth">
          <legend>{{ t('ui.mcp.custom.auth') }}</legend>
          <label class="radio"><input v-model="form.auth" type="radio" value="none" /> {{ t('ui.mcp.custom.authNone') }}</label>
          <label class="radio"><input v-model="form.auth" type="radio" value="key" /> {{ t('ui.mcp.custom.authKey') }}</label>
          <label class="radio"><input v-model="form.auth" type="radio" value="oauth" /> {{ t('ui.mcp.custom.authOauth') }}</label>
          <label v-if="custom.fields.length || Object.keys(custom.headers).length" class="radio">
            <input v-model="form.auth" type="radio" value="custom" /> {{ t('ui.mcp.custom.authCustom') }}
          </label>
          <div v-if="form.auth === 'key'" class="row2 sub">
            <label>
              <span>{{ t('ui.mcp.custom.keyHeader') }}</span>
              <input v-model="form.keyHeader" maxlength="64" placeholder="Authorization" spellcheck="false" />
            </label>
            <label>
              <span>{{ t('ui.mcp.custom.keyPrefix') }}</span>
              <input v-model="form.keyPrefix" maxlength="20" placeholder="Bearer" spellcheck="false" />
            </label>
          </div>
          <p v-if="form.auth === 'custom'" class="help">{{ t('ui.mcp.custom.authCustomHint', { keys: customKeys.join('、') || '—' }) }}</p>
          <p v-if="form.auth === 'oauth'" class="help">{{ t('ui.mcp.custom.authOauthHint') }}</p>
          <p class="safe"><ShieldCheck :size="13" /> {{ t('ui.mcp.custom.keySafe') }}</p>
        </fieldset>

        <p class="note"><TriangleAlert :size="13" /> {{ t('ui.mcp.custom.risk') }}</p>
        <p v-if="error" class="error"><TriangleAlert :size="14" /> {{ error }}</p>

        <footer class="foot">
          <button v-if="!editing" type="button" class="btn ghost" @click="tab = 'search'">{{ t('ui.mcp.custom.back') }}</button>
          <span class="spacer" />
          <button type="button" class="btn" @click="emit('close')">{{ t('ui.mcp.cancel') }}</button>
          <button type="submit" class="btn primary" :disabled="!canSave || full">
            <Loader2 v-if="saving" :size="14" class="spin" />
            {{ editing ? t('ui.mcp.custom.saveEdit') : t('ui.mcp.custom.save') }}
          </button>
        </footer>
      </form>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 70;
  display: grid;
  place-items: center;
  padding: 16px;
  background: color-mix(in srgb, var(--ink) 22%, transparent);
}
.dialog {
  display: flex;
  flex-direction: column;
  width: min(640px, 100%);
  max-height: min(760px, calc(100vh - 32px));
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: 0 24px 60px -20px color-mix(in srgb, var(--ink) 40%, transparent);
  overflow: hidden;
}
.head {
  display: flex;
  align-items: flex-start;
  gap: 12px;
  padding: 20px 22px 12px;
}
.head > div {
  flex: 1;
  min-width: 0;
}
h2 {
  margin: 0 0 4px;
  font-size: calc(18px * var(--font-scale));
  font-weight: 700;
}
.head p {
  margin: 0;
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
  line-height: 1.55;
}
.icon-btn {
  display: grid;
  place-items: center;
  width: 30px;
  height: 30px;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--ink-soft);
  cursor: pointer;
}
.icon-btn:hover {
  background: color-mix(in srgb, var(--ink) 7%, transparent);
}
.tabs {
  display: flex;
  gap: 4px;
  padding: 0 22px;
  border-bottom: 1px solid var(--line);
}
.tabs button {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 9px 12px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--ink-soft);
  font-size: calc(13.5px * var(--font-scale));
  cursor: pointer;
}
.tabs button.on {
  border-bottom-color: var(--indigo);
  color: var(--indigo);
  font-weight: 600;
}
.body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 16px 22px 18px;
}
.searchbar {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 4px 4px 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--loom);
  color: var(--ink-faint);
}
.searchbar input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: 0;
  background: transparent;
  color: var(--ink);
  font-size: calc(13.5px * var(--font-scale));
}
.searchbar:focus-within {
  border-color: var(--indigo);
}
.note,
.safe,
.help {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  margin: 8px 0 0;
  color: var(--ink-faint);
  font-size: calc(12px * var(--font-scale));
  line-height: 1.55;
}
.note :deep(svg),
.safe :deep(svg) {
  flex: none;
  margin-top: 2px;
}
.safe {
  color: var(--thread);
}
.error,
.warn {
  display: flex;
  align-items: flex-start;
  gap: 6px;
  margin: 10px 0 0;
  padding: 8px 10px;
  border-radius: 8px;
  background: color-mix(in srgb, var(--red) 9%, transparent);
  color: var(--red);
  font-size: calc(12.5px * var(--font-scale));
  line-height: 1.5;
}
.warn {
  margin: 10px 22px 0;
  background: color-mix(in srgb, #f08c1a 12%, transparent);
  color: #b45f06;
}
.loading,
.empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 10px;
  padding: 36px 0;
  color: var(--ink-faint);
  font-size: calc(13px * var(--font-scale));
}
.loading {
  flex-direction: row;
  justify-content: center;
}
.empty p {
  margin: 0;
}
.results {
  display: flex;
  flex-direction: column;
  gap: 8px;
  margin: 12px 0 0;
  padding: 0;
  list-style: none;
}
.results li {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--cloth);
}
.results li:hover {
  border-color: color-mix(in srgb, var(--indigo) 40%, var(--line));
}
.r-body {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.r-body strong {
  font-size: calc(14px * var(--font-scale));
}
.r-body code {
  overflow: hidden;
  color: var(--ink-faint);
  font-size: calc(11.5px * var(--font-scale));
  white-space: nowrap;
  text-overflow: ellipsis;
}
.r-body small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-soft);
  font-size: calc(12.5px * var(--font-scale));
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
}
.tag {
  flex: none;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 8px;
  border-radius: 999px;
  background: color-mix(in srgb, #f08c1a 12%, transparent);
  color: #b45f06;
  font-size: calc(11.5px * var(--font-scale));
  white-space: nowrap;
}
.form label {
  display: flex;
  flex-direction: column;
  gap: 5px;
  margin-bottom: 12px;
  font-size: calc(13px * var(--font-scale));
}
.form label > span {
  color: var(--ink-soft);
  font-weight: 550;
}
.form label em {
  margin-left: 2px;
  color: var(--red);
  font-style: normal;
}
.form input:not([type='radio']),
.form select {
  height: 36px;
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
  font-size: calc(13.5px * var(--font-scale));
  outline: 0;
}
.form input:focus,
.form select:focus {
  border-color: var(--indigo);
  box-shadow: 0 0 0 3px var(--indigo-wash);
}
.form small.bad {
  color: var(--red);
  font-size: calc(12px * var(--font-scale));
}
.form small.help {
  margin: 0;
  color: var(--ink-faint);
  font-size: calc(12px * var(--font-scale));
}
.row2 {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 12px;
}
.auth {
  margin: 4px 0 12px;
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--loom);
}
.auth legend {
  padding: 0 4px;
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
  font-weight: 550;
}
.form .radio {
  flex-direction: row;
  align-items: center;
  gap: 8px;
  margin: 0 0 6px;
  color: var(--ink);
  font-weight: 400;
  cursor: pointer;
}
.auth .sub {
  margin-top: 8px;
}
.auth .sub label {
  margin-bottom: 0;
}
.foot {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 16px;
}
.spacer {
  flex: 1;
}
.btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 34px;
  padding: 0 14px;
  border: 1px solid var(--line);
  border-radius: 9px;
  background: var(--cloth);
  color: var(--ink);
  font-size: calc(13px * var(--font-scale));
  cursor: pointer;
  white-space: nowrap;
}
.btn:hover:not(:disabled) {
  border-color: color-mix(in srgb, var(--indigo) 45%, var(--line));
  color: var(--indigo);
}
.btn.sm {
  height: 30px;
  padding: 0 11px;
}
.btn.primary {
  border-color: var(--indigo);
  background: var(--indigo);
  color: #fff;
}
.btn.primary:hover:not(:disabled) {
  background: var(--action-hover, var(--indigo));
  color: #fff;
}
.btn.ghost {
  border-color: transparent;
  background: transparent;
  color: var(--ink-soft);
}
.btn:disabled {
  opacity: 0.55;
  cursor: default;
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
@media (max-width: 560px) {
  .row2 {
    grid-template-columns: 1fr;
  }
  .results li {
    flex-wrap: wrap;
  }
}
</style>
