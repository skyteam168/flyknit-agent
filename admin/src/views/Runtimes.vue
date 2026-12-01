<script setup lang="ts">
/**
 * 运行环境（docs/runtime-pack.md）：IT 上传便携版 Python / Node.js / Git，员工端自动下载到自己的用户目录，
 * AI 跑脚本时就不会再说「这台电脑没装 Python」然后换别的办法绕。总开关默认关。
 * 只管「有」：运行脚本、装包照旧按员工端的命令确认规则来。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Refresh, Upload as UploadIcon } from '@element-plus/icons-vue'
import { del, get, put, upload } from '@/api/http'

interface Item {
  version: string
  file: string
  format: string
  sha256: string
  size: number
  uploaded_by: string
  uploaded_at: string
}
interface Conf {
  enabled: boolean
  pip_index: string
  npm_registry: string
  items: Record<string, Item>
  known: Record<string, { title: string; hint: string }>
  max_mb: number
}

const conf = ref<Conf | null>(null)
const loading = ref(false)
const saving = ref(false)

async function load() {
  loading.value = true
  try {
    conf.value = await get<Conf>('/runtimes')
  } finally {
    loading.value = false
  }
}
onMounted(load)

async function save() {
  if (!conf.value) return
  saving.value = true
  try {
    conf.value = await put<Conf>('/runtimes', { enabled: conf.value.enabled, pip_index: conf.value.pip_index, npm_registry: conf.value.npm_registry })
    ElMessage.success('已保存，员工端会马上拿到新设置')
  } finally {
    saving.value = false
  }
}

// ---------- 上传 ----------
const dialog = ref<{ name: string; version: string; file: File | null; progress: number } | null>(null)
function openUpload(name: string) {
  dialog.value = { name, version: conf.value?.items[name]?.version ?? '', file: null, progress: 0 }
}
function pick(e: Event) {
  if (dialog.value) dialog.value.file = (e.target as HTMLInputElement).files?.[0] ?? null
}
async function doUpload() {
  const d = dialog.value
  if (!d?.file) return ElMessage.warning('请选择文件')
  if (!d.version.trim()) return ElMessage.warning('请填版本号')
  const fd = new FormData()
  fd.append('name', d.name)
  fd.append('version', d.version.trim())
  fd.append('file', d.file)
  await upload('/runtimes/upload', fd, (p) => (d.progress = p))
  ElMessage.success('已上传')
  dialog.value = null
  void load()
}
async function remove(name: string) {
  await ElMessageBox.confirm(`删除 ${conf.value?.known[name]?.title}？员工电脑上已经装好的不会删，只是不再下发新的。`, '删除', { type: 'warning' })
  await del(`/runtimes/${name}`)
  void load()
}

const rows = computed(() => Object.keys(conf.value?.known ?? {}).map((name) => ({ name })))
const mb = (n: number) => (n / 1024 / 1024).toFixed(1) + ' MB'
const LINKS: Record<string, { label: string; url: string }[]> = {
  python: [{ label: 'python-build-standalone（选 x86_64-pc-windows-msvc-install_only.tar.gz）', url: 'https://github.com/astral-sh/python-build-standalone/releases' }],
  node: [{ label: 'Node.js 官网（选 Windows 64 位 .zip）', url: 'https://nodejs.org/zh-cn/download' }],
  git: [{ label: 'Git for Windows（选 MinGit-x.y.z-64-bit.zip）', url: 'https://github.com/git-for-windows/git/releases' }],
}
</script>

<template>
  <div class="page">
    <div class="page-head">
      <div>
        <h1>运行环境</h1>
        <p>
          很多员工电脑没有装 Python、Node.js，AI 写了脚本跑不了，只好换别的办法，又慢又不稳。在这里上传便携版，员工端会自动下载到员工自己的用户目录（不需要管理员权限），
          AI 运行的命令、连接器都能直接用。运行脚本、安装第三方包照旧按员工端的确认规则来，不放宽任何安全规则。
        </p>
      </div>
      <el-button :icon="Refresh" :loading="loading" @click="load" />
    </div>

    <template v-if="conf">
      <div class="panel">
        <el-form label-width="140px">
          <el-form-item label="下发给员工端">
            <el-switch v-model="conf.enabled" />
            <span class="muted inline">打开后，员工端几分钟内自动下载并启用；关掉后不再使用（已下载的文件留在员工电脑上，再打开时不用重新下）</span>
          </el-form-item>
          <el-form-item label="pip 镜像">
            <el-input v-model="conf.pip_index" placeholder="选填，比如 https://mirrors.aliyun.com/pypi/simple （公司有内网镜像就填内网的）" />
          </el-form-item>
          <el-form-item label="npm 镜像">
            <el-input v-model="conf.npm_registry" placeholder="选填，比如 https://registry.npmmirror.com" />
          </el-form-item>
          <el-form-item>
            <el-button type="primary" :loading="saving" @click="save">保存</el-button>
          </el-form-item>
        </el-form>
      </div>

      <div class="panel">
        <el-table :data="rows" row-key="name">
          <el-table-column label="运行环境" width="140">
            <template #default="{ row }"><strong>{{ conf.known[row.name].title }}</strong></template>
          </el-table-column>
          <el-table-column label="当前版本" min-width="260">
            <template #default="{ row }">
              <template v-if="conf.items[row.name]">
                {{ conf.items[row.name].version }} · {{ mb(conf.items[row.name].size) }} · {{ conf.items[row.name].format }}
                <div class="muted">SHA-256 {{ conf.items[row.name].sha256.slice(0, 16) }}… · {{ conf.items[row.name].uploaded_by }} {{ new Date(conf.items[row.name].uploaded_at).toLocaleString('zh-CN', { hour12: false }) }}</div>
              </template>
              <span v-else class="muted">还没有上传</span>
            </template>
          </el-table-column>
          <el-table-column label="用什么包" min-width="320">
            <template #default="{ row }">
              <div class="muted">{{ conf.known[row.name].hint }}</div>
              <a v-for="l in LINKS[row.name]" :key="l.url" :href="l.url" target="_blank" rel="noopener" class="link">{{ l.label }}</a>
            </template>
          </el-table-column>
          <el-table-column label="" width="170" align="right">
            <template #default="{ row }">
              <el-button size="small" :icon="UploadIcon" @click="openUpload(row.name)">{{ conf.items[row.name] ? '换版本' : '上传' }}</el-button>
              <el-button v-if="conf.items[row.name]" size="small" link type="danger" @click="remove(row.name)">删除</el-button>
            </template>
          </el-table-column>
        </el-table>
      </div>
    </template>

    <el-dialog :model-value="!!dialog" :title="`上传 ${dialog ? conf?.known[dialog.name]?.title : ''}`" width="520px" @close="dialog = null">
      <el-form v-if="dialog" label-width="80px">
        <el-form-item label="版本号"><el-input v-model="dialog.version" placeholder="比如 3.13.1" maxlength="40" /></el-form-item>
        <el-form-item label="文件"><input type="file" accept=".zip,.tar.gz,.tgz" @change="pick" /></el-form-item>
        <p class="muted">.zip 或 .tar.gz，最大 {{ conf?.max_mb }} MB。服务端会算 SHA-256，员工端下载后核对，对不上不用。</p>
        <el-progress v-if="dialog.progress > 0 && dialog.progress < 100" :percentage="dialog.progress" />
      </el-form>
      <template #footer>
        <el-button @click="dialog = null">取消</el-button>
        <el-button type="primary" @click="doUpload">上传</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.muted {
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.inline {
  margin-left: 10px;
}
.link {
  display: block;
  font-size: 12px;
  color: var(--el-color-primary);
}
.panel {
  margin-bottom: 16px;
}
</style>
