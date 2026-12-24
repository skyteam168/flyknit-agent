<script setup lang="ts">
/**
 * 首页场景卡片（docs/home-scenes.md）：员工端首页「我想…」里的卡片和快捷按钮。
 * - 总开关默认关：关着时员工端首页照旧（原来的「试试这些」），什么都不变；
 * - 卡片只是一段提示词和展示信息，不带任何权限：员工点了填进输入框，自己改完再发，所有确认照旧；
 * - 使用范围：部门 + 单台电脑，都不选 = 全公司（服务端过滤，范围外的员工端拿不到）；
 * - 「放到快捷按钮」：员工端首页快捷按钮最前面，每台电脑最多显示 3 个；
 * - 关联专家：员工点卡片直接进这位专家的对话（员工看不到这位专家时当普通卡片，服务端判断）；
 * - 中文必填，越南语、英语可选（员工端按界面语言显示，没填的用中文）；提示词里的 [方括号] 员工端会标蓝。
 */
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Download, Plus, Refresh } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { Department, Device, Expert, HomeScene, HomeSceneIn, HomeSceneMeta, HomeSceneText } from '@/api/types'

const list = ref<HomeScene[]>([])
const meta = ref<HomeSceneMeta>({ categories: [], kinds: [], icons: [], tones: [], templates: [] })
const departments = ref<Department[]>([])
const devices = ref<Device[]>([])
const experts = ref<Expert[]>([])
const enabled = ref(false)
const insights = ref({ weekly_report: false, workflow_hints: false, personal_assets: false })
const loading = ref(false)
const category = ref('all')

async function load() {
  loading.value = true
  try {
    const [s, l, m, d, v, e] = await Promise.all([
      api.homeSceneSettings(), api.homeScenes(), api.homeSceneMeta(), api.departments(), api.devices(), api.experts().catch(() => [] as Expert[]),
    ])
    experts.value = e
    enabled.value = s.enabled
    insights.value = { weekly_report: s.weekly_report, workflow_hints: s.workflow_hints, personal_assets: s.personal_assets }
    list.value = l
    meta.value = m
    departments.value = d
    devices.value = v
  } finally {
    loading.value = false
  }
}
onMounted(load)

const shown = computed(() => list.value.filter((x) => category.value === 'all' || x.category === category.value))
const catLabel = (v: string) => meta.value.categories.find((c) => c.value === v)?.label ?? v
const kindLabel = (v: string) => meta.value.kinds.find((c) => c.value === v)?.label ?? v
const expertName = (id: string) => experts.value.find((e) => e.id === id)?.name ?? id
const EXPERT_STATUS: Record<string, string> = { published: '', draft: '（草稿，员工看不到）', offline: '（已下线，员工看不到）' }
const quickCount = computed(() => list.value.filter((x) => x.quick && x.enabled).length)
const notImported = computed(() => {
  const have = new Set(list.value.map((x) => x.template).filter(Boolean))
  return meta.value.templates.filter((t) => !have.has(t.id)).length
})

function scopeText(n: HomeScene) {
  const parts: string[] = []
  if (n.scope_departments.length) parts.push(n.scope_departments.join('、'))
  if (n.scope_devices.length) parts.push(`${n.scope_devices.length} 台电脑`)
  return parts.join(' + ') || '全公司'
}
function deviceLabel(d: Device) {
  const who = d.owner || d.user_name
  return `${d.machine_name}${who ? ' · ' + who : ''}${d.department ? ' · ' + d.department : ''}`
}

async function toggle(v: boolean | string | number) {
  const on = !!v
  if (on && !list.value.some((x) => x.enabled)) {
    ElMessage.warning('还没有启用的卡片：先导入内置场景或新建一张，再打开')
    enabled.value = false
    return
  }
  try {
    enabled.value = (await api.setHomeSceneSettings({ enabled: on })).enabled
    ElMessage.success(on ? '已打开：员工端首页几秒内换成场景卡片，第一次打开会有新手引导' : '已关闭：员工端首页恢复原样')
  } catch {
    enabled.value = !on
  }
}

async function toggleInsight(key: 'weekly_report' | 'workflow_hints' | 'personal_assets', v: boolean | string | number) {
  const on = !!v
  try {
    const s = await api.setHomeSceneSettings({ [key]: on })
    insights.value = { weekly_report: s.weekly_report, workflow_hints: s.workflow_hints, personal_assets: s.personal_assets }
    ElMessage.success(on ? '已打开，员工端几秒内生效' : '已关闭')
  } catch {
    /* 失败时开关保持原样 */
  }
}

async function importAll() {
  const added = await api.importHomeScenes()
  ElMessage.success(added.length ? `导入了 ${added.length} 张内置场景，可以再改文字、范围` : '内置场景都已经导入过了')
  await load()
}

// ---------- 编辑 ----------
const emptyText = (): HomeSceneText => ({ title: '', description: '', prompt: '', needs: '' })
const blank = (): HomeSceneIn & { vi: HomeSceneText; en: HomeSceneText } => ({
  category: 'office', kind: 'prompt', expert_id: '', icon: 'doc', tone: 'indigo', title: '', description: '', prompt: '', needs: '',
  i18n: {}, quick: false, enabled: true, sort_order: 0, scope_departments: [], scope_devices: [],
  vi: emptyText(), en: emptyText(),
})
const form = reactive(blank())
const editId = ref<string | null>(null)
const editing = ref(false)
const saving = ref(false)
const lang = ref<'zh' | 'vi' | 'en'>('zh')

function openNew() {
  Object.assign(form, blank())
  editId.value = null
  lang.value = 'zh'
  editing.value = true
}
function openEdit(s: HomeScene) {
  Object.assign(form, blank(), {
    ...s,
    scope_departments: [...s.scope_departments],
    scope_devices: [...s.scope_devices],
    vi: { ...emptyText(), ...(s.i18n.vi ?? {}) },
    en: { ...emptyText(), ...(s.i18n.en ?? {}) },
  })
  editId.value = s.id
  lang.value = 'zh'
  editing.value = true
}

async function save() {
  if (!form.title.trim() || !form.prompt.trim()) {
    ElMessage.warning('中文的标题和提示词必填')
    lang.value = 'zh'
    return
  }
  const { vi, en, ...rest } = form
  const body: HomeSceneIn = { ...rest, i18n: { vi: { ...vi }, en: { ...en } } }
  saving.value = true
  try {
    if (editId.value) await api.updateHomeScene(editId.value, body)
    else await api.createHomeScene(body)
    ElMessage.success('已保存，员工端几秒内更新')
    editing.value = false
    await load()
  } finally {
    saving.value = false
  }
}

async function remove(s: HomeScene) {
  await ElMessageBox.confirm(`删除「${s.title}」？使用统计一起删掉，不能恢复。只想先不显示的话可以停用。`, '删除场景', { type: 'warning', confirmButtonText: '删除' })
  await api.deleteHomeScene(s.id)
  ElMessage.success('已删除')
  await load()
}

async function quickToggle(s: HomeScene, v: boolean | string | number) {
  const { id, template, author, uses_30d, created_at, updated_at, ...body } = s
  void template, author, uses_30d, created_at, updated_at
  await api.updateHomeScene(id, { ...body, quick: !!v })
  await load()
}
async function enabledToggle(s: HomeScene, v: boolean | string | number) {
  const { id, template, author, uses_30d, created_at, updated_at, ...body } = s
  void template, author, uses_30d, created_at, updated_at
  await api.updateHomeScene(id, { ...body, enabled: !!v })
  await load()
}

/** 当前语言页的文字（中文直接是表单字段，越南语、英语在 vi / en 里） */
const text = computed<HomeSceneText>(() => (lang.value === 'zh' ? form : lang.value === 'vi' ? form.vi : form.en))
const placeholders = computed(() => [...text.value.prompt.matchAll(/\[[^[\]\n]{1,40}\]/g)].map((m) => m[0]))
</script>

<template>
  <div class="page">
    <div class="head">
      <div>
        <h2>首页场景</h2>
        <p class="sub">员工端首页「我想…」里的卡片和快捷按钮。卡片只是一段提示词，员工点了填进输入框，改完自己发；不带任何权限，确认和审批照旧。</p>
      </div>
      <div class="actions">
        <el-button :icon="Refresh" @click="load">刷新</el-button>
        <el-button :icon="Download" :disabled="!notImported" @click="importAll">导入内置场景{{ notImported ? `（${notImported}）` : '' }}</el-button>
        <el-button type="primary" :icon="Plus" @click="openNew">新建场景</el-button>
      </div>
    </div>

    <el-card shadow="never" class="switch">
      <div class="switch-row">
        <el-switch :model-value="enabled" @change="toggle" />
        <div>
          <b>{{ enabled ? '已打开' : '已关闭（默认）' }}</b>
          <p class="muted">
            打开后员工端首页：按时段问好，「试试这些」换成这里的卡片（分类、要准备什么、本部门多少人在用），快捷按钮前面放标了「快捷」的卡片，第一次打开有三步新手引导。关着时首页和原来一样。
          </p>
        </div>
      </div>
      <div class="switch-row">
        <el-switch :model-value="insights.weekly_report" @change="(v) => toggleInsight('weekly_report', v)" />
        <div>
          <b>个人周报{{ insights.weekly_report ? '' : '（默认关）' }}</b>
          <p class="muted">
            每周一首页出一张卡片：上周 AI 帮他做了几件事、出了几份文稿 / 表格 / PPT、用了哪些技能，按经验值估算约省多少时间（标「估算」）。只在员工自己电脑上按本机记录算，不上传，后台看不到。和上面的卡片开关无关。
          </p>
        </div>
      </div>
      <div class="switch-row">
        <el-switch :model-value="insights.workflow_hints" @change="(v) => toggleInsight('workflow_hints', v)" />
        <div>
          <b>做完后提示存成常用流程{{ insights.workflow_hints ? '' : '（默认关）' }}</b>
          <p class="muted">
            同一类事做过几次（同一个技能用了 2 次以上，或说法很像的做了 3 次以上），或者本来就是日报 / 周报这类定期的事，做完后回答下面出一行小提示：「存成我的快捷指令」「每周自动做」。每个对话最多提示一次，员工可以点「不再提示」。只是打开编辑框，员工看过、点保存才会建。
          </p>
        </div>
      </div>
      <div class="switch-row">
        <el-switch :model-value="insights.personal_assets" @change="(v) => toggleInsight('personal_assets', v)" />
        <div>
          <b>个人资产（「我的」页面、存为模板）{{ insights.personal_assets ? '' : '（默认关）' }}</b>
          <p class="muted">
            员工端左侧多一个「我的」：快捷指令、我的模板、AI 学会的技能、AI 记住的偏好、收藏的文件、定时任务放在一起看、改、删。AI 做出来的文件下面多一个「存为我的模板」，以后选「按模板做」时模板作为附件发出，和员工自己附文件一样，不多给权限。都只存在员工自己电脑上，不上传；换电脑时迁移包会一起带走（要先打开安全中心的「数据迁移」）。
          </p>
        </div>
      </div>
    </el-card>

    <el-radio-group v-model="category" class="tabs">
      <el-radio-button value="all">全部（{{ list.length }}）</el-radio-button>
      <el-radio-button v-for="c in meta.categories" :key="c.value" :value="c.value">{{ c.label }}</el-radio-button>
    </el-radio-group>
    <p v-if="quickCount > 3" class="muted warn">已有 {{ quickCount }} 张标了「快捷」：每台电脑只显示排在前面的 3 张（按排序、范围）。</p>

    <el-table v-loading="loading" :data="shown" empty-text="还没有场景：点「导入内置场景」先放 32 张常用的（含各部门新员工常用的），再按公司情况改">
      <el-table-column label="场景" min-width="280">
        <template #default="{ row }">
          <div class="title-cell">
            <a class="title" @click="openEdit(row as HomeScene)">{{ row.title }}</a>
            <el-tag size="small" effect="plain">{{ catLabel(row.category) }}</el-tag>
            <el-tag v-if="row.expert_id" size="small" type="success">{{ expertName(row.expert_id) }}</el-tag>
            <el-tag v-else-if="row.kind !== 'prompt'" size="small" type="info">{{ kindLabel(row.kind) }}</el-tag>
          </div>
          <div class="muted clamp">{{ row.description || row.prompt }}</div>
        </template>
      </el-table-column>
      <el-table-column label="语言" width="96">
        <template #default="{ row }">
          中<template v-if="row.i18n.vi"> · 越</template><template v-if="row.i18n.en"> · 英</template>
        </template>
      </el-table-column>
      <el-table-column label="范围" min-width="130">
        <template #default="{ row }">{{ scopeText(row as HomeScene) }}</template>
      </el-table-column>
      <el-table-column label="近 30 天" width="96">
        <template #default="{ row }">{{ row.uses_30d }} 台</template>
      </el-table-column>
      <el-table-column label="排序" prop="sort_order" width="70" />
      <el-table-column label="快捷" width="76">
        <template #default="{ row }"><el-switch :model-value="row.quick" size="small" @change="(v) => quickToggle(row as HomeScene, v)" /></template>
      </el-table-column>
      <el-table-column label="启用" width="76">
        <template #default="{ row }"><el-switch :model-value="row.enabled" size="small" @change="(v) => enabledToggle(row as HomeScene, v)" /></template>
      </el-table-column>
      <el-table-column label="操作" width="120" fixed="right">
        <template #default="{ row }">
          <el-button link type="primary" @click="openEdit(row as HomeScene)">编辑</el-button>
          <el-button link type="danger" @click="remove(row as HomeScene)">删除</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-drawer v-model="editing" :title="editId ? '编辑场景' : '新建场景'" size="min(820px, 92vw)" :close-on-click-modal="false">
      <el-form label-width="96px">
        <el-form-item label="分类">
          <el-radio-group v-model="form.category">
            <el-radio-button v-for="c in meta.categories" :key="c.value" :value="c.value">{{ c.label }}</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="形态">
          <el-select v-model="form.kind" style="width: 160px">
            <el-option v-for="k in meta.kinds" :key="k.value" :label="k.label" :value="k.value" />
          </el-select>
          <span class="hint inline">只是卡片上的标签（技能 / 专家 / 套件 / 定时），提示词里写清楚要用什么</span>
        </el-form-item>
        <el-form-item label="关联专家">
          <el-select v-model="form.expert_id" clearable filterable placeholder="不关联：点了填进普通输入框" style="width: 320px"
                     @change="(v: string) => { if (v) form.kind = 'expert' }">
            <el-option v-for="e in experts" :key="e.id" :value="e.id" :label="`${e.avatar && e.avatar.length <= 4 ? e.avatar + ' ' : ''}${e.name}${EXPERT_STATUS[e.status] ?? ''}`" />
          </el-select>
          <span class="hint inline">员工点卡片直接进这位专家的对话；员工看不到这位专家（草稿、下线、不在范围）时当普通卡片</span>
        </el-form-item>
        <el-form-item label="图标">
          <div class="row">
            <el-select v-model="form.icon" style="width: 160px">
              <el-option v-for="i in meta.icons" :key="i" :label="i" :value="i" />
            </el-select>
            <el-radio-group v-model="form.tone">
              <el-radio-button v-for="t in meta.tones" :key="t" :value="t"><span class="tone" :class="t" /></el-radio-button>
            </el-radio-group>
          </div>
        </el-form-item>

        <el-form-item label="文字">
          <el-radio-group v-model="lang" size="small">
            <el-radio-button value="zh">中文（必填）</el-radio-button>
            <el-radio-button value="vi">越南语</el-radio-button>
            <el-radio-button value="en">英语</el-radio-button>
          </el-radio-group>
          <span class="hint inline">越南语、英语不填就显示中文</span>
        </el-form-item>
        <el-form-item label="标题" :required="lang === 'zh'">
          <el-input v-model="text.title" maxlength="40" show-word-limit placeholder="员工看得懂的一件事，比如：汇总本月考勤异常" />
        </el-form-item>
        <el-form-item label="一句话介绍">
          <el-input v-model="text.description" maxlength="120" show-word-limit placeholder="卡片上的第二行：做出来是什么" />
        </el-form-item>
        <el-form-item label="提示词" :required="lang === 'zh'">
          <el-input v-model="text.prompt" type="textarea" :rows="5" maxlength="4000" show-word-limit placeholder="点卡片后填进输入框的话。要员工换成自己内容的地方用 [方括号]，比如 [月份]" />
          <div class="hint">
            员工端会把 [方括号] 标蓝，按 Tab 跳到下一个。
            <template v-if="placeholders.length">这段里有：{{ placeholders.join('、') }}</template>
          </div>
        </el-form-item>
        <el-form-item label="要准备">
          <el-input v-model="text.needs" maxlength="40" show-word-limit placeholder="卡片上的「需要：…」，比如：考勤导出表；不用准备就不填" />
        </el-form-item>

        <el-form-item label="快捷按钮">
          <el-switch v-model="form.quick" />
          <span class="hint inline">放到员工端首页快捷按钮最前面（每台电脑最多 3 个，按排序）</span>
        </el-form-item>
        <el-form-item label="排序">
          <el-input-number v-model="form.sort_order" :min="-9999" :max="9999" />
          <span class="hint inline">小的在前</span>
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
        <el-form-item label="启用">
          <el-switch v-model="form.enabled" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editing = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="save">保存</el-button>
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
.muted {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.warn {
  margin-bottom: 8px;
  color: var(--el-color-warning);
}
.switch {
  margin-bottom: 12px;
}
.switch-row {
  display: flex;
  align-items: flex-start;
  gap: 12px;
}
.switch-row + .switch-row {
  margin-top: 14px;
  padding-top: 14px;
  border-top: 1px solid var(--el-border-color-lighter);
}
.switch-row p {
  margin-top: 2px;
}
.tabs {
  margin-bottom: 12px;
}
.title-cell {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}
.title {
  color: var(--el-color-primary);
  font-weight: 600;
  cursor: pointer;
}
.clamp {
  display: -webkit-box;
  overflow: hidden;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.hint {
  width: 100%;
  margin-top: 4px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.hint.inline {
  width: auto;
  margin: 0 8px;
}
.row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.tone {
  display: inline-block;
  width: 14px;
  height: 14px;
  border-radius: 4px;
  vertical-align: middle;
}
.tone.indigo {
  background: #3d46c9;
}
.tone.teal {
  background: #0f9b85;
}
.tone.amber {
  background: #c27803;
}
.tone.rose {
  background: #c2264b;
}
</style>
