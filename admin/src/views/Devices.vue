<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Promotion, Refresh, Search, MagicStick } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { AgentRun, Department, Device, DeviceAccess, MachineAgent, MachineAgentDetail } from '@/api/types'
import { auth } from '@/store/auth'
import { bytes, dateTime, isOnline, relative, short } from '@/utils/format'
import { agentOnline, kindLabel, statusMeta } from '@/utils/tasks'
import DispatchDialog from '@/components/DispatchDialog.vue'
import InstructionDialog from '@/components/InstructionDialog.vue'
import PolicyEditor from '@/components/PolicyEditor.vue'
import RoamingPerson from '@/components/RoamingPerson.vue'

type Row = Device & { agent: MachineAgent | null }

const devices = ref<Device[]>([])
const agents = ref<MachineAgent[]>([])
/** 安装说明里预填的服务器地址：就是打开后台用的这个 */
const serverUrl = location.origin
const todayTokens = ref(new Map<number, number>())
const loading = ref(false)
const keyword = ref('')
const state = ref<'all' | 'online' | 'offline' | 'disabled' | 'noagent' | 'portable' | 'oldagent'>('all')

const canDispatch = computed(() => !!auth.user?.can_dispatch && !auth.user?.must_change_password)

async function load() {
  loading.value = true
  try {
    const [list, usage, agentList] = await Promise.all([api.devices(), api.usage(1), api.agents().catch(() => [])])
    devices.value = list
    agents.value = agentList
    todayTokens.value = new Map(usage.filter((u) => u.device_id != null).map((u) => [u.device_id!, u.today_tokens]))
  } finally {
    loading.value = false
  }
}
onMounted(load)

/** 在线：最近 15 分钟连过服务端，且没有退出登录（退出登录的那条记录不会再上线） */
const live = (d: Device) => !d.signed_out_at && isOnline(d.last_seen)

// 删除不用了的设备记录（报废的电脑、退出登录后的旧记录）。限超级管理员；在线的不能删，要禁用请用停用
const canDelete = computed(() => !!auth.user?.is_owner && !auth.user?.must_change_password)
async function remove(d: Row) {
  await ElMessageBox.confirm(
    `删除「${d.machine_name}」（${d.user_name || '—'}）这条设备记录？它的 Token 用量统计、单独的额度和安全设置会一起删除；聊天和审计记录保留。` +
      '同一台电脑同一个员工重新登录时，服务端会自动沿用原来的记录，一般不需要手动删除。',
    '删除设备',
    { type: 'warning', confirmButtonText: '删除' },
  )
  await api.deleteDevice(d.id)
  devices.value = devices.value.filter((x) => x.id !== d.id)
  ElMessage.success('已删除')
}

// 按 machine_guid 把运维代理挂到对应设备上
const agentByGuid = computed(() => {
  const map = new Map<string, MachineAgent>()
  for (const a of agents.value) if (a.machine_guid) map.set(a.machine_guid, a)
  return map
})

const rows = computed<Row[]>(() =>
  devices.value.map((d) => ({ ...d, agent: d.machine_guid ? agentByGuid.value.get(d.machine_guid) ?? null : null })),
)

const counts = computed(() => ({
  all: rows.value.length,
  online: rows.value.filter((d) => !d.disabled && live(d)).length,
  offline: rows.value.filter((d) => !d.disabled && !live(d)).length,
  disabled: rows.value.filter((d) => d.disabled).length,
  // 这两类不会自动升级：要 IT 用安装程序装一次
  noagent: rows.value.filter((d) => !d.disabled && !d.signed_out_at && !d.agent).length,
  portable: rows.value.filter((d) => !d.disabled && !d.signed_out_at && d.install_kind === 'portable').length,
  // 代理比最新发布的版本旧：开了「运维代理自动升级」会跟着员工端升上来；更老的代理要先「搭桥」一次（见帮助中心）
  oldagent: rows.value.filter((d) => !d.disabled && !d.signed_out_at && !!d.agent?.outdated).length,
}))

const filtered = computed(() => {
  const q = keyword.value.trim().toLowerCase()
  return rows.value.filter((d) => {
    if (state.value === 'online' && (d.disabled || !live(d))) return false
    if (state.value === 'offline' && (d.disabled || live(d))) return false
    if (state.value === 'disabled' && !d.disabled) return false
    if (state.value === 'noagent' && (d.disabled || d.signed_out_at || d.agent)) return false
    if (state.value === 'portable' && (d.disabled || d.signed_out_at || d.install_kind !== 'portable')) return false
    if (state.value === 'oldagent' && (d.disabled || d.signed_out_at || !d.agent?.outdated)) return false
    if (!q) return true
    return [d.machine_name, d.user_name, d.owner, d.department, d.domain, d.ip_addresses, d.observed_ip, d.mac_address, d.client_version]
      .join(' ')
      .toLowerCase()
      .includes(q)
  })
})

async function toggle(d: Row) {
  const next = !d.disabled
  if (next) {
    await ElMessageBox.confirm(
      `停用「${d.machine_name}」后，这台电脑上的员工端将无法再调用模型，直到重新启用。`,
      '停用设备',
      { type: 'warning', confirmButtonText: '停用' },
    )
  }
  const updated = await api.setDeviceDisabled(d.id, next)
  d.disabled = updated.disabled
  ElMessage.success(next ? '已停用' : '已启用')
}

// ---------- 编辑台账（使用者、部门、备注） ----------
const editOpen = ref(false)
const editing = ref(false)
const editForm = reactive({ id: 0, machine_name: '', owner: '', department: '', note: '' })

// 部门只能从清单里选（「部门」页维护），写法统一，按部门的隔离才不会漏
const departments = ref<Department[]>([])
async function loadDepartments() {
  departments.value = await api.departments()
}

function openEdit(d: Row) {
  void loadDepartments()
  Object.assign(editForm, {
    id: d.id,
    machine_name: d.machine_name,
    owner: d.owner || '',
    department: d.department || '',
    note: d.note || '',
  })
  editOpen.value = true
}

async function saveEdit() {
  editing.value = true
  try {
    const updated = await api.updateDevice(editForm.id, {
      owner: editForm.owner,
      department: editForm.department,
      note: editForm.note,
    })
    const row = devices.value.find((x) => x.id === editForm.id)
    if (row) Object.assign(row, { owner: updated.owner, department: updated.department, note: updated.note })
    if (detailDevice.value?.id === editForm.id) {
      Object.assign(detailDevice.value, { owner: updated.owner, department: updated.department, note: updated.note })
    }
    editOpen.value = false
    ElMessage.success('已保存')
    if (detailDevice.value?.id === editForm.id) void loadAccess(editForm.id)
  } finally {
    editing.value = false
  }
}

const INSTALL_KIND: Record<string, string> = {
  managed: '安装程序（代理负责升级）',
  setup: '安装程序（没有代理，不会自动升级）',
  portable: '免安装版（不会自动升级）',
  mac: 'Mac 版（IT 发布 Mac 包后自动升级）',
  '': '—（员工端版本较旧，没有上报）',
}

const ips = (d: Device) => d.ip_addresses.split(/[,\s]+/).filter(Boolean)

function agentState(d: Row): { label: string; cls: string } {
  if (!d.agent) return { label: '未安装', cls: 'none' }
  if (d.agent.disabled) return { label: '已停用', cls: 'off' }
  return agentOnline(d.agent.last_seen) ? { label: '在线', cls: 'on' } : { label: '离线', cls: 'idle' }
}

// ---------- 多选下发 ----------
const selected = ref<Row[]>([])
const selectableAgents = computed(() => selected.value.filter((r) => r.agent && !r.agent.disabled))
const dispatchOpen = ref(false)

function openDispatch() {
  if (!selectableAgents.value.length) {
    ElMessage.warning('请先勾选已安装运维代理且未停用的电脑')
    return
  }
  dispatchOpen.value = true
}
const dispatchIds = computed(() => selectableAgents.value.map((r) => r.agent!.id))
const dispatchNames = computed(() => selectableAgents.value.map((r) => r.machine_name))

// ---------- 多选下发指令（给员工端 AI 助手，无需安装运维代理） ----------
const selectableDevices = computed(() => selected.value.filter((r) => !r.disabled))
const instructionOpen = ref(false)
function openInstruction() {
  if (!selectableDevices.value.length) {
    ElMessage.warning('请先勾选未停用的电脑')
    return
  }
  instructionOpen.value = true
}
const instructionIds = computed(() => selectableDevices.value.map((r) => r.id))
const instructionNames = computed(() => selectableDevices.value.map((r) => r.machine_name))

// ---------- 详情抽屉 ----------
const drawer = ref(false)
const detail = ref<MachineAgentDetail | null>(null)
const detailRuns = ref<AgentRun[]>([])
const detailLoading = ref(false)
const detailDevice = ref<Row | null>(null)

// ---------- 这台电脑能用什么、单独的安全设置 ----------
const access = ref<DeviceAccess | null>(null)
const canEditSecurity = computed(() => !!auth.user?.is_owner && !auth.user?.must_change_password)
const SOURCE_LABEL: Record<string, string> = { device: '这台电脑', department: '部门', global: '全厂', default: '默认' }

async function loadAccess(id: number) {
  access.value = null
  try {
    access.value = await api.deviceAccess(id)
  } catch {
    access.value = null
  }
}

/** 这台电脑单独设置之前生效的值：有部门就是部门这一层（含全厂），否则是全厂 */
async function loadDevicePolicy() {
  const device = detailDevice.value!
  if (!departments.value.length) await loadDepartments()
  const dept = departments.value.find((d) => d.name === device.department)
  const [policy, upper] = await Promise.all([
    api.devicePolicy(device.id),
    dept ? api.departmentPolicy(dept.id).then((p) => p.effective) : api.security().then((s) => s.effective),
  ])
  return { policy, inherited: upper }
}

const deviceOverrides = computed(() =>
  access.value ? Object.entries(access.value.security_sources).filter(([, src]) => src === 'device' || src === 'department') : [],
)

async function openDetail(d: Row) {
  detailDevice.value = d
  void loadAccess(d.id)
  drawer.value = true
  if (!d.agent) {
    detail.value = null
    detailRuns.value = []
    return
  }
  detailLoading.value = true
  try {
    const [info, runs] = await Promise.all([api.agent(d.agent.id), api.agentRuns(d.agent.id)])
    detail.value = info
    detailRuns.value = runs
  } finally {
    detailLoading.value = false
  }
}

// 防止连点下发好几条采集任务
const collecting = ref(false)
async function collectNow() {
  if (!detail.value || collecting.value) return
  collecting.value = true
  try {
    await api.createJob({ kind: 'collect_info', agent_ids: [detail.value.id] })
    ElMessage.success('已下发采集任务，稍后刷新查看')
    detailRuns.value = await api.agentRuns(detail.value.id)
  } finally {
    collecting.value = false
  }
}

async function toggleAgent(disabled: boolean) {
  if (!detail.value) return
  if (disabled) {
    await ElMessageBox.confirm('停用后这台电脑的运维代理将不再领取任何任务，待执行的任务也会取消。', '停用运维代理', {
      type: 'warning',
      confirmButtonText: '停用',
    })
  }
  const updated = await api.setAgentDisabled(detail.value.id, disabled)
  detail.value.disabled = updated.disabled
  const inList = agents.value.find((a) => a.id === updated.id)
  if (inList) inList.disabled = updated.disabled
  ElMessage.success(disabled ? '已停用' : '已启用')
}

// 台账里挑几项关键信息平铺展示
const inv = computed(() => (detail.value?.inventory ?? {}) as Record<string, any>)
const software = computed<any[]>(() => (Array.isArray(inv.value.software) ? inv.value.software : []))
const softwareFilter = ref('')
const filteredSoftware = computed(() => {
  const q = softwareFilter.value.trim().toLowerCase()
  if (!q) return software.value
  return software.value.filter((s) => `${s.name} ${s.publisher}`.toLowerCase().includes(q))
})

function summaryText(): string {
  const o = inv.value
  const parts: string[] = []
  if (o.cpu?.name) parts.push(o.cpu.name)
  if (o.memory?.total_gb) parts.push(`${o.memory.total_gb} GB 内存`)
  if (Array.isArray(o.disks)) {
    const total = o.disks.filter((d: any) => d.drive).reduce((s: number, d: any) => s + (d.size_gb || 0), 0)
    if (total) parts.push(`${Math.round(total)} GB 磁盘`)
  }
  return parts.join(' · ')
}
</script>

<template>
  <div class="page">
    <div class="page-head">
      <div>
        <h1>设备列表</h1>
        <p>装了员工端并注册过的电脑。最近 15 分钟内连过服务端的算在线；装了运维代理的可下发任务。</p>
      </div>
      <div class="toolbar">
        <el-input v-model="keyword" :prefix-icon="Search" placeholder="电脑名、用户、IP、MAC…" clearable style="width: 240px" />
        <el-button v-if="canDispatch" type="primary" :icon="Promotion" :disabled="!selectableAgents.length" @click="openDispatch">
          下发任务<template v-if="selectableAgents.length"> ({{ selectableAgents.length }})</template>
        </el-button>
        <el-button v-if="canDispatch" type="primary" :icon="MagicStick" plain :disabled="!selectableDevices.length" @click="openInstruction">
          下发指令<template v-if="selectableDevices.length"> ({{ selectableDevices.length }})</template>
        </el-button>
        <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
      </div>
    </div>

    <div class="panel">
      <el-radio-group v-model="state" class="filter">
        <el-radio-button value="all">全部 {{ counts.all }}</el-radio-button>
        <el-radio-button value="online">在线 {{ counts.online }}</el-radio-button>
        <el-radio-button value="offline">离线 {{ counts.offline }}</el-radio-button>
        <el-radio-button value="disabled">已停用 {{ counts.disabled }}</el-radio-button>
        <el-radio-button value="noagent">代理未安装 {{ counts.noagent }}</el-radio-button>
        <el-radio-button value="portable">免安装版 {{ counts.portable }}</el-radio-button>
        <el-radio-button value="oldagent">代理版本旧 {{ counts.oldagent }}</el-radio-button>
      </el-radio-group>

      <el-table
        :data="filtered"
        v-loading="loading"
        empty-text="没有符合条件的设备"
        row-key="id"
        @selection-change="(v: Row[]) => (selected = v)"
      >
        <el-table-column v-if="canDispatch" type="selection" width="44" :selectable="(row: Row) => !row.disabled" />
        <el-table-column label="电脑" min-width="190" prop="machine_name" sortable>
          <template #default="{ row }">
            <div class="who">
              <span class="dot" :class="row.disabled ? 'off' : live(row as Row) ? 'on' : ''" />
              <div>
                <strong>{{ row.machine_name }}</strong>
                <el-tooltip v-if="row.signed_out_at" :content="`员工于 ${dateTime(row.signed_out_at)} 退出登录，这条记录不会再上线`" placement="top">
                  <el-tag size="small" type="info" class="signed-out">已退出登录</el-tag>
                </el-tooltip>
                <el-tooltip v-if="row.install_kind === 'portable'" content="zip 免安装版：没有运维代理，不会自动升级。用安装程序覆盖安装一次即可（员工的数据不受影响）" placement="top">
                  <el-tag size="small" type="warning" class="signed-out">免安装版</el-tag>
                </el-tooltip>
                <small>{{ row.owner || row.user_name || '—' }}<template v-if="row.department"> · {{ row.department }}</template><template v-if="row.domain"> @ {{ row.domain }}</template></small>
              </div>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="运维代理" width="110">
          <template #default="{ row }">
            <span class="agent-tag" :class="agentState(row as Row).cls">{{ agentState(row as Row).label }}</span>
            <el-tooltip v-if="(row as Row).agent?.outdated" :content="`代理 v${(row as Row).agent?.agent_version}，比最新发布的版本旧`" placement="top">
              <el-tag size="small" type="warning" class="old-agent">旧</el-tag>
            </el-tooltip>
          </template>
        </el-table-column>
        <el-table-column label="IP 地址" min-width="150">
          <template #default="{ row }">
            <div class="ips">
              <code v-for="ip in ips(row as Device)" :key="ip">{{ ip }}</code>
              <span v-if="!ips(row as Device).length" class="muted">—</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="版本" width="90" prop="client_version" sortable>
          <template #default="{ row }">{{ row.client_version ? `v${row.client_version}` : '—' }}</template>
        </el-table-column>
        <el-table-column label="最后在线" width="150" prop="last_seen" sortable>
          <template #default="{ row }">
            <el-tooltip :content="dateTime(row.last_seen)" placement="top">
              <span>{{ relative(row.last_seen) }}</span>
            </el-tooltip>
            <!-- 看门狗心跳：有任务在跑；有任务在跑却十几分钟没心跳 = 失联（关机、断网或程序崩了） -->
            <div v-if="row.stalled">
              <el-tooltip :content="`最后心跳 ${dateTime(row.heartbeat_at ?? null)}`" placement="top">
                <el-tag size="small" type="danger">失联（有任务在跑）</el-tag>
              </el-tooltip>
            </div>
            <div v-else-if="row.running_count" class="running-hint">进行中 {{ row.running_count }} 个任务</div>
          </template>
        </el-table-column>
        <el-table-column label="今日 Token" width="100" align="right">
          <template #default="{ row }">{{ short(todayTokens.get(row.id) ?? 0) }}</template>
        </el-table-column>
        <el-table-column width="240" align="right" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="openEdit(row as Row)">编辑</el-button>
            <el-button link type="primary" @click="openDetail(row as Row)">详情</el-button>
            <el-button v-if="canDelete && !live(row as Row)" link type="danger" @click="remove(row as Row)">删除</el-button>
            <el-switch :model-value="!row.disabled" style="margin-left: 8px" @update:model-value="toggle(row as Row)" />
          </template>
        </el-table-column>
      </el-table>
    </div>

    <DispatchDialog v-model="dispatchOpen" :agent-ids="dispatchIds" :agent-names="dispatchNames" @dispatched="load" />
    <InstructionDialog v-model="instructionOpen" :device-ids="instructionIds" :device-names="instructionNames" @dispatched="load" />

    <el-dialog v-model="editOpen" :title="`编辑台账 · ${editForm.machine_name}`" width="440px" :close-on-click-modal="false">
      <el-form label-position="top">
        <el-form-item label="使用者">
          <el-input v-model="editForm.owner" maxlength="50" placeholder="这台电脑的实际使用人" />
        </el-form-item>
        <el-form-item label="部门">
          <el-select v-model="editForm.department" filterable clearable placeholder="不属于任何部门" style="width: 100%">
            <el-option v-for="d in departments" :key="d.id" :label="d.name" :value="d.name" />
          </el-select>
          <small class="form-tip">
            部门决定这台电脑能用哪些技能、专家、连接器，以及部门的安全设置。清单在
            <router-link to="/departments">「部门」</router-link>页维护。
          </small>
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="editForm.note" type="textarea" :rows="3" maxlength="200" show-word-limit placeholder="位置、用途等（可选）" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editOpen = false">取消</el-button>
        <el-button type="primary" :loading="editing" @click="saveEdit">保存</el-button>
      </template>
    </el-dialog>

    <el-drawer v-model="drawer" :title="detailDevice?.machine_name" size="620px">
      <div v-if="detailDevice" v-loading="detailLoading" class="detail">
        <div class="meta">
          <div><label>使用者</label><span>{{ detailDevice.owner || '—' }}</span></div>
          <div><label>部门</label><span>{{ detailDevice.department || '—' }}</span></div>
          <div><label>Windows 账号</label><span>{{ detailDevice.user_name || '—' }}</span></div>
          <div><label>系统</label><span>{{ detailDevice.os_version || '—' }}</span></div>
          <div><label>安装方式</label><span>{{ INSTALL_KIND[detailDevice.install_kind || ''] }}</span></div>
          <div><label>WebView2</label><span>{{ detailDevice.webview_version || '—' }}</span></div>
          <div><label>MAC</label><code>{{ detailDevice.mac_address || '—' }}</code></div>
          <div><label>设备标识</label><code class="muted">{{ detailDevice.machine_guid || '—' }}</code></div>
          <div v-if="detailDevice.note" class="note"><label>备注</label><span>{{ detailDevice.note }}</span></div>
        </div>

        <section class="block">
          <h3>这台电脑能用的 <small>按部门和使用范围算出来的，和员工端拿到的一致</small></h3>
          <el-alert
            v-if="access && !access.department_known"
            type="warning"
            :closable="false"
            show-icon
            :title="`部门「${access.department}」不在部门清单里，按部门限定的东西这台电脑都用不了。到「编辑台账」里重新选一下部门。`"
            style="margin-bottom: 8px"
          />
          <div v-if="access" class="access">
            <div><label>技能 {{ access.skills.length }}</label><span>{{ access.skills.join('、') || '—' }}</span></div>
            <div><label>专家 {{ access.experts.length }}</label><span>{{ access.experts.map((e) => e.name).join('、') || '—' }}</span></div>
            <div><label>连接器 {{ access.mcp.length }}</label><span>{{ access.mcp.map((v) => v.name).join('、') || '—' }}</span></div>
            <div v-if="deviceOverrides.length">
              <label>安全设置</label>
              <span>
                <el-tag v-for="[key, src] in deviceOverrides" :key="key" size="small" :type="src === 'device' ? 'warning' : 'info'" class="src-tag">
                  {{ access.security[key]?.title }}：{{ SOURCE_LABEL[src] }}
                </el-tag>
              </span>
            </div>
          </div>
        </section>

        <RoamingPerson :device="detailDevice" :devices="devices" @changed="load" />

        <section class="block">
          <h3>安全设置（这台电脑单独） <small>优先于部门和全厂</small></h3>
          <PolicyEditor
            layer="这台电脑"
            upper="部门 / 全厂"
            :can-edit="canEditSecurity"
            :reload-key="detailDevice.id + ':' + detailDevice.department"
            :load="loadDevicePolicy"
            :save="(body) => api.setDevicePolicy(detailDevice!.id, body)"
            :clear="() => api.clearDevicePolicy(detailDevice!.id)"
            @saved="loadAccess(detailDevice!.id)"
          />
        </section>

        <template v-if="detailDevice.agent">
          <div class="agent-bar">
            <div>
              <span class="agent-tag" :class="agentState(detailDevice).cls">代理{{ agentState(detailDevice).label }}</span>
              <small>v{{ detail?.agent_version || detailDevice.agent.agent_version || '—' }}<template v-if="detailDevice.agent.outdated">（比最新发布的版本旧）</template> · 最后心跳 {{ relative(detailDevice.agent.last_seen) }}</small>
              <small v-if="detailDevice.agent.self_update_failed" class="self-update-failed">
                自动升级到 v{{ detailDevice.agent.self_update_failed }} 失败，已换回原版本（同一个版本失败两次就不再试，原因看这台电脑的 C:\ProgramData\Flyknit\agent.log）
              </small>
            </div>
            <div v-if="canDispatch" class="agent-actions">
              <el-button size="small" :loading="collecting" @click="collectNow">立即采集</el-button>
              <el-button
                size="small"
                :type="detail?.disabled ? 'success' : 'danger'"
                plain
                @click="toggleAgent(!detail?.disabled)"
              >{{ detail?.disabled ? '启用代理' : '停用代理' }}</el-button>
            </div>
          </div>

          <section class="block">
            <h3>硬件概况 <small v-if="detail?.inventory_at">采集于 {{ dateTime(detail.inventory_at) }}</small></h3>
            <p v-if="summaryText()" class="summary">{{ summaryText() }}</p>
            <el-empty v-else :image-size="60" description="还没有采集过信息，点「立即采集」" />
          </section>

          <section v-if="Array.isArray(inv.disks) && inv.disks.length" class="block">
            <h3>磁盘</h3>
            <div v-for="(d, i) in inv.disks.filter((x: any) => x.drive)" :key="i" class="disk">
              <span>{{ d.drive }} {{ d.label || '' }}</span>
              <el-progress
                :percentage="d.size_gb ? Math.round(((d.size_gb - (d.free_gb || 0)) / d.size_gb) * 100) : 0"
                :stroke-width="12"
              />
              <small>剩余 {{ d.free_gb }} / {{ d.size_gb }} GB</small>
            </div>
          </section>

          <section v-if="software.length" class="block">
            <h3>已装软件 <small>{{ software.length }} 项</small></h3>
            <el-input v-model="softwareFilter" :prefix-icon="Search" placeholder="筛选软件" size="small" clearable style="margin-bottom: 8px" />
            <el-table :data="filteredSoftware" size="small" max-height="240">
              <el-table-column label="名称" prop="name" show-overflow-tooltip />
              <el-table-column label="版本" prop="version" width="120" />
              <el-table-column label="发行商" prop="publisher" width="140" show-overflow-tooltip />
            </el-table>
          </section>

          <section class="block">
            <h3>最近任务</h3>
            <el-empty v-if="!detailRuns.length" :image-size="60" description="还没有执行过任务" />
            <el-timeline v-else>
              <el-timeline-item
                v-for="r in detailRuns"
                :key="r.id"
                :type="statusMeta(r.status).type === 'danger' ? 'danger' : statusMeta(r.status).type === 'success' ? 'success' : 'primary'"
                :timestamp="dateTime(r.created_at)"
              >
                <strong>{{ r.title || kindLabel(r.kind) }}</strong>
                <el-tag :type="statusMeta(r.status).type" size="small" effect="plain" style="margin-left: 6px">
                  {{ statusMeta(r.status).label }}
                </el-tag>
                <pre v-if="r.output" class="run-output">{{ r.output }}</pre>
              </el-timeline-item>
            </el-timeline>
          </section>
        </template>
        <div v-else class="no-agent">
          <el-empty description="这台电脑还没有安装运维代理，无法下发任务" :image-size="90" />
          <div class="agent-howto">
            <p>
              <strong>运维代理和员工端是两个程序。</strong>员工端（FlyknitBuddy）以员工身份运行，聊天和「指令中心」下发的指令靠它执行；
              运维代理（FlyknitAgent）是以 SYSTEM 身份运行的 Windows 服务，「任务中心」的装软件、收集硬件和软件清单靠它。
              员工端装好不代表代理装好了。
            </p>
            <p v-if="detailDevice.install_kind === 'portable'">
              <strong>这台电脑用的是免安装版（zip）。</strong>免安装版本身就不带代理，也不会自动升级。
              用安装程序在这台电脑上覆盖安装一次即可，员工的对话、记忆、设置都在各自的 <code>%APPDATA%\Flyknit</code> 里，不受影响。
              不想再有人装免安装版，可以在「发布」页的产品页下载里勾选「只提供安装程序」。
            </p>
            <p>
              <strong>推荐：</strong>在「发布」页下载<strong>安装程序 .exe</strong>，在这台电脑上用管理员身份运行，员工端和代理一起装好。
            </p>
            <p>
              <strong>已经装了代理（服务里 FlyknitAgent 在运行）这里还显示未安装：</strong>代理连不上服务器，没注册上。
              最常见的是下载安装包时服务器地址填成了 localhost、127.0.0.1 或后台开发服务器的 5180 端口——员工电脑上这些地址都连不到服务器。
              改成员工电脑能访问的地址重新下载安装包、重新安装即可（员工端会自动按新地址重新登录）。
              原因写在这台电脑的 <code>C:\ProgramData\Flyknit\agent.log</code> 里。
            </p>
            <p>也可以只装代理：在 IT 的电脑上发布代理，再在这台电脑上用<strong>管理员身份</strong>运行安装脚本（也可以放进组策略的计算机启动脚本批量装）：</p>
            <pre>cd client
powershell -ExecutionPolicy Bypass -File scripts\publish-agent.ps1
# 把 client\dist\agent 拷到这台电脑，管理员 PowerShell 里：
powershell -ExecutionPolicy Bypass -File install-agent.ps1 `
  -ServerUrl "{{ serverUrl }}" -EnrollmentKey "服务端 .env 里的 FLYKNIT_ENROLLMENT_KEY"</pre>
            <p class="muted">装好后一分钟内这里会显示「代理在线」，按设备标识（{{ detailDevice.machine_guid || '—' }}）自动对上这台电脑。</p>
          </div>
        </div>
      </div>
    </el-drawer>
  </div>
</template>

<style scoped>
.no-agent {
  margin-top: 8px;
}
.agent-howto {
  padding: 12px 14px;
  border-radius: 8px;
  background: var(--el-fill-color-light);
  font-size: 13px;
  line-height: 1.7;
}
.agent-howto p {
  margin: 0 0 8px;
}
.agent-howto pre {
  margin: 0 0 8px;
  padding: 10px 12px;
  overflow-x: auto;
  border-radius: 6px;
  background: var(--el-bg-color);
  font-family: ui-monospace, Consolas, monospace;
  font-size: 12px;
  white-space: pre;
}
.signed-out {
  margin-left: 6px;
  vertical-align: 1px;
}
.filter {
  margin-bottom: 14px;
}
.who {
  display: flex;
  gap: 10px;
  align-items: center;
}
.who > div {
  display: flex;
  flex-direction: column;
  min-width: 0;
  line-height: 1.35;
}
.who strong {
  font-weight: 500;
}
.who small {
  color: var(--ink-faint);
  font-size: 12px;
}
.dot {
  flex: none;
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--line-strong);
}
.dot.on {
  background: var(--thread);
  box-shadow: 0 0 0 3px var(--thread-wash);
}
.dot.off {
  background: var(--red);
}
.ips {
  display: flex;
  flex-direction: column;
  line-height: 1.4;
}
.old-agent {
  margin-left: 4px;
}
.self-update-failed {
  display: block;
  color: var(--el-color-danger);
}
.agent-tag {
  font-size: 12px;
  padding: 2px 8px;
  border-radius: 10px;
  background: var(--cloth-sunk);
  color: var(--ink-faint);
}
.agent-tag.on {
  background: var(--thread-wash);
  color: var(--thread);
}
.agent-tag.idle {
  background: var(--cloth-sunk);
  color: var(--ink);
}
.agent-tag.off {
  background: #fde7e7;
  color: var(--red);
}
.agent-tag.none {
  opacity: 0.6;
}
.detail {
  display: flex;
  flex-direction: column;
  gap: 18px;
}
.meta {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 10px 20px;
}
.meta > div {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.meta .note {
  grid-column: 1 / -1;
}
.meta label {
  color: var(--ink-faint);
  font-size: 12px;
}
.agent-bar {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 12px 14px;
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
}
.agent-bar small {
  color: var(--ink-faint);
  font-size: 12px;
  margin-left: 8px;
}
.block h3 {
  font-size: 14px;
  font-weight: 600;
  margin: 0 0 10px;
}
.block h3 small {
  color: var(--ink-faint);
  font-weight: 400;
  margin-left: 6px;
}
.summary {
  margin: 0;
  color: var(--ink);
}
.disk {
  margin-bottom: 10px;
}
.disk span {
  font-size: 13px;
}
.disk small {
  color: var(--ink-faint);
  font-size: 12px;
}
.run-output {
  margin: 6px 0 0;
  padding: 8px 10px;
  background: var(--cloth-sunk);
  border-radius: var(--r-sm);
  font-size: 12px;
  white-space: pre-wrap;
  word-break: break-word;
  max-height: 120px;
  overflow: auto;
}
.form-tip {
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.5;
}
.access {
  display: grid;
  gap: 6px;
  font-size: 13px;
}
.access > div {
  display: flex;
  gap: 10px;
}
.access label {
  flex: none;
  width: 84px;
  color: var(--el-text-color-secondary);
}
.src-tag {
  margin: 0 4px 4px 0;
}
.running-hint {
  color: var(--el-color-primary);
  font-size: 12px;
}
</style>
