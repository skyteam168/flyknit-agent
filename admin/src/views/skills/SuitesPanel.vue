<script setup lang="ts">
/**
 * 技能套件（docs/skill-market.md）：把几个技能打成一包，员工在技能广场「全部安装」。
 * 套件只是清单，技能能不能装照旧按技能自己的使用范围算；员工看不到的技能不会因为在套件里就能装。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Download, Plus } from '@element-plus/icons-vue'
import { del, get, post, put } from '@/api/http'
import type { Skill } from '@/api/types'

const props = defineProps<{ skills: Skill[] }>()
const emit = defineEmits<{ 'skills-changed': [] }>()

interface Suite {
  id: string
  name: string
  description: string
  theme: string
  icon: string
  skills: string[]
  sort: number
  enabled: boolean
  scope_departments: string[]
}

const suites = ref<Suite[]>([])
const meta = ref<{ themes: string[]; icons: string[] }>({ themes: [], icons: [] })
const departments = ref<string[]>([])
const loading = ref(false)

const THEME_COLORS: Record<string, [string, string]> = {
  indigo: ['#eef0ff', '#4f46e5'], teal: ['#e6f7f5', '#0d9488'], amber: ['#fff6e5', '#d97706'], rose: ['#ffeef1', '#e11d48'],
  sky: ['#e8f4fd', '#0284c7'], violet: ['#f3edff', '#7c3aed'], emerald: ['#e8f8ef', '#059669'], slate: ['#eef1f5', '#475569'],
}
const ICON_NAMES: Record<string, string> = {
  package: '工具包', briefcase: '公文包', factory: '工厂', chart: '图表', pen: '钢笔', palette: '调色板',
  code: '代码', search: '放大镜', users: '团队', truck: '物流', shield: '盾牌', book: '书本',
}

async function load() {
  loading.value = true
  try {
    suites.value = await get<Suite[]>('/skill-suites')
    meta.value = await get('/skill-suites/meta')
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

const skillNames = computed(() => props.skills.map((s) => s.name))
const dialog = ref<(Suite & { isNew: boolean }) | null>(null)
function open(s?: Suite) {
  dialog.value = s
    ? { ...s, skills: [...s.skills], scope_departments: [...s.scope_departments], isNew: false }
    : { id: '', name: '', description: '', theme: 'indigo', icon: 'package', skills: [], sort: suites.value.length, enabled: true, scope_departments: [], isNew: true }
}
async function save() {
  const d = dialog.value
  if (!d) return
  if (!d.name.trim()) return ElMessage.warning('请填写套件名称')
  if (!d.skills.length) return ElMessage.warning('至少选一个技能')
  const { isNew, ...body } = d
  if (isNew) await post('/skill-suites', body)
  else await put(`/skill-suites/${encodeURIComponent(d.id)}`, body)
  ElMessage.success('已保存，员工端马上能看到')
  dialog.value = null
  void load()
}
async function toggle(s: Suite, on: boolean) {
  await put(`/skill-suites/${encodeURIComponent(s.id)}`, { ...s, enabled: on })
  s.enabled = on
}
async function remove(s: Suite) {
  await ElMessageBox.confirm(`删除套件「${s.name}」？里面的技能不会删除，已经装了的员工也不受影响。`, '删除套件', { type: 'warning' })
  await del(`/skill-suites/${encodeURIComponent(s.id)}`)
  void load()
}

/** 行业套件（电商 / 外贸 / 设计 / 通用办公）：随服务端发布，IT 点了才导入；已有的技能、套件、专家、首页卡片都不覆盖 */
interface IndustrySkill { name: string; bundled: boolean; in_library: boolean; origin: string; version: string; file_missing?: boolean }
interface IndustryExpert { id: string; name: string; avatar: string; tagline: string; exists: boolean; status: string }
interface IndustryScene { id: string; title: string; exists: boolean }
interface Industry {
  id: string; name: string; description: string; theme: string; icon: string; skills: IndustrySkill[]; installed: boolean
  /** 技能库里有记录、但服务器上的技能包文件不在了：再导入一次会补上 */
  needs_repair?: boolean
  expert: IndustryExpert | null; scenes?: IndustryScene[]
}
interface ImportResult {
  imported_skills: string[]; created_suites: string[]; existing_suites: string[]; missing_skills: Record<string, string[]>
  created_experts: string[]; existing_experts: string[]; created_scenes: string[]; existing_scenes: string[]; home_scenes_enabled: boolean
}
const industry = ref<Industry[] | null>(null)
const pick = ref<string[]>([])
const pickDepts = ref<string[]>([])
/** 行业专家：建好并发布 / 只建草稿 / 不建 */
const expertMode = ref<'publish' | 'draft' | 'skip'>('publish')
/** 顺带建首页「我想…」卡片（关联本行业专家） */
const withScenes = ref(true)
/** 首页场景总开关：关着时卡片建好了员工也看不到，提示一下 */
const homeOn = ref(true)
const importing = ref(false)
const EXPERT_STATUS: Record<string, string> = { published: '已发布', draft: '草稿', offline: '已下线' }
/** 套件、专家、首页卡片都有了、技能包文件也都在，才算「全部导入过」；缺哪样都还能再导入一次只补缺的 */
const done = (t: Industry) => t.installed && !t.needs_repair && (!t.expert || t.expert.exists) && (t.scenes ?? []).every((x) => x.exists)
const allDone = computed(() => !!industry.value?.length && industry.value.every(done))
/** 选中的套件里有带专家的才显示「行业专家」选项（通用办公没有专家） */
const pickHasExpert = computed(() => !!industry.value?.some((t) => t.expert && pick.value.includes(t.id)))
const togglePick = (t: Industry) => {
  if (done(t)) return
  pick.value = pick.value.includes(t.id) ? pick.value.filter((x) => x !== t.id) : [...pick.value, t.id]
}
/** 封面色：深色主题下用同色系的半透明底，不会一块亮白 */
const tint = (theme: string) => {
  const fg = THEME_COLORS[theme]?.[1] ?? '#4f46e5'
  return { color: fg, background: `color-mix(in srgb, ${fg} 14%, transparent)` }
}
async function openIndustry() {
  industry.value = await get<Industry[]>('/skill-suites/industry')
  pick.value = industry.value.filter((t) => !done(t)).map((t) => t.id)
  pickDepts.value = []
  expertMode.value = 'publish'
  withScenes.value = true
  try {
    homeOn.value = (await get<{ enabled: boolean }>('/home-scenes/settings')).enabled
  } catch {
    homeOn.value = true
  }
}
async function doImport() {
  if (!pick.value.length) return ElMessage.warning('至少选一个行业')
  importing.value = true
  try {
    const r = await post<ImportResult>('/skill-suites/industry/import', {
      ids: pick.value, scope_departments: pickDepts.value, experts: expertMode.value, scenes: withScenes.value,
    })
    const parts = [`新建套件 ${r.created_suites.length} 个`, `导入 / 升级技能 ${r.imported_skills.length} 个`]
    if (expertMode.value !== 'skip') {
      parts.push(`新建专家 ${r.created_experts.length} 位${expertMode.value === 'draft' && r.created_experts.length ? '（草稿，到「专家」里发布）' : ''}`)
    }
    if (withScenes.value) parts.push(`新建首页卡片 ${r.created_scenes.length} 张${r.created_scenes.length && !r.home_scenes_enabled ? '（首页场景总开关没开，员工暂时看不到）' : ''}`)
    // 结果里是编号，换成导入前看到的名字
    const list = industry.value ?? []
    const nameOf = new Map<string, string>()
    for (const t of list) {
      nameOf.set(`suite:${t.id}`, `${t.name}套件`)
      if (t.expert) nameOf.set(`expert:${t.expert.id}`, t.expert.name)
      for (const c of t.scenes ?? []) nameOf.set(`scene:${c.id}`, `「${c.title}」卡片`)
    }
    const kept = [
      ...r.existing_suites.map((i) => nameOf.get(`suite:${i}`) ?? i),
      ...r.existing_experts.map((i) => nameOf.get(`expert:${i}`) ?? i),
      ...r.existing_scenes.map((i) => nameOf.get(`scene:${i}`) ?? i),
    ]
    if (kept.length) parts.push(`已有的没改：${kept.join('、')}`)
    const lack = Object.values(r.missing_skills).flat()
    if (lack.length) parts.push(`技能库里没有、没放进套件：${[...new Set(lack)].join('、')}`)
    ElMessage({ type: lack.length ? 'warning' : 'success', message: parts.join('；'), duration: 8000 })
    industry.value = null
    emit('skills-changed')
    void load()
  } finally {
    importing.value = false
  }
}

const missing = (s: Suite) => s.skills.filter((n) => !skillNames.value.includes(n))
</script>

<template>
  <div class="panel">
    <div class="panel-title">
      <h3>技能套件 <small>按岗位把常用技能打成一包，员工在技能广场一键全部安装</small></h3>
      <span>
        <el-button :icon="Download" @click="openIndustry">导入行业套件</el-button>
        <el-button type="primary" :icon="Plus" @click="open()">新建套件</el-button>
      </span>
    </div>
    <p v-if="!loading && !suites.length" class="empty">还没有套件。可以先「导入行业套件」（通用办公、电商、外贸、设计、编程、数据、人事、财务、法务、项目质量、生产、培训、内容），也可以自己建。比如「质检员」= 质检日报 + Excel 统计 + 图片处理，「跟单员」= 订单跟进 + 邮件 + 翻译。</p>
    <div class="grid" v-loading="loading">
      <div v-for="s in suites" :key="s.id" class="suite" :class="{ off: !s.enabled }">
        <div class="cover" :style="{ background: THEME_COLORS[s.theme]?.[0], color: THEME_COLORS[s.theme]?.[1] }">
          <strong>{{ s.name }}</strong>
          <span class="icon-name">{{ ICON_NAMES[s.icon] ?? s.icon }}</span>
        </div>
        <p class="desc">{{ s.description || '没有说明' }}</p>
        <div class="tags">
          <el-tag v-for="n in s.skills" :key="n" size="small" :type="missing(s).includes(n) ? 'danger' : 'info'">{{ n }}</el-tag>
        </div>
        <p v-if="missing(s).length" class="warn">技能库里已经没有：{{ missing(s).join('、') }}，员工端不会显示</p>
        <div class="foot">
          <span>{{ s.skills.length }} 个技能 · {{ s.scope_departments.length ? s.scope_departments.join('、') : '全公司' }}</span>
          <span class="spacer" />
          <el-switch :model-value="s.enabled" size="small" @change="(v: string | number | boolean) => toggle(s, Boolean(v))" />
          <el-button link type="primary" @click="open(s)">编辑</el-button>
          <el-button link type="danger" @click="remove(s)">删除</el-button>
        </div>
      </div>
    </div>

    <el-dialog :model-value="!!industry" title="导入行业套件" width="760px" top="5vh" class="industry-dialog" @close="industry = null">
      <p class="hint-block">随服务端发布的现成能力：通用办公、电商、外贸、设计、编程开发、数据分析、人事行政、财务、法务合规、项目质量、生产制造、教育培训、内容创作，包括技能、套件，部分行业还带行业专家和首页卡片（更多通用专家和专家团在「专家 → 导入专家库」）。点「导入」才会放进来，已有的都不覆盖；导入后可以像自己建的一样编辑、停用、删除。</p>
      <el-alert v-if="allDone" type="success" :closable="false" show-icon class="mb" title="这些套件都已经导入过了。要调整到「全部技能」「专家」「首页场景」里改；删掉某样后再打开这里，可以只补回删掉的。" />
      <div class="industry">
        <div v-for="t in industry ?? []" :key="t.id" class="industry-item" :class="{ on: pick.includes(t.id), done: done(t) }"
             role="checkbox" :aria-checked="pick.includes(t.id)" :aria-disabled="done(t)" :tabindex="done(t) ? -1 : 0"
             @click="togglePick(t)" @keydown.space.prevent="togglePick(t)">
          <div class="industry-head">
            <el-checkbox :model-value="pick.includes(t.id)" :disabled="done(t)" :class="{ invisible: done(t) }" @click.stop @change="togglePick(t)" />
            <span class="industry-badge" :style="tint(t.theme)">{{ t.name.slice(0, 2) }}</span>
            <span class="industry-title">
              <strong>{{ t.name }}</strong>
              <span class="desc">{{ t.description }}</span>
            </span>
            <el-tag v-if="done(t)" size="small" type="success" effect="plain" round>已全部导入</el-tag>
            <el-tag v-else-if="t.needs_repair" size="small" type="danger" effect="plain" round title="技能库里有记录，但服务器上的技能包文件不在了（员工安装会失败）。再导入一次会补上">技能包文件丢失</el-tag>
            <el-tag v-else-if="t.installed" size="small" type="warning" effect="plain" round>可补充</el-tag>
          </div>
          <div class="industry-rows">
            <div class="row">
              <span class="row-label">技能 {{ t.skills.length }}</span>
              <span class="chips">
                <span v-for="k in t.skills" :key="k.name" class="chip" :class="{ ok: k.in_library && !k.file_missing, bad: k.file_missing || (!k.bundled && !k.in_library) }"
                      :title="k.file_missing ? '技能包文件不在服务器上，导入时补上' : k.in_library ? `技能库里已有（${k.origin || '未知来源'} ${k.version}）` : k.bundled ? '导入时放进技能库' : '技能库里没有（内置技能被删过），不会放进套件'">
                  {{ k.name }}
                </span>
              </span>
            </div>
            <div v-if="t.expert" class="row">
              <span class="row-label">专家</span>
              <span class="expert">
                <span class="avatar">{{ t.expert.avatar }}</span>
                <strong>{{ t.expert.name }}</strong>
                <span class="muted" :title="t.expert.tagline">{{ t.expert.tagline }}</span>
                <span v-if="t.expert.exists" class="state ok">已有 · {{ EXPERT_STATUS[t.expert.status] ?? t.expert.status }}</span>
              </span>
            </div>
            <div v-if="t.scenes?.length" class="row">
              <span class="row-label">首页卡片</span>
              <span class="chips">
                <span v-for="c in t.scenes" :key="c.id" class="chip" :class="{ ok: c.exists }" :title="c.exists ? '已经导入过，不会重复建' : '导入时建好，范围和套件一样'">{{ c.title }}</span>
              </span>
            </div>
          </div>
        </div>
      </div>
      <div v-if="!allDone" class="options">
        <div class="option">
          <span class="option-label">给谁看</span>
          <div class="option-body">
            <el-select v-model="pickDepts" multiple clearable placeholder="不选 = 全公司" style="width: 100%">
              <el-option v-for="d in departments" :key="d" :value="d" :label="d" />
            </el-select>
            <span class="hint">新建的套件、专家、首页卡片只给这些部门；技能本身的使用范围在「全部技能」里另外设置</span>
          </div>
        </div>
        <div v-if="pickHasExpert" class="option">
          <span class="option-label">行业专家</span>
          <div class="option-body">
            <el-radio-group v-model="expertMode" size="small">
              <el-radio-button value="publish">建好并发布</el-radio-button>
              <el-radio-button value="draft">只建草稿</el-radio-button>
              <el-radio-button value="skip">不建</el-radio-button>
            </el-radio-group>
            <span class="hint">员工在「专家」里直接找他办事，会优先用本行业的技能。专家只写工作方式，不放宽任何权限</span>
          </div>
        </div>
        <div class="option">
          <span class="option-label">首页卡片</span>
          <div class="option-body">
            <el-checkbox v-model="withScenes">同时在首页「我想…」里放本行业的卡片</el-checkbox>
            <span class="hint">
              提示词已经写好；有行业专家的，员工点卡片直接进专家的对话。
              <template v-if="!homeOn"><b class="warn-text">首页场景总开关还没开</b>，卡片建好后要到「首页场景」里打开员工才看得到。</template>
            </span>
          </div>
        </div>
      </div>
      <template #footer>
        <span class="footer-note">{{ allDone ? '' : `已选 ${pick.length} 套` }}</span>
        <el-button @click="industry = null">{{ allDone ? '关闭' : '取消' }}</el-button>
        <el-button v-if="!allDone" type="primary" :loading="importing" :disabled="!pick.length" @click="doImport">导入</el-button>
      </template>
    </el-dialog>

    <el-dialog :model-value="!!dialog" :title="dialog?.isNew ? '新建套件' : '编辑套件'" width="620px" @close="dialog = null">
      <el-form v-if="dialog" label-width="90px">
        <el-form-item label="名称" required><el-input v-model="dialog.name" maxlength="20" placeholder="比如：质检员" /></el-form-item>
        <el-form-item v-if="dialog.isNew" label="编号"><el-input v-model="dialog.id" maxlength="40" placeholder="选填，小写字母和 -，比如 qc；不填自动生成" /></el-form-item>
        <el-form-item label="说明"><el-input v-model="dialog.description" type="textarea" :rows="2" maxlength="200" placeholder="一句话说明这个套件给谁用、能做什么" /></el-form-item>
        <el-form-item label="技能" required>
          <el-select v-model="dialog.skills" multiple filterable style="width: 100%" placeholder="从公司技能库里选">
            <el-option v-for="n in skillNames" :key="n" :value="n" :label="n" />
          </el-select>
        </el-form-item>
        <el-form-item label="封面颜色">
          <div class="swatches">
            <button v-for="t in meta.themes" :key="t" type="button" class="swatch" :class="{ on: dialog.theme === t }"
                    :style="{ background: THEME_COLORS[t]?.[1] }" :title="t" @click="dialog!.theme = t" />
          </div>
        </el-form-item>
        <el-form-item label="图标">
          <el-select v-model="dialog.icon" style="width: 160px">
            <el-option v-for="i in meta.icons" :key="i" :value="i" :label="ICON_NAMES[i] ?? i" />
          </el-select>
        </el-form-item>
        <el-form-item label="给谁看">
          <el-select v-model="dialog.scope_departments" multiple clearable placeholder="不选 = 全公司" style="width: 100%">
            <el-option v-for="d in departments" :key="d" :value="d" :label="d" />
          </el-select>
        </el-form-item>
        <el-form-item label="排序"><el-input-number v-model="dialog.sort" :min="0" :max="999" /><span class="hint">小的排前面</span></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="dialog = null">取消</el-button>
        <el-button type="primary" @click="save">保存</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.panel-title {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 12px;
}
.grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(280px, 1fr));
  gap: 14px;
  min-height: 60px;
}
.suite {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 10px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 12px;
}
.suite.off {
  opacity: 0.55;
}
.cover {
  display: flex;
  align-items: center;
  justify-content: space-between;
  height: 64px;
  padding: 0 16px;
  border-radius: 9px;
  font-size: 16px;
}
.icon-name {
  font-size: 12px;
  opacity: 0.7;
}
.desc,
.empty,
.hint {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.hint {
  margin-left: 8px;
}
.hint-block {
  margin: 0 0 12px;
  color: var(--el-text-color-secondary);
  font-size: 13px;
  line-height: 1.6;
}
.industry {
  display: grid;
  gap: 10px;
  max-height: 56vh;
  overflow-y: auto;
  padding-right: 2px;
}
.invisible {
  visibility: hidden;
}
.industry-item {
  padding: 12px 14px;
  border: 1px solid var(--el-border-color);
  border-radius: 12px;
  background: var(--el-bg-color);
  font-size: 13px;
  line-height: 1.5;
  cursor: pointer;
  transition: border-color 0.15s, background-color 0.15s;
}
.industry-item:hover:not(.done) {
  border-color: var(--el-color-primary-light-5);
}
.industry-item:focus-visible {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 2px;
}
.industry-item.on {
  border-color: var(--el-color-primary);
  background: color-mix(in srgb, var(--el-color-primary) 6%, var(--el-bg-color));
}
.industry-item.done {
  cursor: default;
  background: var(--el-fill-color-lighter);
}
.industry-head {
  display: flex;
  align-items: center;
  gap: 12px;
}
.industry-badge {
  flex: none;
  display: grid;
  place-items: center;
  width: 40px;
  height: 40px;
  border-radius: 10px;
  font-size: 13px;
  font-weight: 600;
}
.industry-title {
  display: flex;
  flex-direction: column;
  flex: 1;
  min-width: 0;
}
.industry-title strong {
  font-size: 14px;
  color: var(--el-text-color-primary);
}
.industry-rows {
  display: grid;
  gap: 6px;
  margin: 10px 0 0 26px; /* 和复选框后面的封面对齐 */
  padding-top: 10px;
  border-top: 1px dashed var(--el-border-color-lighter);
}
.row {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  min-width: 0;
}
.row-label {
  flex: none;
  width: 64px;
  padding-top: 2px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.chips {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  min-width: 0;
}
.chip {
  padding: 1px 8px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 6px;
  background: var(--el-fill-color-light);
  color: var(--el-text-color-regular);
  font-size: 12px;
}
.chip.ok::after {
  content: ' ✓';
  color: var(--el-color-success);
}
.chip.bad {
  border-color: var(--el-color-danger);
  color: var(--el-color-danger);
}
.expert {
  display: flex;
  align-items: center;
  gap: 6px;
  flex: 1;
  min-width: 0;
  font-size: 12px;
}
.expert .avatar {
  font-size: 16px;
  line-height: 1;
}
.expert strong {
  flex: none;
  color: var(--el-text-color-primary);
}
.expert .muted {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  color: var(--el-text-color-secondary);
  text-overflow: ellipsis;
  white-space: nowrap;
}
.state.ok {
  flex: none;
  color: var(--el-color-success);
}
.options {
  display: grid;
  gap: 14px;
  margin-top: 14px;
  padding: 14px 16px;
  border-radius: 12px;
  background: var(--el-fill-color-lighter);
}
.option {
  display: flex;
  gap: 12px;
}
.option-label {
  flex: none;
  width: 64px;
  padding-top: 5px;
  color: var(--el-text-color-regular);
  font-size: 13px;
  font-weight: 500;
}
.option-body {
  display: flex;
  flex-direction: column;
  gap: 6px;
  flex: 1;
  min-width: 0;
}
.option-body .hint {
  margin: 0;
}
.warn-text {
  color: var(--el-color-warning);
  font-weight: 500;
}
.footer-note {
  float: left;
  padding-top: 8px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.mb {
  margin-bottom: 12px;
}
.ml {
  margin-left: 6px;
}
.mt {
  margin-top: 14px;
}
.warn {
  margin: 0;
  color: var(--el-color-danger);
  font-size: 12px;
}
.tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}
.foot {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--el-text-color-secondary);
}
.spacer {
  flex: 1;
}
.swatches {
  display: flex;
  gap: 8px;
}
.swatch {
  width: 24px;
  height: 24px;
  border: 2px solid transparent;
  border-radius: 50%;
  cursor: pointer;
  outline: 2px solid transparent;
}
.swatch.on {
  outline-color: var(--el-color-primary);
  outline-offset: 2px;
}
</style>
