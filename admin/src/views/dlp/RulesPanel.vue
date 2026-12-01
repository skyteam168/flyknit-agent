<script setup lang="ts">
/**
 * 检测规则（敏感保护）：系统预置 = gitleaks 的密钥规则（命中就隐藏，只能开关）；企业规则 = IT 自己加的（正则 + 关键词 + 熵值，
 * 可以直接贴 gitleaks 格式的 TOML），命中后「隐藏」或「换成代号」（[合约号_1]，回答时换回原值）。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { del, get, patch, post } from '@/api/http'

interface Rule {
  id: string
  source: 'system' | 'enterprise'
  name: string
  description: string
  regex: string
  keywords: string[]
  entropy: number | null
  action: 'hide' | 'replace'
  label: string
  enabled: boolean
  scope_departments: string[]
  detect: string[]
}

const rules = ref<Rule[]>([])
const systemTotal = ref(0)
const loading = ref(false)
// el-select 把空字符串当成「没选」，所以「全部」用 all
const source = ref('all')
const status = ref('all')
const q = ref('')
const departments = ref<string[]>([])

async function load() {
  loading.value = true
  try {
    const r = await get<{ items: Rule[]; system_total: number }>('/dlp/rules', { source: source.value === 'all' ? '' : source.value, enabled: status.value === 'all' ? '' : status.value, q: q.value })
    rules.value = r.items
    systemTotal.value = r.system_total
  } finally {
    loading.value = false
  }
}
onMounted(async () => {
  await load()
  try {
    departments.value = (await get<{ name: string }[]>('/departments')).map((d) => d.name)
  } catch {
    departments.value = []
  }
})
let timer = 0
function onSearch() {
  clearTimeout(timer)
  timer = window.setTimeout(load, 250)
}

const enterprise = computed(() => rules.value.filter((r) => r.source === 'enterprise'))
const system = computed(() => rules.value.filter((r) => r.source === 'system'))
const detectName: Record<string, string> = { regex: '正则匹配', keywords: '关键词', entropy: '熵值检测' }

async function toggle(r: Rule, on: boolean) {
  await patch(`/dlp/rules/${encodeURIComponent(r.id)}`, { enabled: on })
  r.enabled = on
}
async function remove(r: Rule) {
  await ElMessageBox.confirm(`删除企业规则「${r.name}」？`, '删除', { type: 'warning' })
  await del(`/dlp/rules/${encodeURIComponent(r.id)}`)
  ElMessage.success('已删除')
  void load()
}

// ---------- 详情 / 添加 ----------
const detail = ref<Rule | null>(null)
const adding = ref(false)
const form = ref({ mode: 'simple' as 'simple' | 'toml', name: '', regex: '', keywords: '', entropy: undefined as number | undefined, action: 'replace' as 'hide' | 'replace', label: '', toml: '', scope: [] as string[] })
const example = `[[rules]]
id = "contract-no"
description = "合约号"
regex = '''\\bHT-\\d{4}-\\d{3,6}\\b'''   # 必填：正则
keywords = ["ht-"]                       # 选填：先看有没有这些词，加快匹配
# entropy = 3.5                          # 选填：熵值，越大越像随机串（密钥）`
function openAdd() {
  form.value = { mode: 'simple', name: '', regex: '', keywords: '', entropy: undefined, action: 'replace', label: '', toml: example, scope: [] }
  adding.value = true
}
async function save() {
  const f = form.value
  const body = f.mode === 'toml'
    ? { toml: f.toml, name: f.name, action: f.action, label: f.label, scope_departments: f.scope }
    : { name: f.name, regex: f.regex, keywords: f.keywords.split(/[,，\s]+/).filter(Boolean), entropy: f.entropy ?? null, action: f.action, label: f.label, scope_departments: f.scope }
  const created = await post<Rule[]>('/dlp/rules', body)
  ElMessage.success(`已添加 ${created.length} 条规则`)
  adding.value = false
  void load()
}
</script>

<template>
  <div>
    <div class="bar">
      <el-select v-model="source" style="width: 130px" @change="load">
        <el-option value="all" label="全部来源" />
        <el-option value="system" label="系统预置" />
        <el-option value="enterprise" label="企业规则" />
      </el-select>
      <el-select v-model="status" style="width: 120px" @change="load">
        <el-option value="all" label="全部状态" />
        <el-option value="on" label="已开启" />
        <el-option value="off" label="已关闭" />
      </el-select>
      <el-input v-model="q" placeholder="搜索名称、正则" clearable style="max-width: 260px" @input="onSearch" @clear="load" />
      <span class="spacer" />
      <el-button type="primary" @click="openAdd">添加检测规则</el-button>
    </div>
    <p class="hint">
      系统预置是开源的 gitleaks 密钥规则（{{ systemTotal }} 条），命中的密钥、令牌直接隐藏，不还原；可以按条关掉。
      企业规则由 IT 添加（比如合约号的格式），命中后「换成代号」（回答时换回原值）或「隐藏」。员工端关不掉这些规则。
    </p>

    <template v-if="enterprise.length">
      <h4>企业规则</h4>
      <div v-for="r in enterprise" :key="r.id" class="rule">
        <div class="main" @click="detail = r">
          <strong>{{ r.name }}</strong>
          <div class="tags">
            <el-tag size="small" :type="r.action === 'replace' ? 'success' : 'warning'">{{ r.action === 'replace' ? `换成 [${r.label}_n]` : '隐藏' }}</el-tag>
            <el-tag v-for="d in r.detect" :key="d" size="small" type="info">{{ detectName[d] }}</el-tag>
            <el-tag v-if="r.scope_departments.length" size="small">{{ r.scope_departments.join('、') }}</el-tag>
          </div>
        </div>
        <el-button link type="danger" @click="remove(r)">删除</el-button>
        <el-switch :model-value="r.enabled" @change="(v: string | number | boolean) => toggle(r, Boolean(v))" />
      </div>
    </template>

    <h4 v-if="system.length">系统规则</h4>
    <el-table v-loading="loading" :data="system" size="small" max-height="520" @row-click="(r: Rule) => (detail = r)">
      <el-table-column prop="name" label="名称" min-width="200" />
      <el-table-column label="检测能力" min-width="220">
        <template #default="{ row }"><el-tag v-for="d in row.detect" :key="d" size="small" type="info" class="tag">{{ detectName[d] }}</el-tag></template>
      </el-table-column>
      <el-table-column label="开启" width="90">
        <template #default="{ row }"><el-switch :model-value="row.enabled" @click.stop @change="(v: string | number | boolean) => toggle(row as Rule, Boolean(v))" /></template>
      </el-table-column>
    </el-table>

    <el-dialog :model-value="!!detail" :title="detail?.name" width="620px" @close="detail = null">
      <template v-if="detail">
        <p class="muted">{{ detail.source === 'system' ? '系统预置（gitleaks）' : '企业规则' }} · {{ detail.action === 'replace' ? `换成 [${detail.label}_n]，回答时换回原值` : '隐藏，不还原' }}</p>
        <p v-if="detail.description" class="muted">{{ detail.description }}</p>
        <h5>正则</h5>
        <pre class="code">{{ detail.regex }}</pre>
        <template v-if="detail.keywords.length"><h5>关键词</h5><p>{{ detail.keywords.join('，') }}</p></template>
        <template v-if="detail.entropy"><h5>熵值</h5><p>≥ {{ detail.entropy }}</p></template>
      </template>
    </el-dialog>

    <el-dialog v-model="adding" title="添加检测规则" width="640px">
      <el-form label-width="96px">
        <el-form-item label="写法">
          <el-radio-group v-model="form.mode">
            <el-radio-button value="simple">填写</el-radio-button>
            <el-radio-button value="toml">gitleaks 格式（TOML）</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="规则名称"><el-input v-model="form.name" placeholder="比如：合约号" /></el-form-item>
        <template v-if="form.mode === 'simple'">
          <el-form-item label="正则" required><el-input v-model="form.regex" placeholder="比如：\bHT-\d{4}-\d{3,6}\b" /></el-form-item>
          <el-form-item label="关键词"><el-input v-model="form.keywords" placeholder="选填，逗号分隔，比如：HT-（先看有没有这些词，加快匹配）" /></el-form-item>
          <el-form-item label="熵值"><el-input-number v-model="form.entropy" :min="0" :max="8" :step="0.5" /><span class="muted inline">选填，像密钥这种随机串才用</span></el-form-item>
        </template>
        <el-form-item v-else label="规则配置"><el-input v-model="form.toml" type="textarea" :rows="8" class="mono" /></el-form-item>
        <el-form-item label="命中后">
          <el-radio-group v-model="form.action">
            <el-radio value="replace">换成代号（回答时换回原值）</el-radio>
            <el-radio value="hide">隐藏（不还原，用于密码、密钥）</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item v-if="form.action === 'replace'" label="代号名" required><el-input v-model="form.label" maxlength="12" placeholder="比如：合约号 → 换成 [合约号_1]" /></el-form-item>
        <el-form-item label="生效部门">
          <el-select v-model="form.scope" multiple clearable placeholder="不选 = 全公司" style="width: 100%">
            <el-option v-for="d in departments" :key="d" :value="d" :label="d" />
          </el-select>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="adding = false">取消</el-button>
        <el-button type="primary" @click="save">添加</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.spacer {
  flex: 1;
}
.hint {
  margin: 10px 0 4px;
}
.hint,
.muted {
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.inline {
  margin-left: 8px;
}
h4 {
  margin: 14px 0 8px;
}
.rule {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 12px;
  margin-bottom: 8px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 8px;
}
.rule .main {
  flex: 1;
  min-width: 0;
  cursor: pointer;
}
.tags {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  margin-top: 6px;
}
.tag {
  margin-right: 4px;
}
.code {
  padding: 8px 10px;
  border-radius: 6px;
  background: var(--el-fill-color-light);
  white-space: pre-wrap;
  word-break: break-all;
  font-size: 12px;
}
.mono :deep(textarea) {
  font-family: Consolas, monospace;
}
</style>
