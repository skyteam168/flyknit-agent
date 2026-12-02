<script setup lang="ts">
/**
 * 技能套件（docs/skill-market.md）：把几个技能打成一包，员工在技能广场「全部安装」。
 * 套件只是清单，技能能不能装照旧按技能自己的使用范围算；员工看不到的技能不会因为在套件里就能装。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Plus } from '@element-plus/icons-vue'
import { del, get, post, put } from '@/api/http'
import type { Skill } from '@/api/types'

const props = defineProps<{ skills: Skill[] }>()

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
const missing = (s: Suite) => s.skills.filter((n) => !skillNames.value.includes(n))
</script>

<template>
  <div class="panel">
    <div class="panel-title">
      <h3>技能套件 <small>按岗位把常用技能打成一包，员工在技能广场一键全部安装</small></h3>
      <el-button type="primary" :icon="Plus" @click="open()">新建套件</el-button>
    </div>
    <p v-if="!loading && !suites.length" class="empty">还没有套件。比如「质检员」= 质检日报 + Excel 统计 + 图片处理，「跟单员」= 订单跟进 + 邮件 + 翻译。</p>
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
