<script setup lang="ts">
/**
 * 服务端执行池（docs/server-runner-design.md）：一台或几台 Linux 服务器上的 flyknit runner，
 * 在一次性 Docker 容器里跑不碰员工电脑的任务。第一期只接回归评测（题集里勾「交给执行池」）。
 * 新建节点拿一次性登记码（只显示这一次、1 小时内有效），节点用它换令牌；停用 / 删除后令牌立刻作废。
 */
import { onMounted, onUnmounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Plus, Refresh } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { RunnerNode } from '@/api/types'

const list = ref<RunnerNode[]>([])
const queued = ref(0)
const loading = ref(false)
const code = ref<{ name: string; code: string; expires: string | null } | null>(null)

async function load() {
  loading.value = true
  try {
    const r = await api.runners()
    list.value = r.items
    queued.value = r.queued
  } finally {
    loading.value = false
  }
}
let timer: number | undefined
onMounted(() => {
  load()
  timer = window.setInterval(load, 15000)
})
onUnmounted(() => window.clearInterval(timer))

const dateTime = (s: string | null) => (s ? new Date(s.endsWith('Z') || s.includes('+') ? s : s + 'Z').toLocaleString() : '')

function showCode(n: RunnerNode) {
  code.value = { name: n.name, code: n.register_code ?? '', expires: n.register_expires }
}

async function add() {
  const { value } = await ElMessageBox.prompt('给这台服务器起个名字（比如机房的编号）', '添加执行节点', {
    inputPattern: /\S/,
    inputErrorMessage: '名称不能为空',
  })
  const n = await api.createRunner({ name: value.trim(), max_parallel: 2 })
  showCode(n)
  await load()
}

async function reissue(n: RunnerNode) {
  await ElMessageBox.confirm(
    `重新登记「${n.name}」：现在的令牌立刻作废，它手上没做完的任务记失败。换了服务器、令牌丢了时用。`,
    '重新登记',
    { type: 'warning' },
  )
  showCode(await api.runnerCode(n.id))
  await load()
}

async function setParallel(n: RunnerNode) {
  const { value } = await ElMessageBox.prompt('同时最多跑几个任务（每个任务一个容器，1～8）', n.name, {
    inputValue: String(n.max_parallel),
    inputPattern: /^[1-8]$/,
    inputErrorMessage: '填 1 到 8',
  })
  await api.updateRunner(n.id, { max_parallel: Number(value) })
  await load()
}

async function toggle(n: RunnerNode) {
  if (!n.disabled) {
    await ElMessageBox.confirm(`停用「${n.name}」？它的令牌立刻不认，手上没做完的任务记失败。`, '停用', { type: 'warning' })
  }
  await api.updateRunner(n.id, { disabled: !n.disabled })
  ElMessage.success(n.disabled ? '已启用' : '已停用')
  await load()
}

async function remove(n: RunnerNode) {
  await ElMessageBox.confirm(`删除执行节点「${n.name}」？`, '删除', { type: 'warning' })
  await api.deleteRunner(n.id)
  ElMessage.success('已删除')
  await load()
}

async function copy(text: string) {
  await navigator.clipboard.writeText(text)
  ElMessage.success('已复制')
}
</script>

<template>
  <div class="page">
    <div class="page-head">
      <div>
        <h1>执行池</h1>
        <p>
          公司服务器上的执行节点：在一次性 Docker 容器里跑不碰员工电脑的任务，员工电脑关机也照样做。目前只接回归评测
          （在题集里勾「交给执行池」）。容器里没有任何员工电脑的文件、浏览器、电脑操作、密码和连接器，需要确认的操作一律拒绝；
          还要在安全中心打开「服务端执行池」。部署步骤见帮助中心「执行池」。
        </p>
      </div>
      <div class="toolbar">
        <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="add">添加执行节点</el-button>
      </div>
    </div>

    <el-alert v-if="queued" type="info" :closable="false" show-icon :title="`有 ${queued} 道题在排队等执行节点来领`" style="margin-bottom: 12px" />

    <div class="panel">
      <el-table v-loading="loading" :data="list" empty-text="还没有执行节点。点「添加执行节点」拿登记码，再到服务器上部署">
        <el-table-column label="节点" min-width="160">
          <template #default="{ row }">
            <strong>{{ row.name }}</strong>
            <div class="muted">编号 {{ row.id }}<span v-if="row.version"> · 版本 {{ row.version }}</span></div>
          </template>
        </el-table-column>
        <el-table-column label="状态" min-width="160">
          <template #default="{ row }">
            <el-tag v-if="row.disabled" type="info" size="small">已停用</el-tag>
            <el-tag v-else-if="!row.registered" type="warning" size="small">等待登记</el-tag>
            <el-tag v-else :type="row.online ? 'success' : 'danger'" size="small">{{ row.online ? '在线' : '不在线' }}</el-tag>
            <div v-if="row.last_seen" class="muted">最后联系 {{ dateTime(row.last_seen) }}</div>
            <div v-else-if="row.register_expires" class="muted">登记码 {{ dateTime(row.register_expires) }} 前有效</div>
          </template>
        </el-table-column>
        <el-table-column label="任务" width="140">
          <template #default="{ row }">正在跑 {{ row.running }} / 最多 {{ row.max_parallel }}</template>
        </el-table-column>
        <el-table-column label="添加" min-width="150">
          <template #default="{ row }">
            {{ row.created_by }}
            <div class="muted">{{ dateTime(row.created_at) }}</div>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="300" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="setParallel(row as RunnerNode)">并发</el-button>
            <el-button link @click="reissue(row as RunnerNode)">重新登记</el-button>
            <el-button link @click="toggle(row as RunnerNode)">{{ row.disabled ? '启用' : '停用' }}</el-button>
            <el-button link type="danger" @click="remove(row as RunnerNode)">删除</el-button>
          </template>
        </el-table-column>
      </el-table>
    </div>

    <el-dialog :model-value="!!code" title="登记码（只显示这一次）" width="620px" @close="code = null">
      <template v-if="code">
        <p>在要做执行节点的 Linux 服务器上（装好 Docker），{{ code.expires ? dateTime(code.expires) + ' 前' : '1 小时内' }}运行：</p>
        <pre class="cmd">flyknit runner --server {{ '<服务端地址>' }} --register {{ code.code }}</pre>
        <el-button size="small" @click="copy(code.code)">复制登记码</el-button>
        <p class="muted">
          登记成功后节点「{{ code.name }}」会显示「在线」。登记码只能用一次；过期了点「重新登记」再拿一个。
          用 Docker Compose 部署时把它填进 FLYKNIT_RUNNER_REGISTER（见帮助中心「执行池」）。
        </p>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.muted {
  color: var(--el-text-color-secondary);
  font-size: 12px;
}
.cmd {
  background: var(--el-fill-color-light);
  padding: 10px 12px;
  border-radius: 6px;
  white-space: pre-wrap;
  word-break: break-all;
}
</style>
