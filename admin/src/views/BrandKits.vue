<script setup lang="ts">
/**
 * 品牌素材库（docs/brand-kits.md）：IT 配好公司 / 部门的 Logo、标准色、字体和规范，
 * 员工端办事做图、写文案时照着来（render_image 能直接用 Logo）。总开关默认关；范围在服务端执行。
 * 素材只是参考资料，不带任何权限。
 */
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Delete, Plus, Refresh, Upload } from '@element-plus/icons-vue'
import { api } from '@/api'
import { del, get, post, put, request, upload } from '@/api/http'
import type { Department, Device } from '@/api/types'

interface Color { name: string; hex: string; usage: string }
interface Font { name: string; usage: string; fallback: string }
interface Asset { id: string; name: string; kind: string; mime: string; size: number; width: number; height: number }
interface Kit {
  id: string
  name: string
  description: string
  colors: Color[]
  fonts: Font[]
  guidelines: string
  assets: Asset[]
  enabled: boolean
  sort_order: number
  scope_departments: string[]
  scope_devices: number[]
  author: string
  updated_at: string
}

const BASE = '/brand-kits'
const enabled = ref(false)
const kits = ref<Kit[]>([])
const departments = ref<Department[]>([])
const devices = ref<Device[]>([])
const loading = ref(false)
/** 素材预览：要带登录令牌，只能先下载成 blob 再显示 */
const thumbs = reactive<Record<string, string>>({})

async function thumb(kitId: string, a: Asset) {
  const key = `${kitId}/${a.id}`
  if (thumbs[key]) return
  try {
    const resp = await request<Response>(`${BASE}/${kitId}/assets/${a.id}`, { raw: true, silent: true })
    thumbs[key] = URL.createObjectURL(await resp.blob())
  } catch {
    /* 预览失败不影响别的 */
  }
}
onBeforeUnmount(() => Object.values(thumbs).forEach((u) => URL.revokeObjectURL(u)))

async function load() {
  loading.value = true
  try {
    const [s, list, d, v] = await Promise.all([
      get<{ enabled: boolean }>(`${BASE}/settings`), get<Kit[]>(BASE), api.departments(), api.devices(),
    ])
    enabled.value = s.enabled
    kits.value = list
    departments.value = d
    devices.value = v
    list.forEach((k) => k.assets.forEach((a) => void thumb(k.id, a)))
  } finally {
    loading.value = false
  }
}
onMounted(load)

async function toggle(v: string | number | boolean) {
  const on = Boolean(v)
  if (on) {
    await ElMessageBox.confirm('打开后，员工端办事做图、写文案时会按这里的品牌素材来（范围内的电脑才有）。', '打开品牌素材库', { type: 'info' })
  }
  enabled.value = (await put<{ enabled: boolean }>(`${BASE}/settings`, { enabled: on })).enabled
  ElMessage.success(on ? '已打开，员工端几秒内同步' : '已关闭，员工端会删掉本机缓存')
}

function scopeText(k: Kit) {
  const parts = []
  if (k.scope_departments.length) parts.push(k.scope_departments.join('、'))
  if (k.scope_devices.length) parts.push(`${k.scope_devices.length} 台电脑`)
  return parts.length ? parts.join(' + ') : '全公司'
}
function deviceLabel(d: Device) {
  const who = d.owner || d.user_name
  return `${d.machine_name}${who ? ' · ' + who : ''}${d.department ? ' · ' + d.department : ''}`
}

// ---------- 编辑 ----------
const form = ref<(Kit & { isNew: boolean }) | null>(null)
const saving = ref(false)
function blank(): Kit & { isNew: boolean } {
  return {
    id: '', name: '', description: '', colors: [{ name: '主色', hex: '#1D4ED8', usage: '' }], fonts: [], guidelines: '', assets: [],
    enabled: true, sort_order: kits.value.length, scope_departments: [], scope_devices: [], author: '', updated_at: '', isNew: true,
  }
}
function openNew() {
  form.value = blank()
}
function openEdit(k: Kit) {
  form.value = JSON.parse(JSON.stringify({ ...k, isNew: false }))
}
function body(f: Kit) {
  return {
    id: f.id, name: f.name, description: f.description,
    colors: f.colors.filter((c) => c.hex), fonts: f.fonts.filter((x) => x.name.trim()), guidelines: f.guidelines,
    enabled: f.enabled, sort_order: f.sort_order, scope_departments: f.scope_departments, scope_devices: f.scope_devices,
  }
}
async function save(close = true) {
  const f = form.value
  if (!f) return
  if (!f.name.trim()) return ElMessage.warning('请填写名称')
  saving.value = true
  try {
    const saved = f.isNew ? await post<Kit>(BASE, body(f)) : await put<Kit>(`${BASE}/${f.id}`, body(f))
    ElMessage.success('已保存')
    if (close) form.value = null
    else form.value = { ...JSON.parse(JSON.stringify(saved)), isNew: false }
    void load()
  } finally {
    saving.value = false
  }
}
async function remove(k: Kit) {
  await ElMessageBox.confirm(`删除「${k.name}」和它的 ${k.assets.length} 个文件？员工端会删掉本机缓存。`, '删除品牌素材', { type: 'warning' })
  await del(`${BASE}/${k.id}`)
  void load()
}

// ---------- 文件 ----------
const uploadKind = ref<'logo' | 'image'>('logo')
const fileInput = ref<HTMLInputElement>()
async function pickFile(e: Event) {
  const f = form.value
  const input = e.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!f || !file) return
  if (file.size > 5 * 1024 * 1024) return ElMessage.warning('文件最大 5 MB')
  const fd = new FormData()
  fd.append('file', file)
  fd.append('name', file.name.replace(/\.[^.]+$/, ''))
  fd.append('kind', uploadKind.value)
  const asset = await upload<Asset>(`${BASE}/${f.id}/assets`, fd)
  f.assets.push(asset)
  void thumb(f.id, asset)
  void load()
}
async function removeAsset(a: Asset) {
  const f = form.value
  if (!f) return
  await del(`${BASE}/${f.id}/assets/${a.id}`)
  f.assets = f.assets.filter((x) => x.id !== a.id)
  void load()
}
const kb = (n: number) => (n >= 1024 * 1024 ? `${(n / 1024 / 1024).toFixed(1)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`)
const assetFull = computed(() => (form.value?.assets.length ?? 0) >= 12)
</script>

<template>
  <div class="page">
    <div class="head">
      <div>
        <h2>品牌素材</h2>
        <p class="sub">公司 / 部门的 Logo、标准色、字体和规范。员工端办事做海报、图片、PPT、对外文案时照着来，排版成图能直接用 Logo。只是参考资料，不带任何权限。</p>
      </div>
      <div class="actions">
        <el-button :icon="Refresh" @click="load">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openNew">新建品牌素材</el-button>
      </div>
    </div>

    <el-card shadow="never" class="switch">
      <div class="switch-row">
        <el-switch :model-value="enabled" @change="toggle" />
        <div>
          <b>{{ enabled ? '已打开' : '已关闭（默认）' }}</b>
          <p class="muted">打开后范围内的电脑把素材同步到本机，办事时放进 AI 的参考资料。关着时员工端拿不到，已同步的本机缓存会删掉。</p>
        </div>
      </div>
    </el-card>

    <p v-if="!loading && !kits.length" class="empty">还没有品牌素材。新建一套「公司品牌」放主 Logo 和标准色；子品牌、海外品牌可以再建一套，只给对应部门。</p>
    <div v-loading="loading" class="grid">
      <div v-for="k in kits" :key="k.id" class="kit" :class="{ off: !k.enabled }">
        <div class="logos">
          <template v-for="a in k.assets.slice(0, 3)" :key="a.id">
            <img v-if="thumbs[`${k.id}/${a.id}`]" :src="thumbs[`${k.id}/${a.id}`]" :alt="a.name" />
          </template>
          <span v-if="!k.assets.length" class="muted">还没有 Logo</span>
        </div>
        <div class="kit-body">
          <a class="title" @click="openEdit(k)">{{ k.name }}</a>
          <p class="muted clamp">{{ k.description || k.guidelines || '没有说明' }}</p>
          <div class="swatches">
            <span v-for="c in k.colors" :key="c.hex + c.name" class="swatch" :style="{ background: c.hex }" :title="`${c.name} ${c.hex}`" />
          </div>
          <div class="foot">
            <span class="muted">{{ k.assets.length }} 个文件 · {{ k.fonts.length }} 种字体 · {{ scopeText(k) }}</span>
            <span class="spacer" />
            <el-tag v-if="!k.enabled" size="small" type="info">停用</el-tag>
            <el-button link type="primary" @click="openEdit(k)">编辑</el-button>
            <el-button link type="danger" @click="remove(k)">删除</el-button>
          </div>
        </div>
      </div>
    </div>

    <el-drawer :model-value="!!form" :title="form?.isNew ? '新建品牌素材' : `编辑：${form?.name}`" size="640px" @close="form = null">
      <el-form v-if="form" label-width="88px">
        <el-form-item label="名称" required><el-input v-model="form.name" maxlength="60" placeholder="比如：公司品牌、海外品牌" /></el-form-item>
        <el-form-item label="说明"><el-input v-model="form.description" maxlength="300" placeholder="一句话：什么时候用这套" /></el-form-item>

        <el-form-item label="标准色">
          <div class="rows">
            <div v-for="(c, i) in form.colors" :key="i" class="row">
              <el-color-picker v-model="c.hex" :predefine="['#1D4ED8', '#0F766E', '#DC2626', '#F59E0B', '#111827', '#FFFFFF']" />
              <el-input v-model="c.hex" style="width: 110px" placeholder="#RRGGBB" />
              <el-input v-model="c.name" style="width: 110px" placeholder="主色" maxlength="30" />
              <el-input v-model="c.usage" placeholder="用在哪：标题、按钮…" maxlength="60" />
              <el-button :icon="Delete" link @click="form.colors.splice(i, 1)" />
            </div>
            <el-button v-if="form.colors.length < 12" size="small" @click="form.colors.push({ name: '', hex: '', usage: '' })">加一个颜色</el-button>
          </div>
        </el-form-item>

        <el-form-item label="字体">
          <div class="rows">
            <div v-for="(f, i) in form.fonts" :key="i" class="row">
              <el-input v-model="f.name" style="width: 150px" placeholder="思源黑体" maxlength="60" />
              <el-input v-model="f.usage" style="width: 120px" placeholder="标题 / 正文" maxlength="60" />
              <el-input v-model="f.fallback" placeholder="没装时用：Microsoft YaHei" maxlength="60" />
              <el-button :icon="Delete" link @click="form.fonts.splice(i, 1)" />
            </div>
            <el-button v-if="form.fonts.length < 6" size="small" @click="form.fonts.push({ name: '', usage: '', fallback: '' })">加一种字体</el-button>
            <span class="hint">只写名字：员工电脑上装了这个字体才用得上，没装就用「没装时用」的字体。</span>
          </div>
        </el-form-item>

        <el-form-item label="规范要点">
          <el-input v-model="form.guidelines" type="textarea" :rows="6" maxlength="4000" show-word-limit
                    placeholder="比如：Logo 四周留白不少于 Logo 高度的一半；深色背景用反白 Logo；不要拉伸、加阴影、改颜色；对外文案语气专业、简洁，不用网络流行语。" />
        </el-form-item>

        <el-form-item label="文件">
          <div class="rows">
            <p v-if="form.isNew" class="hint">先保存，再上传文件。</p>
            <template v-else>
              <div v-for="a in form.assets" :key="a.id" class="asset">
                <span class="asset-thumb"><img v-if="thumbs[`${form.id}/${a.id}`]" :src="thumbs[`${form.id}/${a.id}`]" :alt="a.name" /></span>
                <span class="asset-meta">
                  <b>{{ a.name }}</b>
                  <small class="muted">{{ a.kind === 'logo' ? 'Logo' : '图片' }} · {{ a.mime.replace('image/', '').replace('+xml', '').replace('jpeg', 'jpg').toUpperCase() }} · {{ a.width && a.height ? `${a.width}×${a.height} · ` : '' }}{{ kb(a.size) }}</small>
                </span>
                <el-button :icon="Delete" link type="danger" @click="removeAsset(a)" />
              </div>
              <div class="row">
                <el-radio-group v-model="uploadKind" size="small">
                  <el-radio-button value="logo">Logo</el-radio-button>
                  <el-radio-button value="image">其他图片</el-radio-button>
                </el-radio-group>
                <el-button size="small" :icon="Upload" :disabled="assetFull" @click="fileInput?.click()">上传</el-button>
                <input ref="fileInput" type="file" accept=".png,.jpg,.jpeg,.webp,.svg" hidden @change="pickFile" />
              </div>
              <span class="hint">PNG / JPG / WEBP / SVG，每个最大 5 MB，一套最多 12 个。建议放横版、竖版、反白三种 Logo，文件名就是 AI 看到的名字。带脚本的 SVG 会被拒收。</span>
            </template>
          </div>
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
          <span class="hint">一台电脑最多用 3 套：指定电脑的排最前，其次是部门的，最后是全公司的。</span>
        </el-form-item>
        <el-form-item label="启用"><el-switch v-model="form.enabled" /></el-form-item>
        <el-form-item label="排序"><el-input-number v-model="form.sort_order" :min="0" :max="999" /><span class="hint inline">同一档里小的排前面</span></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="form = null">取消</el-button>
        <el-button v-if="form?.isNew" :loading="saving" @click="save(false)">保存并上传文件</el-button>
        <el-button type="primary" :loading="saving" @click="save()">保存</el-button>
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
.switch {
  margin-bottom: 12px;
}
.switch-row {
  display: flex;
  align-items: flex-start;
  gap: 12px;
}
.grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(300px, 1fr));
  gap: 14px;
  min-height: 60px;
  margin-top: 12px;
}
.kit {
  display: flex;
  flex-direction: column;
  overflow: hidden;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 12px;
}
.kit.off {
  opacity: 0.55;
}
.logos {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 14px;
  height: 92px;
  padding: 12px;
  background: repeating-conic-gradient(var(--el-fill-color-light) 0 25%, var(--el-bg-color) 0 50%) 0 0 / 16px 16px;
}
.logos img {
  max-width: 30%;
  max-height: 64px;
  object-fit: contain;
}
.kit-body {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 10px 12px;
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
.swatches {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}
.swatch {
  width: 22px;
  height: 22px;
  border: 1px solid var(--el-border-color);
  border-radius: 6px;
}
.foot {
  display: flex;
  align-items: center;
  gap: 4px;
}
.spacer {
  flex: 1;
}
.rows {
  display: flex;
  flex-direction: column;
  gap: 8px;
  width: 100%;
}
.row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.row .el-input:last-of-type {
  flex: 1;
  min-width: 120px;
}
.asset {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 6px 8px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 8px;
}
.asset-thumb {
  display: grid;
  flex: none;
  place-items: center;
  width: 64px;
  height: 40px;
  border-radius: 6px;
  background: repeating-conic-gradient(var(--el-fill-color-light) 0 25%, var(--el-bg-color) 0 50%) 0 0 / 10px 10px;
}
.asset-thumb img {
  max-width: 60px;
  max-height: 36px;
  object-fit: contain;
}
.asset-meta {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}
</style>
