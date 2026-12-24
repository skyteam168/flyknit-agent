<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import type { UploadRequestOptions } from 'element-plus'
import { Delete, Edit, Link, MagicStick, Refresh, Search, UploadFilled } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { ItemScope, Skill } from '@/api/types'
import { bytes, dateTime } from '@/utils/format'
import SkillEditor from '@/components/SkillEditor.vue'
import ScopeTag from '@/components/ScopeTag.vue'
import SuitesPanel from './skills/SuitesPanel.vue'
import SourcesPanel from './skills/SourcesPanel.vue'
import StarterBanner from './skills/StarterBanner.vue'
import { get } from '@/api/http'

const skills = ref<Skill[]>([])
const loading = ref(false)
const keyword = ref('')

const KIND = 'skill' as const
// 使用范围（哪些部门 / 电脑能用），和列表一起拉
const scopes = ref<Record<string, ItemScope>>({})
async function loadScopes() {
  try {
    scopes.value = (await api.scopes())[KIND] ?? {}
  } catch {
    scopes.value = {}
  }
}

async function load() {
  loading.value = true
  try {
    void loadScopes()
    skills.value = await api.skills()
  } finally {
    loading.value = false
  }
}
onMounted(async () => {
  await load()
  try {
    categories.value = (await get<{ categories: Record<string, string> }>('/skill-suites/meta')).categories
  } catch {
    categories.value = {}
  }
})
const tab = ref('skills')
// 分类（员工端技能广场按它分组；不选 = 员工端按名字和说明自动归类）
const categories = ref<Record<string, string>>({})
const category = ref('')
async function setCategory(s: Skill, value: string) {
  const old = s.category
  s.category = value
  try {
    await api.updateSkill(s.name, { category: value })
  } catch {
    s.category = old
  }
}

const missingCount = computed(() => skills.value.filter((s) => s.file_missing).length)

const filtered = computed(() => {
  const q = keyword.value.trim().toLowerCase()
  return skills.value.filter((s) => (!q || `${s.name} ${s.description} ${s.author}`.toLowerCase().includes(q))
    && (!category.value || (category.value === '-' ? !s.category : s.category === category.value)))
})
const requiredCount = computed(() => skills.value.filter((s) => s.required && s.enabled).length)

// ---------- 导入 ----------
const importDialog = ref(false)
const importMode = ref<'source' | 'url' | 'file'>('source')
const sourcesPanel = ref<InstanceType<typeof SourcesPanel> | null>(null)
const importUrl = ref('')
const importRequired = ref(false)
const importing = ref(false)

function openImport() {
  importUrl.value = ''
  importRequired.value = false
  importMode.value = 'source'
  importDialog.value = true
}
async function importedFromSource(names: string[]) {
  reportImported(names)
  importDialog.value = false
  await load()
}
function reportImported(names: string[]) {
  ElMessage.success(names.length ? `已导入 ${names.length} 个技能：${names.join('、')}` : '没有找到可导入的技能')
}
async function importFromUrl() {
  if (!importUrl.value.trim()) {
    ElMessage.error('请填写链接')
    return
  }
  importing.value = true
  try {
    const r = await api.importSkill(importUrl.value.trim(), importRequired.value)
    reportImported(r.imported)
    importDialog.value = false
    await load()
  } finally {
    importing.value = false
  }
}
async function upload(opts: UploadRequestOptions) {
  importing.value = true
  try {
    const r = await api.uploadSkill(opts.file, importRequired.value)
    reportImported(r.imported)
    importDialog.value = false
    await load()
  } finally {
    importing.value = false
  }
}

// ---------- 编写 ----------
const editorOpen = ref(false)
const editing = ref<string | null>(null)
function openEditor(name: string | null) {
  editing.value = name
  editorOpen.value = true
}

async function patch(s: Skill, key: 'required' | 'enabled') {
  try {
    await api.updateSkill(s.name, { [key]: s[key] })
  } catch {
    s[key] = !s[key]
  }
}
async function remove(s: Skill) {
  await ElMessageBox.confirm(`删除技能「${s.name}」？已经装到员工电脑上的副本会在下次同步时移除。`, '删除技能', {
    type: 'warning',
    confirmButtonText: '删除',
  })
  await api.deleteSkill(s.name)
  ElMessage.success('已删除')
  await load()
}
</script>

<template>
  <div class="page">
    <div class="page-head">
      <div>
        <h1>技能库</h1>
        <p>集中管理员工端可用的技能包：可以自己写、让 AI 按描述写，也可以从推荐来源或 GitHub 导入。「必装」的技能会自动下发到每台电脑，其余的员工可以在技能市场里自行安装。</p>
      </div>
      <div class="toolbar">
        <el-input v-model="keyword" :prefix-icon="Search" placeholder="搜索技能" clearable style="width: 200px" />
        <el-button :icon="Refresh" :loading="loading" @click="load" />
        <el-button :icon="UploadFilled" @click="openImport">导入技能</el-button>
        <el-button type="primary" :icon="MagicStick" @click="openEditor(null)">新建技能</el-button>
      </div>
    </div>

    <el-tabs v-model="tab">
      <el-tab-pane label="全部技能" name="skills">
    <StarterBanner @done="load" />
    <el-alert v-if="missingCount" type="error" show-icon :closable="false" class="missing-alert"
      :title="`有 ${missingCount} 个技能的技能包文件不在服务器上，员工安装时会提示「技能包文件丢失」`">
      <template #default>
        常见原因：数据库是从别的服务器搬过来的，data/skills 文件夹没一起拷。
        随服务端发布的技能（内置、通用办公、行业套件）重启服务端或在「技能套件」里重新导入会自动补上；
        自己上传、从链接导入的技能，请把原服务器 data/skills 里的 zip 拷过来，或重新导入一次。
      </template>
    </el-alert>
    <div class="panel">
      <div class="panel-title">
        <h3>全部技能 <small>共 {{ skills.length }} 个，其中 {{ requiredCount }} 个必装</small></h3>
        <el-select v-model="category" clearable placeholder="全部分类" size="small" style="width: 140px">
          <el-option value="-" label="未分类（自动归类）" />
          <el-option v-for="(label, key) in categories" :key="key" :value="key" :label="label" />
        </el-select>
      </div>
      <el-table :data="filtered" v-loading="loading" empty-text="技能库是空的：点右上角「新建技能」自己写或让 AI 写，也可以「导入技能」">
        <el-table-column label="技能" min-width="260">
          <template #default="{ row }">
            <div class="skill">
              <strong>{{ row.name }}<span v-if="row.version" class="ver">v{{ row.version }}</span>
                <el-tag v-if="row.file_missing" type="danger" size="small" class="missing">文件丢失</el-tag></strong>
              <small>{{ row.description || '没有描述' }}</small>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="分类" width="150">
          <template #default="{ row }">
            <el-select :model-value="row.category ?? ''" size="small" placeholder="自动" @change="(v: string) => setCategory(row as Skill, v)">
              <el-option value="" label="自动归类" />
              <el-option v-for="(label, key) in categories" :key="key" :value="key" :label="label" />
            </el-select>
          </template>
        </el-table-column>
        <el-table-column label="作者" width="120">
          <template #default="{ row }">{{ row.author || '—' }}</template>
        </el-table-column>
        <el-table-column label="来源" min-width="180" show-overflow-tooltip>
          <template #default="{ row }"><span class="muted">{{ row.origin || '—' }}</span></template>
        </el-table-column>
        <el-table-column label="大小" width="150" align="right">
          <template #default="{ row }">{{ bytes(row.size) }} · {{ row.file_count }} 个文件</template>
        </el-table-column>
        <el-table-column label="更新时间" width="150">
          <template #default="{ row }">{{ dateTime(row.updated_at) }}</template>
        </el-table-column>
        <el-table-column label="使用范围" width="170">
          <template #default="{ row }">
            <ScopeTag kind="skill" :item-id="row.name" :item-name="row.name" :scope="scopes[row.name]" @saved="(s) => (scopes[row.name] = s)" />
          </template>
        </el-table-column>
        <el-table-column label="必装" width="80" align="center">
          <template #default="{ row }"><el-switch v-model="row.required" :disabled="!row.enabled" @change="patch(row as Skill, 'required')" /></template>
        </el-table-column>
        <el-table-column label="上架" width="80" align="center">
          <template #default="{ row }"><el-switch v-model="row.enabled" @change="patch(row as Skill, 'enabled')" /></template>
        </el-table-column>
        <el-table-column width="140" align="right">
          <template #default="{ row }">
            <el-button link type="primary" :icon="Edit" @click="openEditor(row.name)">编辑</el-button>
            <el-button link type="danger" :icon="Delete" @click="remove(row as Skill)">删除</el-button>
          </template>
        </el-table-column>
      </el-table>
    </div>
      </el-tab-pane>
      <el-tab-pane label="技能套件" name="suites" lazy><SuitesPanel :skills="skills" @skills-changed="load" /></el-tab-pane>
    </el-tabs>

    <SkillEditor v-model="editorOpen" :name="editing" @saved="load" />

    <el-dialog v-model="importDialog" title="导入技能" :width="importMode === 'source' ? '780px' : '560px'" top="6vh" destroy-on-close>
      <el-segmented
        v-model="importMode"
        :options="[
          { label: '推荐来源', value: 'source' },
          { label: '从链接导入', value: 'url' },
          { label: '上传 zip', value: 'file' },
        ]"
        block
      />
      <div class="import-body">
        <SourcesPanel v-if="importMode === 'source'" ref="sourcesPanel" @imported="importedFromSource" />
        <template v-else-if="importMode === 'url'">
          <el-input v-model="importUrl" :prefix-icon="Link" placeholder="https://github.com/owner/repo/tree/main/skills/xxx" />
          <p class="hint">支持 GitHub 仓库或子目录页面链接，也支持任意技能包 zip 的下载链接。一个仓库里有多个技能时会全部导入。</p>
        </template>
        <el-upload v-else drag :http-request="upload" :show-file-list="false" accept=".zip" :disabled="importing">
          <el-icon class="el-icon--upload"><UploadFilled /></el-icon>
          <div class="el-upload__text">把技能包 zip 拖到这里，或<em>点击选择</em></div>
          <template #tip><p class="hint">内网离线环境用。zip 里每个含 SKILL.md 的目录算一个技能。</p></template>
        </el-upload>
        <el-checkbox v-if="importMode !== 'source'" v-model="importRequired">设为必装（自动下发到所有电脑）</el-checkbox>
      </div>
      <template #footer>
        <el-button @click="importDialog = false">取消</el-button>
        <el-button v-if="importMode === 'url'" type="primary" :loading="importing" @click="importFromUrl">导入</el-button>
        <el-button v-if="importMode === 'source' && sourcesPanel?.current" type="primary" :loading="sourcesPanel?.importing"
          :disabled="!sourcesPanel?.picked.length" @click="sourcesPanel?.doImport()">导入选中的 {{ sourcesPanel?.picked.length }} 个</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.missing-alert {
  margin-bottom: 12px;
}
.missing {
  margin-left: 6px;
  vertical-align: 1px;
}
.skill {
  display: flex;
  flex-direction: column;
  line-height: 1.4;
}
.skill strong {
  font-weight: 500;
}
.skill small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: 12px;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.ver {
  margin-left: 6px;
  color: var(--ink-faint);
  font-size: 11.5px;
  font-weight: 400;
}
.import-body {
  display: flex;
  flex-direction: column;
  gap: 12px;
  margin-top: 16px;
}
</style>
