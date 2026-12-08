<script setup lang="ts">
/**
 * 导入内置专家库（docs/expert-library.md）：随服务端发布的通用专家和专家团，IT 挑着导入。
 * 已有的专家（同编号）和同名 IT 团队都不覆盖；选了专家团会顺带导入它用到的专家。
 */
import { computed, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { get, post } from '@/api/http'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean]; imported: [] }>()

interface LibExpert {
  id: string; name: string; avatar: string; tagline: string; category: string; tags: string[]
  read_only: boolean; examples: string[]; exists: boolean; status: string
}
interface LibTeam {
  key: string; name: string; icon: string; description: string; leader: string
  members: { expert: string; note: string }[]; examples: string[]; exists: boolean
}
interface Library { categories: string[]; experts: LibExpert[]; teams: LibTeam[] }
interface Result {
  created_experts: string[]; existing_experts: string[]
  created_teams: string[]; existing_teams: string[]; skipped_teams: Record<string, string>
}

const lib = ref<Library | null>(null)
const tab = ref('全部')
const pickExperts = ref<string[]>([])
const pickTeams = ref<string[]>([])
const depts = ref<string[]>([])
const departments = ref<string[]>([])
const mode = ref<'publish' | 'draft'>('publish')
const importing = ref(false)
const STATUS: Record<string, string> = { published: '已发布', draft: '草稿', offline: '已下线' }

const byId = computed(() => new Map((lib.value?.experts ?? []).map((e) => [e.id, e])))
const shown = computed(() => (lib.value?.experts ?? []).filter((e) => tab.value === '全部' || e.category === tab.value))
const countOf = (c: string) => (lib.value?.experts ?? []).filter((e) => c === '全部' || e.category === c).length
/** 选中的专家团会顺带导入的专家（还没有的） */
const pulled = computed(() => {
  const out = new Set<string>()
  for (const t of lib.value?.teams ?? []) {
    if (!pickTeams.value.includes(t.key)) continue
    for (const id of [t.leader, ...t.members.map((m) => m.expert)]) {
      if (id && !byId.value.get(id)?.exists && !pickExperts.value.includes(id)) out.add(id)
    }
  }
  return [...out]
})
const nothing = computed(() => !pickExperts.value.length && !pickTeams.value.length)

watch(() => props.modelValue, async (open) => {
  if (!open) return
  lib.value = await get<Library>('/experts/library')
  tab.value = '全部'
  pickExperts.value = []
  pickTeams.value = []
  depts.value = []
  mode.value = 'publish'
  try {
    departments.value = (await get<{ name: string }[]>('/departments')).map((d) => d.name)
  } catch {
    departments.value = []
  }
})

const flip = (list: string[], id: string) => (list.includes(id) ? list.filter((x) => x !== id) : [...list, id])
function toggleExpert(id: string, disabled: boolean) {
  if (!disabled) pickExperts.value = flip(pickExperts.value, id)
}
function toggleTeam(key: string, disabled: boolean) {
  if (!disabled) pickTeams.value = flip(pickTeams.value, key)
}
function pickAllShown() {
  const ids = shown.value.filter((e) => !e.exists).map((e) => e.id)
  const all = ids.every((i) => pickExperts.value.includes(i))
  pickExperts.value = all ? pickExperts.value.filter((i) => !ids.includes(i)) : [...new Set([...pickExperts.value, ...ids])]
}
const nameOf = (id: string) => byId.value.get(id)?.name ?? id
const close = () => emit('update:modelValue', false)

async function doImport() {
  if (nothing.value) return
  importing.value = true
  try {
    const r = await post<Result>('/experts/library/import', {
      experts: pickExperts.value, teams: pickTeams.value, mode: mode.value, scope_departments: depts.value,
    })
    const teamName = (k: string) => lib.value?.teams.find((t) => t.key === k)?.name ?? k
    const parts = [`新建专家 ${r.created_experts.length} 位${mode.value === 'draft' && r.created_experts.length ? '（草稿，发布后员工才看得到）' : ''}`]
    if (pickTeams.value.length) parts.push(`新建专家团 ${r.created_teams.length} 个`)
    const kept = [...r.existing_experts.map(nameOf), ...r.existing_teams.map(teamName)]
    if (kept.length) parts.push(`已有的没改：${kept.join('、')}`)
    const skipped = Object.entries(r.skipped_teams).map(([k, why]) => `${teamName(k)}（${why}）`)
    if (skipped.length) parts.push(`没建成：${skipped.join('；')}`)
    ElMessage({ type: skipped.length ? 'warning' : 'success', message: parts.join('；'), duration: 8000 })
    emit('imported')
    close()
  } finally {
    importing.value = false
  }
}
</script>

<template>
  <el-dialog :model-value="modelValue" title="导入专家库" width="880px" top="4vh" @close="close">
    <p class="hint-block">
      随服务端发布的 {{ lib?.experts.length ?? 0 }} 位通用专家和 {{ lib?.teams.length ?? 0 }} 个专家团，覆盖办公、编码、数据、教育、工程、内容、法务、项目质量、行业顾问。
      挑着导入，已有的不覆盖；导入后可以像自己建的一样修改、下线、删除。专家只写工作方式，不放宽任何权限。
      想让专家用上对应的技能，先到「技能 → 技能套件 → 导入行业套件」导入相关套件（专家只关联技能库里已有的技能）。
    </p>
    <el-tabs v-model="tab">
      <el-tab-pane name="全部" :label="`全部 ${countOf('全部')}`" />
      <el-tab-pane v-for="c in lib?.categories ?? []" :key="c" :name="c" :label="`${c} ${countOf(c)}`" />
      <el-tab-pane name="专家团" :label="`专家团 ${lib?.teams.length ?? 0}`" />
    </el-tabs>

    <template v-if="tab !== '专家团'">
      <div class="bar"><el-button link type="primary" @click="pickAllShown">全选 / 取消本页</el-button></div>
      <div class="cards">
        <div v-for="e in shown" :key="e.id" class="card" :class="{ on: pickExperts.includes(e.id), done: e.exists }"
             role="checkbox" :aria-checked="pickExperts.includes(e.id)" :tabindex="e.exists ? -1 : 0"
             @click="toggleExpert(e.id, e.exists)" @keydown.space.prevent="toggleExpert(e.id, e.exists)">
          <div class="head">
            <span class="avatar">{{ e.avatar }}</span>
            <span class="title"><strong>{{ e.name }}</strong><small>{{ e.category }}</small></span>
            <el-tag v-if="e.exists" size="small" type="success" effect="plain" round>已有 · {{ STATUS[e.status] ?? e.status }}</el-tag>
            <el-checkbox v-else :model-value="pickExperts.includes(e.id)" @click.stop @change="toggleExpert(e.id, false)" />
          </div>
          <p class="tagline">{{ e.tagline }}</p>
          <div class="tags">
            <span v-for="t in e.tags" :key="t" class="tag">{{ t }}</span>
            <span v-if="e.read_only" class="tag ro">只读</span>
          </div>
        </div>
      </div>
    </template>

    <div v-else class="teams">
      <div v-for="t in lib?.teams ?? []" :key="t.key" class="team" :class="{ on: pickTeams.includes(t.key), done: t.exists }"
           role="checkbox" :aria-checked="pickTeams.includes(t.key)" :tabindex="t.exists ? -1 : 0"
           @click="toggleTeam(t.key, t.exists)" @keydown.space.prevent="toggleTeam(t.key, t.exists)">
        <div class="head">
          <span class="title"><strong>{{ t.name }}</strong><small>{{ t.description }}</small></span>
          <el-tag v-if="t.exists" size="small" type="success" effect="plain" round>已有同名团队</el-tag>
          <el-checkbox v-else :model-value="pickTeams.includes(t.key)" @click.stop @change="toggleTeam(t.key, false)" />
        </div>
        <div class="members">
          <span class="member lead">{{ byId.get(t.leader)?.avatar }} {{ nameOf(t.leader) }}<em>主理人</em></span>
          <span v-for="m in t.members" :key="m.expert" class="member" :title="m.note">{{ byId.get(m.expert)?.avatar }} {{ nameOf(m.expert) }}</span>
        </div>
        <p v-if="t.examples.length" class="example">例：{{ t.examples[0] }}</p>
      </div>
      <p class="hint">专家团导入成后台「团队」里的 IT 团队。员工要在安全中心打开「团队模式」后才看得到。</p>
    </div>

    <div class="options">
      <div class="option">
        <span class="label">给谁用</span>
        <div class="body">
          <el-select v-model="depts" multiple clearable placeholder="不选 = 全公司" style="width: 100%">
            <el-option v-for="d in departments" :key="d" :value="d" :label="d" />
          </el-select>
          <span class="hint">新建的专家和专家团只给这些部门（服务端按部门过滤）</span>
        </div>
      </div>
      <div class="option">
        <span class="label">导入后</span>
        <div class="body">
          <el-radio-group v-model="mode" size="small">
            <el-radio-button value="publish">直接发布</el-radio-button>
            <el-radio-button value="draft">只建草稿</el-radio-button>
          </el-radio-group>
          <span class="hint">只建草稿时专家团建不成（成员要先发布），可以以后再导入一次专家团</span>
        </div>
      </div>
      <p v-if="pulled.length" class="hint">选中的专家团会顺带导入：{{ pulled.map(nameOf).join('、') }}</p>
    </div>

    <template #footer>
      <span class="footer-note">已选专家 {{ pickExperts.length + pulled.length }} 位 · 专家团 {{ pickTeams.length }} 个</span>
      <el-button @click="close">取消</el-button>
      <el-button type="primary" :loading="importing" :disabled="nothing" @click="doImport">导入</el-button>
    </template>
  </el-dialog>
</template>

<style scoped>
.hint-block {
  margin: 0 0 8px;
  color: var(--el-text-color-secondary);
  font-size: 13px;
  line-height: 1.6;
}
.bar {
  display: flex;
  justify-content: flex-end;
  margin: -6px 0 6px;
}
.cards {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(250px, 1fr));
  gap: 10px;
  max-height: 46vh;
  overflow-y: auto;
  padding: 2px;
}
.teams {
  display: grid;
  gap: 10px;
  max-height: 50vh;
  overflow-y: auto;
  padding: 2px;
}
.card,
.team {
  padding: 12px;
  border: 1px solid var(--el-border-color);
  border-radius: 12px;
  background: var(--el-bg-color);
  font-size: 13px;
  line-height: 1.5;
  cursor: pointer;
  transition: border-color 0.15s, background-color 0.15s;
}
.card:hover:not(.done),
.team:hover:not(.done) {
  border-color: var(--el-color-primary-light-5);
}
.card:focus-visible,
.team:focus-visible {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 2px;
}
.on {
  border-color: var(--el-color-primary);
  background: color-mix(in srgb, var(--el-color-primary) 6%, var(--el-bg-color));
}
.done {
  cursor: default;
  background: var(--el-fill-color-lighter);
}
.head {
  display: flex;
  align-items: center;
  gap: 10px;
}
.avatar {
  flex: none;
  display: grid;
  place-items: center;
  width: 36px;
  height: 36px;
  border-radius: 10px;
  background: var(--el-fill-color-light);
  font-size: 20px;
}
.title {
  display: flex;
  flex-direction: column;
  flex: 1;
  min-width: 0;
}
.title strong {
  color: var(--el-text-color-primary);
  font-size: 14px;
}
.title small {
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.tagline {
  margin: 8px 0 6px;
  color: var(--el-text-color-regular);
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}
.tags,
.members {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.members {
  margin-top: 8px;
}
.tag,
.member {
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--el-fill-color-light);
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.member {
  padding: 2px 10px;
  color: var(--el-text-color-regular);
}
.member.lead {
  background: color-mix(in srgb, var(--el-color-primary) 12%, transparent);
  color: var(--el-color-primary);
}
.member em {
  margin-left: 4px;
  font-style: normal;
  font-size: 11px;
}
.tag.ro {
  color: var(--el-color-warning);
}
.example {
  margin: 8px 0 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.options {
  display: grid;
  gap: 10px;
  margin-top: 14px;
  padding-top: 12px;
  border-top: 1px solid var(--el-border-color-lighter);
}
.option {
  display: flex;
  gap: 12px;
}
.label {
  flex: none;
  width: 56px;
  padding-top: 4px;
  color: var(--el-text-color-secondary);
  font-size: 13px;
}
.body {
  display: grid;
  flex: 1;
  gap: 4px;
}
.hint {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.footer-note {
  margin-right: 12px;
  color: var(--el-text-color-secondary);
  font-size: 13px;
}
</style>
