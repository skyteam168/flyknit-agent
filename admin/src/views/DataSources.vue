<script setup lang="ts">
/**
 * 业务数据库（docs/data-sources.md）：IT 登记 ERP / MES / WMS 的只读库，员工端多一个 MCP 连接器 db-<标识>，
 * AI 能查名单里的表 / 视图。查询在服务端执行：地址、账号、密码不下发；每条 SQL 先过只读检查，再在只读事务里跑，
 * 有行数、时间、次数上限，全部记审计。总开关默认关；范围在服务端执行。
 */
import { onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Connection, Plus, Refresh } from '@element-plus/icons-vue'
import { api } from '@/api'
import { del, get, post, put } from '@/api/http'
import type { Department, Device } from '@/api/types'

type Kind = 'postgres' | 'mysql' | 'sqlserver'
interface Source {
  id: string
  name: string
  description: string
  detail: string
  kind: Kind
  host: string
  port: number
  database: string
  username: string
  has_password: boolean
  default_schema: string
  allowed_objects: string[]
  max_rows: number
  timeout_seconds: number
  use_tls: boolean
  examples: string[]
  enabled: boolean
  scope_departments: string[]
  scope_devices: number[]
  vendor_id: string
  updated_at: string | null
}
interface TestResult { ok: boolean; error?: string; objects: { name: string; type: string }[]; missing: string[] }

const BASE = '/data-sources'
const KINDS: { value: Kind; label: string; port: number; schema: string }[] = [
  { value: 'postgres', label: 'PostgreSQL', port: 5432, schema: 'public' },
  { value: 'mysql', label: 'MySQL / MariaDB', port: 3306, schema: '（数据库名）' },
  { value: 'sqlserver', label: 'SQL Server', port: 1433, schema: 'dbo' },
]
const kindOf = (k: Kind) => KINDS.find((x) => x.value === k)!

const enabled = ref(false)
const sources = ref<Source[]>([])
const departments = ref<Department[]>([])
const devices = ref<Device[]>([])
const loading = ref(false)
const tests = ref<Record<string, TestResult & { running?: boolean }>>({})

async function load() {
  loading.value = true
  try {
    const [s, list, d, v] = await Promise.all([
      get<{ enabled: boolean }>(`${BASE}/settings`), get<Source[]>(BASE), api.departments(), api.devices(),
    ])
    enabled.value = s.enabled
    sources.value = list
    departments.value = d
    devices.value = v
  } finally {
    loading.value = false
  }
}
onMounted(load)

async function toggle(v: string | number | boolean) {
  const on = Boolean(v)
  if (on) {
    await ElMessageBox.confirm(
      '打开后，范围内的电脑会多出「业务数据库」连接器，AI 能查这里登记的表和视图（只读，每次查询都记审计）。请确认用的是只读账号。',
      '打开业务数据库', { type: 'warning' },
    )
  }
  enabled.value = (await put<{ enabled: boolean }>(`${BASE}/settings`, { enabled: on })).enabled
  ElMessage.success(on ? '已打开，员工端几秒内同步' : '已关闭，员工端的数据库连接器会断开')
}

function scopeText(s: Source) {
  const parts = []
  if (s.scope_departments.length) parts.push(s.scope_departments.join('、'))
  if (s.scope_devices.length) parts.push(`${s.scope_devices.length} 台电脑`)
  return parts.length ? parts.join(' + ') : '全公司'
}
function deviceLabel(d: Device) {
  const who = d.owner || d.user_name
  return `${d.machine_name}${who ? ' · ' + who : ''}${d.department ? ' · ' + d.department : ''}`
}

async function test(s: Source) {
  tests.value[s.id] = { ok: false, objects: [], missing: [], running: true }
  try {
    tests.value[s.id] = await post<TestResult>(`${BASE}/${s.id}/test`, {})
  } catch {
    delete tests.value[s.id]
  }
}

// ---------- 编辑 ----------
type Form = Omit<Source, 'allowed_objects' | 'examples'> & { isNew: boolean; password: string; objectsText: string; examplesText: string }
const form = ref<Form | null>(null)
const saving = ref(false)
function openNew() {
  form.value = {
    id: '', name: '', description: '', detail: '', kind: 'postgres', host: '', port: 0, database: '', username: '', has_password: false,
    default_schema: '', max_rows: 200, timeout_seconds: 15, use_tls: false, enabled: true, scope_departments: [], scope_devices: [],
    vendor_id: '', updated_at: null, isNew: true, password: '', objectsText: '', examplesText: '',
  }
}
function openEdit(s: Source) {
  const copy = JSON.parse(JSON.stringify(s)) as Source
  form.value = { ...copy, isNew: false, password: '', objectsText: copy.allowed_objects.join('\n'), examplesText: copy.examples.join('\n') }
}
const lines = (t: string) => t.split(/[\n,，]+/).map((x) => x.trim()).filter(Boolean)
async function save() {
  const f = form.value
  if (!f) return
  if (!f.name.trim()) return ElMessage.warning('请填写名称')
  const body = {
    id: f.id.trim(), name: f.name, description: f.description, detail: f.detail, kind: f.kind, host: f.host, port: f.port || 0,
    database: f.database, username: f.username, password: f.password, default_schema: f.default_schema,
    allowed_objects: lines(f.objectsText), max_rows: f.max_rows, timeout_seconds: f.timeout_seconds, use_tls: f.use_tls,
    examples: f.examplesText.split('\n').map((x) => x.trim()).filter(Boolean), enabled: f.enabled,
    scope_departments: f.scope_departments, scope_devices: f.scope_devices,
  }
  saving.value = true
  try {
    const saved = f.isNew ? await post<Source>(BASE, body) : await put<Source>(`${BASE}/${f.id}`, body)
    ElMessage.success('已保存')
    form.value = null
    await load()
    void test(saved)
  } finally {
    saving.value = false
  }
}
async function remove(s: Source) {
  await ElMessageBox.confirm(`删除「${s.name}」？员工端的连接器 ${s.vendor_id} 会断开，审计记录保留。`, '删除数据源', { type: 'warning' })
  await del(`${BASE}/${s.id}`)
  void load()
}
</script>

<template>
  <div class="page">
    <div class="head">
      <div>
        <h2>业务数据库</h2>
        <p class="sub">登记 ERP / MES / WMS 等系统的只读库，员工办事时 AI 能直接查名单里的表和视图（库存、订单、产量…）。
          查询在服务端执行，数据库地址和密码不会到员工电脑；只能 SELECT，每次查询都记进审计日志。</p>
      </div>
      <div class="actions">
        <el-button :icon="Refresh" @click="load">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openNew">登记数据库</el-button>
      </div>
    </div>

    <el-card shadow="never" class="switch">
      <div class="switch-row">
        <el-switch :model-value="enabled" @change="toggle" />
        <div>
          <b>{{ enabled ? '已打开' : '已关闭（默认）' }}</b>
          <p class="muted">打开后范围内的电脑在「连接器」里多出这些数据库，员工点连接就能用；关着时员工端看不到，查询接口一律拒绝。</p>
        </div>
      </div>
    </el-card>

    <el-alert type="warning" :closable="false" show-icon class="tip"
              title="请务必用只读账号，并且只把需要的字段做成视图再列进名单。"
              description="服务端会拦住非 SELECT 语句、名单外的表和危险函数，并在只读事务里执行；只读账号是最后一道防线。工资、身份证等敏感字段不要放进视图。" />

    <p v-if="!loading && !sources.length" class="empty">还没有登记数据库。</p>
    <el-table v-else v-loading="loading" :data="sources" row-key="id">
      <el-table-column label="名称" min-width="200">
        <template #default="{ row }">
          <a class="title" @click="openEdit(row as Source)">{{ row.name }}</a>
          <el-tag v-if="!row.enabled" size="small" type="info" class="ml">停用</el-tag>
          <p class="muted">{{ row.description || '没有说明' }}</p>
        </template>
      </el-table-column>
      <el-table-column label="连接器" width="140"><template #default="{ row }"><code>{{ row.vendor_id }}</code></template></el-table-column>
      <el-table-column label="数据库" min-width="220">
        <template #default="{ row }">
          <span>{{ kindOf(row.kind as Kind).label }}</span>
          <p class="muted">{{ row.username }}@{{ row.host }}{{ row.port ? ':' + row.port : '' }}/{{ row.database }}</p>
        </template>
      </el-table-column>
      <el-table-column label="可查的表 / 视图" min-width="200">
        <template #default="{ row }">
          <span class="muted">{{ row.allowed_objects.slice(0, 4).join('、') }}{{ row.allowed_objects.length > 4 ? ` 等 ${row.allowed_objects.length} 个` : '' }}</span>
        </template>
      </el-table-column>
      <el-table-column label="范围" width="140"><template #default="{ row }">{{ scopeText(row as Source) }}</template></el-table-column>
      <el-table-column label="连接测试" min-width="200">
        <template #default="{ row }">
          <template v-if="tests[row.id]">
            <span v-if="tests[row.id].running" class="muted">正在连接…</span>
            <span v-else-if="tests[row.id].ok" class="ok">能连上，找到 {{ tests[row.id].objects.length }} 个表 / 视图</span>
            <span v-else class="bad">{{ tests[row.id].error }}</span>
            <p v-if="tests[row.id].missing?.length" class="bad">名单里没找到：{{ tests[row.id].missing.join('、') }}</p>
          </template>
        </template>
      </el-table-column>
      <el-table-column label="" width="200" fixed="right">
        <template #default="{ row }">
          <el-button link type="primary" :icon="Connection" @click="test(row as Source)">测试</el-button>
          <el-button link type="primary" @click="openEdit(row as Source)">编辑</el-button>
          <el-button link type="danger" @click="remove(row as Source)">删除</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-drawer :model-value="!!form" :title="form?.isNew ? '登记数据库' : `编辑：${form?.name}`" size="680px" @close="form = null">
      <el-form v-if="form" label-width="110px">
        <el-form-item label="标识" required>
          <el-input v-model="form.id" :disabled="!form.isNew" maxlength="31" placeholder="erp-report" />
          <span class="hint">小写字母、数字和 -。员工端的连接器叫 db-{{ form.id || '标识' }}，保存后不能改。</span>
        </el-form-item>
        <el-form-item label="名称" required><el-input v-model="form.name" maxlength="100" placeholder="ERP 报表库" /></el-form-item>
        <el-form-item label="说明"><el-input v-model="form.description" maxlength="300" placeholder="一句话：里面有什么数据，什么时候查它" /></el-form-item>

        <el-form-item label="数据库类型">
          <el-radio-group v-model="form.kind">
            <el-radio-button v-for="k in KINDS" :key="k.value" :value="k.value">{{ k.label }}</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="地址" required>
          <div class="row">
            <el-input v-model="form.host" placeholder="10.0.0.12 或 erp-db.corp.local" style="flex: 1" />
            <el-input-number :model-value="form.port || undefined" @update:model-value="(v?: number) => (form!.port = v ?? 0)" :min="0" :max="65535" :controls="false" :placeholder="String(kindOf(form.kind).port)" style="width: 110px" />
          </div>
          <span class="hint">端口不填用默认的 {{ kindOf(form.kind).port }}。地址是服务端去连的，员工电脑不需要能访问它。</span>
        </el-form-item>
        <el-form-item label="数据库名" required><el-input v-model="form.database" maxlength="128" /></el-form-item>
        <el-form-item label="只读账号" required><el-input v-model="form.username" maxlength="128" autocomplete="off" /></el-form-item>
        <el-form-item label="密码">
          <el-input v-model="form.password" type="password" show-password autocomplete="new-password"
                    :placeholder="form.has_password ? '已保存（不显示）；不改就留空' : '加密保存在服务端，不会下发'" />
        </el-form-item>
        <el-form-item label="加密连接"><el-switch v-model="form.use_tls" /><span class="hint inline">数据库开了 TLS 就打开</span></el-form-item>

        <el-form-item label="可查的表 / 视图" required>
          <el-input v-model="form.objectsText" type="textarea" :rows="5"
                    placeholder="每行一个：v_inventory、sales.v_orders，或者 report.*（整个 schema）" />
          <span class="hint">只有这里列出的能查，JOIN、子查询里出现名单外的表会被拒。建议先建只含需要字段的视图。</span>
        </el-form-item>
        <el-form-item label="默认 schema">
          <el-input v-model="form.default_schema" maxlength="128" :placeholder="`不填用 ${kindOf(form.kind).schema}`" />
        </el-form-item>
        <el-form-item label="数据说明">
          <el-input v-model="form.detail" type="textarea" :rows="6" maxlength="20000" show-word-limit
                    placeholder="写给 AI 看：每个视图是什么、关键字段含义、单位、状态码对照。比如：v_inventory 是各仓库存，qty 单位是双；status 1=在库 2=冻结。" />
        </el-form-item>
        <el-form-item label="示例查询">
          <el-input v-model="form.examplesText" type="textarea" :rows="3"
                    placeholder="每行一条，最多 8 条，给 AI 参考写法。比如：select sku, sum(qty) from v_inventory group by sku" />
        </el-form-item>
        <el-form-item label="上限">
          <div class="row">
            <span>每次最多</span><el-input-number v-model="form.max_rows" :min="1" :max="1000" /><span>行，</span>
            <span>超时</span><el-input-number v-model="form.timeout_seconds" :min="1" :max="120" /><span>秒</span>
          </div>
          <span class="hint">另外每台电脑每个数据库每分钟最多查 30 次。</span>
        </el-form-item>

        <el-form-item label="使用部门">
          <el-select v-model="form.scope_departments" multiple filterable placeholder="不选 = 不按部门限制" style="width: 100%">
            <el-option v-for="d in departments" :key="d.id" :label="`${d.name}（${d.devices} 台）`" :value="d.name" />
          </el-select>
        </el-form-item>
        <el-form-item label="指定电脑">
          <el-select v-model="form.scope_devices" multiple filterable placeholder="可选；部门和电脑都不选 = 全公司" style="width: 100%">
            <el-option v-for="d in devices" :key="d.id" :label="deviceLabel(d)" :value="d.id" />
          </el-select>
        </el-form-item>
        <el-form-item label="启用"><el-switch v-model="form.enabled" /></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="form = null">取消</el-button>
        <el-button type="primary" :loading="saving" @click="save">保存并测试连接</el-button>
      </template>
    </el-drawer>
  </div>
</template>

<style scoped>
.head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 16px;
  margin-bottom: 12px;
}
.head h2 {
  margin: 0 0 4px;
}
.actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.sub,
.muted,
.empty,
.hint {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.hint {
  width: 100%;
}
.hint.inline {
  width: auto;
  margin-left: 8px;
}
.switch,
.tip {
  margin-bottom: 12px;
}
.switch-row {
  display: flex;
  align-items: flex-start;
  gap: 12px;
}
.title {
  color: var(--el-color-primary);
  font-weight: 600;
  cursor: pointer;
}
.ml {
  margin-left: 6px;
}
.ok {
  color: var(--el-color-success);
}
.bad {
  margin: 0;
  color: var(--el-color-danger);
  font-size: 12px;
}
.row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  width: 100%;
}
</style>
