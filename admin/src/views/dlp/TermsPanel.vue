<script setup lang="ts">
/**
 * 企业字典（敏感保护）：员工（姓名、工号、手机、身份证、银行卡）、款式 / 型号、合约号、客户……
 * 发给模型前逐字匹配，换成 [姓名_1]、[款式_2] 这样的代号，回答时换回原值。字典只在服务器上，员工电脑拿不到。
 */
import { onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { get, patch, post, upload } from '@/api/http'

interface Term {
  id: number
  category: string
  value: string
  label: string
  context: boolean | null
  auto_context: boolean
  scope_departments: string[]
  note: string
  created_by: string
  created_at: string
}

const categories = ref<Record<string, string>>({})
const counts = ref<Record<string, number>>({})
const personal = ref(0)
const items = ref<Term[]>([])
const total = ref(0)
const page = ref(1)
const category = ref('')
const q = ref('')
const loading = ref(false)
const departments = ref<string[]>([])
const catNames: Record<string, string> = {
  person: '员工姓名', employee_id: '工号', phone: '手机号', id_card: '身份证', bank_card: '银行卡',
  model: '款式 / 型号', contract: '合约号', partner: '客户 / 供应商', custom: '自定义',
}

async function load() {
  loading.value = true
  try {
    const r = await get<{ items: Term[]; total: number; counts: Record<string, number>; personal: number; categories: Record<string, string> }>(
      '/dlp/terms', { category: category.value, q: q.value, page: page.value, size: 50 })
    items.value = r.items
    total.value = r.total
    counts.value = r.counts
    personal.value = r.personal
    categories.value = r.categories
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
  timer = window.setTimeout(() => {
    page.value = 1
    void load()
  }, 250)
}

// ---------- 添加 ----------
const adding = ref(false)
const form = ref({ category: 'model', values: '', label: '', context: 'auto', scope: [] as string[] })
async function save() {
  const f = form.value
  const values = f.values.split('\n').map((v) => v.trim()).filter(Boolean)
  if (!values.length) return ElMessage.warning('一行写一个')
  const r = await post<{ added: number; skipped: number }>('/dlp/terms', {
    category: f.category, values, label: f.label, scope_departments: f.scope,
    context: f.context === 'auto' ? null : f.context === 'yes',
  })
  ElMessage.success(`加了 ${r.added} 条${r.skipped ? `，跳过 ${r.skipped} 条（重复或太短）` : ''}`)
  adding.value = false
  void load()
}

// ---------- 导入 ----------
const importing = ref(false)
const imp = ref({ category: 'model', label: '', scope: [] as string[], file: null as File | null, progress: 0 })
function pick(e: Event) {
  imp.value.file = (e.target as HTMLInputElement).files?.[0] ?? null
}
async function doImport() {
  if (!imp.value.file) return ElMessage.warning('请选择 Excel 或 CSV 文件')
  const fd = new FormData()
  fd.append('file', imp.value.file)
  fd.append('category', imp.value.category)
  fd.append('label', imp.value.label)
  fd.append('scope_departments', imp.value.scope.join(','))
  const r = await upload<{ added: number; skipped: number; by_category: Record<string, number> }>('/dlp/terms/import', fd, (p) => (imp.value.progress = p))
  const parts = Object.entries(r.by_category).map(([c, n]) => `${catNames[c] ?? c} ${n}`).join('，')
  ElMessage.success(`导入 ${r.added} 条（${parts}）${r.skipped ? `，跳过 ${r.skipped} 条` : ''}`)
  importing.value = false
  void load()
}

// ---------- 修改 / 删除 ----------
async function setContext(t: Term, v: string) {
  await patch(`/dlp/terms/${t.id}`, v === 'auto' ? { clear_context: true } : { context: v === 'yes' })
  t.context = v === 'auto' ? null : v === 'yes'
}
const contextOf = (t: Term) => (t.context === null ? 'auto' : t.context ? 'yes' : 'no')
const selected = ref<Term[]>([])
async function removeSelected() {
  await ElMessageBox.confirm(`删除选中的 ${selected.value.length} 条？`, '删除', { type: 'warning' })
  await post('/dlp/terms/delete', { ids: selected.value.map((t) => t.id) })
  void load()
}
async function clearCategory() {
  if (!category.value) return
  await ElMessageBox.confirm(`清空「${catNames[category.value]}」的全部 ${counts.value[category.value] ?? 0} 条？导错了可以清空后重新导入。`, '清空', { type: 'warning' })
  await post('/dlp/terms/delete', { category: category.value })
  void load()
}
</script>

<template>
  <div>
    <p class="hint">
      发给模型前逐字匹配，换成 [姓名_1]、[款式_2] 这样的代号，回答时再换回原值。大小写、空格、横线、下划线不算（VAPOR 17 = Vapor17 = vapor-17），
      手机号前面加了 84 / +84 / 86 也认得。容易误伤的条目（5 个字母以内的英文单词、两个字的中文名）默认要附近有「款 / 型号 / 姓名 / 员工」这类字样才换。
      字典只在服务器上，员工电脑拿不到。员工自己加的保护词有 {{ personal }} 条（只对他自己生效，这里不列出）。
    </p>
    <div class="cats">
      <el-check-tag :checked="category === ''" @change="category = ''; page = 1; load()">全部 {{ Object.values(counts).reduce((a, b) => a + b, 0) }}</el-check-tag>
      <el-check-tag v-for="(_, c) in categories" :key="c" :checked="category === c" @change="category = String(c); page = 1; load()">
        {{ catNames[c] ?? c }} {{ counts[c] ?? 0 }}
      </el-check-tag>
    </div>
    <div class="bar">
      <el-input v-model="q" placeholder="搜索" clearable style="max-width: 240px" @input="onSearch" @clear="load" />
      <span class="spacer" />
      <el-button v-if="selected.length" type="danger" plain @click="removeSelected">删除选中 {{ selected.length }}</el-button>
      <el-button v-if="category" plain @click="clearCategory">清空这一类</el-button>
      <el-button @click="importing = true">导入 Excel / CSV</el-button>
      <el-button type="primary" @click="form = { category: category || 'model', values: '', label: '', context: 'auto', scope: [] }; adding = true">添加</el-button>
    </div>
    <el-table v-loading="loading" :data="items" size="small" @selection-change="(v: Term[]) => (selected = v)">
      <el-table-column type="selection" width="40" />
      <el-table-column prop="value" label="内容" min-width="200" />
      <el-table-column label="类别" width="120"><template #default="{ row }">{{ catNames[row.category] ?? row.category }}</template></el-table-column>
      <el-table-column label="换成" width="120"><template #default="{ row }">[{{ row.label }}_n]</template></el-table-column>
      <el-table-column label="要有上下文" width="150">
        <template #default="{ row }">
          <el-select :model-value="contextOf(row as Term)" size="small" @change="(v: string) => setContext(row as Term, v)">
            <el-option value="auto" :label="`自动（${row.auto_context ? '要' : '不要'}）`" />
            <el-option value="yes" label="要" />
            <el-option value="no" label="不要" />
          </el-select>
        </template>
      </el-table-column>
      <el-table-column label="生效部门" width="140"><template #default="{ row }">{{ row.scope_departments.join('、') || '全公司' }}</template></el-table-column>
      <el-table-column prop="note" label="备注" min-width="140" />
    </el-table>
    <el-pagination v-if="total > 50" v-model:current-page="page" class="pager" layout="prev, pager, next, total" :page-size="50" :total="total" @current-change="load" />

    <el-dialog v-model="adding" title="添加到企业字典" width="560px">
      <el-form label-width="96px">
        <el-form-item label="类别">
          <el-select v-model="form.category"><el-option v-for="(_, c) in categories" :key="c" :value="c" :label="catNames[c] ?? c" /></el-select>
        </el-form-item>
        <el-form-item v-if="form.category === 'custom'" label="代号名" required><el-input v-model="form.label" maxlength="12" placeholder="比如：配方 → 换成 [配方_1]" /></el-form-item>
        <el-form-item label="内容"><el-input v-model="form.values" type="textarea" :rows="8" placeholder="一行一个，比如&#10;VAPOR 17&#10;HyperVenom Elite Low" /></el-form-item>
        <el-form-item label="要有上下文">
          <el-radio-group v-model="form.context">
            <el-radio value="auto">自动</el-radio>
            <el-radio value="yes">要</el-radio>
            <el-radio value="no">不要</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="生效部门">
          <el-select v-model="form.scope" multiple clearable placeholder="不选 = 全公司" style="width: 100%"><el-option v-for="d in departments" :key="d" :value="d" :label="d" /></el-select>
        </el-form-item>
      </el-form>
      <template #footer><el-button @click="adding = false">取消</el-button><el-button type="primary" @click="save">添加</el-button></template>
    </el-dialog>

    <el-dialog v-model="importing" title="导入 Excel / CSV" width="560px">
      <p class="hint">
        员工名单：第一行写表头「姓名 / 工号 / 手机 / 身份证 / 银行卡」（越南文 Họ tên / Mã NV / SĐT / CCCD / STK、英文也认），会按列分类别，认不出的列不导。
        没有表头的（比如一列款式名）全部算成下面选的类别。重复的自动跳过。
      </p>
      <el-form label-width="110px">
        <el-form-item label="文件"><input type="file" accept=".xlsx,.csv,.txt" @change="pick" /></el-form-item>
        <el-form-item label="没有表头时算">
          <el-select v-model="imp.category"><el-option v-for="(_, c) in categories" :key="c" :value="c" :label="catNames[c] ?? c" /></el-select>
        </el-form-item>
        <el-form-item v-if="imp.category === 'custom'" label="代号名"><el-input v-model="imp.label" maxlength="12" /></el-form-item>
        <el-form-item label="生效部门">
          <el-select v-model="imp.scope" multiple clearable placeholder="不选 = 全公司" style="width: 100%"><el-option v-for="d in departments" :key="d" :value="d" :label="d" /></el-select>
        </el-form-item>
      </el-form>
      <el-progress v-if="imp.progress > 0 && imp.progress < 100" :percentage="imp.progress" />
      <template #footer><el-button @click="importing = false">取消</el-button><el-button type="primary" @click="doImport">导入</el-button></template>
    </el-dialog>
  </div>
</template>

<style scoped>
.hint {
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.cats {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin: 8px 0 12px;
}
.bar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
  margin-bottom: 10px;
}
.spacer {
  flex: 1;
}
.pager {
  margin-top: 12px;
  justify-content: flex-end;
}
</style>
