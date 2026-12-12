<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox, type UploadFile, type UploadRawFile } from 'element-plus'
import { Download, Link, QuestionFilled, Refresh, Upload } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { EnrollmentTicket, LandingDownload, Release, ReleasePlatform } from '@/api/types'
import { auth } from '@/store/auth'
import { bytes, dateTime, relative } from '@/utils/format'

// 发布一个版本，全厂电脑会自己发现、下载、校验、装上。这是这里影响面最大的一页，
// 所以上传和发布分两步：传完先停住，确认无误再发。
const releases = ref<Release[]>([])
const loading = ref(false)

// 换掉的是员工电脑上正在跑的程序本身，比下发一条运维指令重得多
const canPublish = computed(() => !!auth.user?.is_owner && !auth.user?.must_change_password)
// 员工端分系统发：Windows 一条线（安装包、运维代理都跟它走），Mac 两种芯片各一条
const PLATFORM_NAME: Record<ReleasePlatform, string> = { windows: 'Windows', 'macos-arm64': 'Mac（Apple 芯片）', 'macos-x64': 'Mac（Intel）' }
const platformOf = (r: Release): ReleasePlatform => r.platform ?? 'windows'
const current = computed(() => releases.value.find((r) => r.published && platformOf(r) === 'windows'))
const currentMac = computed(() => releases.value.filter((r) => r.published && platformOf(r) !== 'windows'))
const missing = computed(() => releases.value.filter((r) => r.published && r.file_missing).map((r) => r.version))

async function load() {
  loading.value = true
  try {
    releases.value = await api.releases()
    if (canPublish.value) tickets.value = await api.tickets()
    landing.value = await api.landing()
    if (!landingUrl.value) landingUrl.value = landing.value.server_url || (unreachableReason(window.location.origin) ? '' : window.location.origin)
  } finally {
    loading.value = false
  }
}

// ---------- 员工端安装包（带服务器地址和安装凭证） ----------
// 员工解压运行后直接点「登录」：域账号一键，本机账号输入 Windows 密码。不用再告诉他们服务器地址和注册密钥
const tickets = ref<EnrollmentTicket[]>([])
const packageDialog = ref(false)
// target：Windows 的两种格式，或者某个芯片的 Mac 开通包
const packageForm = reactive({ server_url: '', label: '', target: 'exe' as 'exe' | 'zip' | 'macos-arm64' | 'macos-x64' })
const macPublished = (p: ReleasePlatform) => currentMac.value.some((r) => platformOf(r) === p)
const downloading = ref(false)

/**
 * 员工电脑连不上的地址：localhost / 127.x 在员工电脑上指的是它自己；5180 是后台开发服务器（npm run dev）的端口，
 * 关掉它代理和员工端就都断了。安装包里写的就是这个地址，写错了装好的电脑全都连不上服务器。
 */
function unreachableReason(url: string): string {
  let u: URL
  try {
    u = new URL(url.trim())
  } catch {
    return ''
  }
  const host = u.hostname.replace(/^\[|\]$/g, '').toLowerCase()
  if (host === 'localhost' || host.endsWith('.localhost') || host.startsWith('127.') || host === '::1' || host === '0.0.0.0') {
    return `「${u.host}」在员工电脑上指的是员工电脑自己，不是服务器`
  }
  if (u.port === '5180') return '5180 是后台开发服务器（npm run dev）的端口，不是服务端的端口'
  return ''
}

// ---------- 产品页下载 ----------
// 产品页就是服务端的首页（http://服务器:8000/）。打开后员工在产品页点「下载」就能拿到最新版，装好直接登录
const landing = ref<LandingDownload | null>(null)
const landingUrl = ref('')
const landingSaving = ref(false)
const landingPage = computed(() => `${window.location.origin}/`)

async function toggleLanding(enabled: boolean) {
  if (enabled) {
    const reason = unreachableReason(landingUrl.value)
    if (!/^https?:\/\/[^\s/]+/.test(landingUrl.value.trim())) return ElMessage.warning('先填员工电脑访问服务器用的地址，如 http://10.0.0.5:8000')
    if (reason) return ElMessage.warning(`这个地址员工电脑连不上：${reason}`)
    await ElMessageBox.confirm(
      '打开后，能打开产品页的人都能下载员工端并登录（安装包里带一张专用安装凭证，可以随时停用或更换）。确定打开？',
      '开放产品页下载',
      { type: 'warning', confirmButtonText: '打开' },
    )
  }
  landingSaving.value = true
  try {
    landing.value = await api.setLanding(enabled, landingUrl.value.trim())
    ElMessage.success(enabled ? '产品页已开放下载' : '产品页已停止下载')
    tickets.value = await api.tickets()
  } finally {
    landingSaving.value = false
  }
}

/** 只提供安装程序：免安装版（zip）没有运维代理，装上以后不能自动升级，后台也管不了 */
async function setInstallerOnly(value: boolean) {
  if (!landing.value) return
  landingSaving.value = true
  try {
    landing.value = await api.setLanding(landing.value.enabled, landing.value.server_url, value)
    ElMessage.success(value ? '产品页只提供安装程序' : '产品页同时提供安装程序和免安装版')
  } finally {
    landingSaving.value = false
  }
}

async function rotateLanding() {
  await ElMessageBox.confirm('换一张新的安装凭证：旧凭证停用，已经登录的电脑不受影响；之前从产品页下载、还没安装的包将无法登录。', '更换凭证', {
    type: 'warning',
    confirmButtonText: '更换',
  })
  landingSaving.value = true
  try {
    landing.value = await api.rotateLanding()
    ElMessage.success('已更换')
    tickets.value = await api.tickets()
  } finally {
    landingSaving.value = false
  }
}

function openPackage() {
  // 默认用上次下载时填的地址；没有就用打开后台的地址——但本机地址（localhost）和开发端口员工电脑连不上，不填，让 IT 自己写
  if (!packageForm.server_url) {
    const last = tickets.value.find((t) => !unreachableReason(t.server_url))
    const origin = window.location.origin
    packageForm.server_url = last?.server_url ?? (unreachableReason(origin) ? '' : origin)
  }
  packageForm.label = ''
  // 只发布了 Mac 版时默认选 Mac
  if (!current.value && currentMac.value.length) packageForm.target = platformOf(currentMac.value[0]) as 'macos-arm64' | 'macos-x64'
  packageDialog.value = true
}
async function downloadPackage() {
  if (!/^https?:\/\/[^\s/]+/.test(packageForm.server_url.trim())) {
    ElMessage.warning('服务器地址要写成 http://10.0.0.5:8000 这样的完整地址')
    return
  }
  const reason = unreachableReason(packageForm.server_url)
  if (reason) {
    try {
      await ElMessageBox.confirm(
        `${reason}。安装包会把这个地址写进员工端和运维代理，装好后它们都连不上服务器（后台看不到代理、员工端登录失败）。\n\n请改成员工电脑能访问的地址，比如服务器的局域网 IP 加服务端端口：http://10.0.0.5:8000。只在服务器这台电脑上自己测试才用它。`,
        '这个地址员工电脑连不上',
        { type: 'warning', confirmButtonText: '仍然下载', cancelButtonText: '回去修改' },
      )
    } catch {
      return
    }
  }
  downloading.value = true
  try {
    const mac = packageForm.target === 'macos-arm64' || packageForm.target === 'macos-x64'
    const saved = await api.downloadClientPackage(
      packageForm.server_url.trim(), packageForm.label.trim(),
      packageForm.target === 'exe' ? 'exe' : 'zip', mac ? (packageForm.target as ReleasePlatform) : 'windows')
    packageDialog.value = false
    if (mac) {
      ElMessage.success('已开始下载。拷到员工的 Mac 上解压：把 FlyknitBuddy 拖进「应用程序」，再双击「双击开通」文件，员工按一下指纹就登录了')
      tickets.value = await api.tickets()
      return
    }
    if (packageForm.target === 'exe' && !saved.toLowerCase().endsWith('.exe')) {
      // 后台网页是新的、服务端代码还是旧的（更新后没重启）：旧接口不认 format，照旧给了 zip
      ElMessageBox.alert('选的是安装程序 .exe，服务端却返回了 zip：服务端更新代码后还没重启。请重启服务端后重新下载。', '服务端需要重启', { type: 'warning' })
      tickets.value = await api.tickets()
      return
    }
    ElMessage.success(packageForm.target === 'exe'
      ? '已开始下载。在员工电脑上双击它（会要求管理员密码），员工端和运维代理一起装好'
      : '已开始下载。解压后把文件夹发给员工，运行 FlyknitBuddy.exe 点「登录」即可')
    tickets.value = await api.tickets()
  } finally {
    downloading.value = false
  }
}
async function revoke(t: EnrollmentTicket) {
  await ElMessageBox.confirm(
    `停用「${t.label}」？用这个安装包新装的电脑将无法登录；已经登录的 ${t.uses} 台不受影响。`,
    '停用安装包',
    { type: 'warning', confirmButtonText: '停用' },
  )
  Object.assign(t, await api.revokeTicket(t.id))
}
onMounted(load)

// ---------- 上传 ----------
const dialog = ref(false)
const file = ref<UploadRawFile | null>(null)
const version = ref('')
const notes = ref('')
const platform = ref<ReleasePlatform>('windows')
const progress = ref(-1)

// 不自动上传时 el-upload 不会调 before-upload，选中的文件要从 on-change 里拿
function pick(picked: UploadFile) {
  const f = picked.raw
  if (!f) return
  if (!f.name.toLowerCase().endsWith('.zip')) {
    ElMessage.warning('请选择 .zip 文件')
    return
  }
  file.value = f
  // 文件名里一般就带着版本号，省得再手敲一遍
  const guess = /(\d+\.\d+(\.\d+)?([-+][\w.]+)?)/.exec(f.name)
  if (guess && !version.value) version.value = guess[1]
  // publish-mac.sh 打出来的叫 FlyknitBuddy-版本号-macos-arm64.zip
  const name = f.name.toLowerCase()
  if (/(macos|osx)-arm64/.test(name)) platform.value = 'macos-arm64'
  else if (/(macos|osx)-x64/.test(name)) platform.value = 'macos-x64'
}

function openUpload() {
  file.value = null
  version.value = ''
  notes.value = ''
  platform.value = 'windows'
  progress.value = -1
  dialog.value = true
}

async function send() {
  if (!file.value) return ElMessage.warning('请选择 zip 包')
  if (!version.value.trim()) return ElMessage.warning('请填版本号')
  progress.value = 0
  try {
    await api.uploadRelease(file.value as unknown as File, version.value.trim(), notes.value,
                            (p) => (progress.value = p), platform.value)
    dialog.value = false
    ElMessage.success('已上传。确认无误后点「发布」才会下发到员工电脑')
    await load()
  } finally {
    progress.value = -1
  }
}

// ---------- 发布 ----------
async function publish(r: Release) {
  await ElMessageBox.confirm(
    `发布 ${PLATFORM_NAME[platformOf(r)]} ${r.version} 之后，所有${platformOf(r) === 'windows' ? ' Windows ' : '这种 Mac '}员工电脑会在几小时内自己下好，提示「重启升级」，不点的话退出时装上。` +
    '确认这个包是好的吗？',
    '发布新版本',
    { type: 'warning', confirmButtonText: '发布' },
  )
  await api.updateRelease(r.id, { published: true }, platformOf(r))
  ElMessage.success(`${r.version} 已发布`)
  await load()
}

async function unpublish(r: Release) {
  await ElMessageBox.confirm(
    `停止下发 ${r.version}。已经装上的电脑不会退回去，只是还没装的不再收到。`,
    '停止下发', { type: 'warning', confirmButtonText: '停止下发' },
  )
  await api.updateRelease(r.id, { published: false }, platformOf(r))
  await load()
}

async function remove(r: Release) {
  await ElMessageBox.confirm(`删除 ${PLATFORM_NAME[platformOf(r)]} ${r.version}？安装包文件会一起删掉。`, '删除版本',
                             { type: 'warning', confirmButtonText: '删除' })
  await api.deleteRelease(r.id, platformOf(r))
  await load()
}

</script>

<template>
  <div class="page">
    <el-alert
      v-if="!canPublish"
      type="info"
      :closable="false"
      show-icon
      title="只有超级管理员能发布新版本"
      description="发布之后全厂电脑会自己装上，所以这一页只能看。"
      class="notice"
    />

    <div class="page-head">
      <div>
        <h1>员工端版本</h1>
        <p>发布之后，员工电脑会自己发现并提示「新版本就绪」；不点的话，退出或下次开机时自动装上。</p>
      </div>
      <div class="toolbar">
        <el-button :icon="Refresh" :loading="loading" @click="load" />
        <el-button :icon="Download" :disabled="!canPublish || (!current && !currentMac.length)" @click="openPackage">下载员工端安装包</el-button>
        <el-button type="primary" :icon="Upload" :disabled="!canPublish" @click="openUpload">上传新版本</el-button>
      </div>
    </div>

    <el-alert v-if="current" type="success" :closable="false" show-icon class="notice"
              :title="`当前下发中：Windows ${current.version}`"
              :description="`${bytes(current.size)} · ${dateTime(current.created_at)} 由 ${current.uploaded_by} 上传`" />
    <el-alert v-for="m in currentMac" :key="`${m.platform}-${m.id}`" type="success" :closable="false" show-icon class="notice"
              :title="`当前下发中：${PLATFORM_NAME[platformOf(m)]} ${m.version}`"
              :description="`${bytes(m.size)} · ${dateTime(m.created_at)} 由 ${m.uploaded_by} 上传`" />

    <el-alert v-if="missing.length" type="error" :closable="false" show-icon class="notice"
              :title="`版本 ${missing.join('、')} 的安装包在服务器上找不到了，员工电脑检查更新会显示「已是最新版本」`"
              description="多半是服务器的 data/releases 目录被清理过，或换了部署目录。删掉这个版本重新上传并发布即可。" />

    <div class="panel">
      <el-table :data="releases" v-loading="loading" empty-text="还没有上传过版本">
        <el-table-column label="版本" width="140">
          <template #default="{ row }">
            <strong>{{ row.version }}</strong>
          </template>
        </el-table-column>
        <el-table-column label="系统" width="140">
          <template #default="{ row }">{{ PLATFORM_NAME[platformOf(row as Release)] }}</template>
        </el-table-column>
        <el-table-column label="状态" width="110">
          <template #default="{ row }">
            <el-tooltip v-if="row.file_missing" placement="top"
                        content="服务器上找不到这个版本的安装包（data/releases 目录被清理或换了部署目录），员工电脑收不到。请重新上传">
              <el-tag type="danger" size="small">文件丢失</el-tag>
            </el-tooltip>
            <el-tag v-else-if="row.published" type="success" size="small">下发中</el-tag>
            <el-tag v-else type="info" size="small">未发布</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="更新日志" min-width="280">
          <template #default="{ row }"><span class="notes">{{ row.notes || '—' }}</span></template>
        </el-table-column>
        <el-table-column label="大小" width="100">
          <template #default="{ row }">{{ bytes(row.size) }}</template>
        </el-table-column>
        <el-table-column label="上传" width="150">
          <template #default="{ row }">
            <el-tooltip :content="dateTime(row.created_at)" placement="top">
              <span>{{ relative(row.created_at) }}<small> · {{ row.uploaded_by }}</small></span>
            </el-tooltip>
          </template>
        </el-table-column>
        <el-table-column width="200" align="right">
          <template #default="{ row }">
            <el-button v-if="!row.published" link type="primary" :disabled="!canPublish" @click="publish(row as Release)">发布</el-button>
            <el-button v-else link type="warning" :disabled="!canPublish" @click="unpublish(row as Release)">停止下发</el-button>
            <el-button link type="danger" :disabled="!canPublish || row.published" @click="remove(row as Release)">删除</el-button>
          </template>
        </el-table-column>
      </el-table>
    </div>

    <div v-if="landing" class="panel landing">
      <div class="panel-title">
        <h3>产品页下载<small>产品页地址：<a :href="landingPage" target="_blank" rel="noopener">{{ landingPage }}</a>　员工在产品页点「下载」即可拿到最新版，装好直接登录</small></h3>
        <el-switch
          :model-value="landing.enabled"
          :loading="landingSaving"
          :disabled="!canPublish || (!landing.enabled && !current)"
          active-text="开放下载"
          @change="(v: string | number | boolean) => toggleLanding(!!v)"
        />
      </div>
      <div class="landing-body">
        <el-input v-model="landingUrl" :prefix-icon="Link" placeholder="员工电脑访问服务器用的地址，如 http://10.0.0.5:8000" :disabled="!canPublish" style="max-width: 420px" />
        <span v-if="landing.enabled" class="muted">
          正在提供 {{ landing.version || '—' }} · 专用凭证 #{{ landing.ticket_id }}，已注册 {{ landing.ticket_uses }} 台
        </span>
        <span v-else-if="!current" class="muted">先发布一个版本，才能开放下载</span>
        <span v-else class="muted">未开放：产品页上的下载按钮显示「暂未开放」</span>
        <el-checkbox
          v-if="landing.enabled"
          :model-value="landing.installer_only"
          :disabled="!canPublish || landingSaving"
          @change="(v: string | number | boolean) => setInstallerOnly(!!v)"
        >
          只提供安装程序
          <el-tooltip content="隐藏产品页上的「免安装版（.zip）」。免安装版不带运维代理，装上后不能自动升级。本页的「下载员工端安装包」不受影响。" placement="top">
            <el-icon class="hint-icon"><QuestionFilled /></el-icon>
          </el-tooltip>
        </el-checkbox>
        <el-button v-if="landing.enabled" link type="warning" :disabled="!canPublish" @click="rotateLanding">更换凭证</el-button>
        <el-button v-if="landing.enabled && landingUrl.trim() !== landing.server_url" link type="primary" :disabled="!canPublish" @click="toggleLanding(true)">保存新地址</el-button>
      </div>
    </div>

    <div v-if="canPublish && tickets.length" class="panel tickets">
      <div class="panel-title">
        <h3>已下载的安装包<small>每下载一次生成一张安装凭证。包外泄了就停用那一张：已登录的电脑不受影响，用它新装的登录不上</small></h3>
      </div>
      <el-table :data="tickets">
        <el-table-column label="名称" min-width="160">
          <template #default="{ row }"><strong>{{ row.label }}</strong></template>
        </el-table-column>
        <el-table-column label="服务器地址" min-width="180">
          <template #default="{ row }">
            {{ row.server_url }}
            <el-tooltip v-if="unreachableReason(row.server_url)" :content="`${unreachableReason(row.server_url)}，用这个包装的电脑连不上服务器，请停用后重新下载`" placement="top">
              <el-tag type="danger" size="small" class="bad-url">员工连不上</el-tag>
            </el-tooltip>
          </template>
        </el-table-column>
        <el-table-column label="已登录" width="90" align="right">
          <template #default="{ row }">{{ row.uses }} 台</template>
        </el-table-column>
        <el-table-column label="最近一次" width="120">
          <template #default="{ row }">{{ row.last_used_at ? relative(row.last_used_at) : '—' }}</template>
        </el-table-column>
        <el-table-column label="下载" width="150">
          <template #default="{ row }">
            <el-tooltip :content="dateTime(row.created_at)" placement="top">
              <span>{{ relative(row.created_at) }}<small> · {{ row.created_by }}</small></span>
            </el-tooltip>
          </template>
        </el-table-column>
        <el-table-column width="110" align="right">
          <template #default="{ row }">
            <el-tag v-if="row.revoked" type="info" size="small">已停用</el-tag>
            <el-button v-else link type="danger" @click="revoke(row as EnrollmentTicket)">停用</el-button>
          </template>
        </el-table-column>
      </el-table>
    </div>

    <el-dialog v-model="packageDialog" title="下载员工端安装包" width="560px">
      <el-alert type="info" :closable="false" show-icon class="notice"
                title="打包当前下发中的版本，带上服务器地址和一张安装凭证"
                description="员工打开后直接点「登录」：加了域的 Windows 电脑一键登录，没加域的输入这台电脑的 Windows 密码；Mac 按一下指纹或输开机密码。不用再告诉员工服务器地址和注册密钥，也不用联网。" />
      <el-form label-position="top">
        <el-form-item label="格式">
          <el-radio-group v-model="packageForm.target" class="formats">
            <el-radio value="exe" border :disabled="!current">
              <strong>安装程序 .exe（推荐）</strong>
              <small>IT 在员工电脑上双击，输一次管理员密码，员工端和运维代理一起装好；以后员工端由运维代理自动升级</small>
            </el-radio>
            <el-radio value="zip" border :disabled="!current">
              <strong>压缩包 .zip</strong>
              <small>解压即用，只有员工端，装在员工自己的目录里；运维代理要另外装</small>
            </el-radio>
            <el-radio v-for="p in (['macos-arm64', 'macos-x64'] as const)" :key="p" :value="p" border :disabled="!macPublished(p)">
              <strong>{{ PLATFORM_NAME[p] }} 开通包</strong>
              <small v-if="macPublished(p)">解压后是程序和一个「双击开通」文件：程序拖进「应用程序」，双击开通文件，员工按一下指纹（或输开机密码）就登录了</small>
              <small v-else>还没有发布 {{ PLATFORM_NAME[p] }} 版本</small>
            </el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="员工电脑访问服务器的地址">
          <el-input v-model="packageForm.server_url" placeholder="http://10.0.0.5:8000" />
          <p class="hint">员工电脑要能访问到它，一般是服务器的局域网 IP 加服务端端口（默认 8000），或者公司给服务器配的域名。不要填 localhost、127.0.0.1，也不要填后台开发服务器的 5180 端口。</p>
          <el-alert v-if="unreachableReason(packageForm.server_url)" type="error" :closable="false" show-icon :title="unreachableReason(packageForm.server_url)" class="url-alert" />
        </el-form-item>
        <el-form-item label="名称（可选）">
          <el-input v-model="packageForm.label" maxlength="200" placeholder="比如：三车间、财务部、2026 年 10 月" />
          <p class="hint">用来区分不同批次的安装包，下面列表里能看到每个包登录了几台电脑。</p>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="packageDialog = false">取消</el-button>
        <el-button type="primary" :loading="downloading" @click="downloadPackage">下载</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="dialog" title="上传新版本" width="560px" :close-on-click-modal="false">
      <el-alert v-if="platform === 'windows'" type="info" :closable="false" show-icon class="notice"
                title="把 dotnet publish 出来的整个文件夹打成一个 zip 上传"
                description="推荐用 client\scripts\publish-client.ps1 -Version 版本号 打包（版本号会编进程序，要和下面填的一致）。里面要有 FlyknitBuddy.exe 和 FlyknitUpdater.exe。上传完不会立刻下发，确认无误后再点发布。" />
      <el-alert v-else type="info" :closable="false" show-icon class="notice"
                title="上传 FlyknitBuddy.app 压成的 zip"
                description="在 Mac 上用 client/src/Flyknit.Mac/publish-mac.sh 版本号 打包，Apple 芯片和 Intel 各出一个 zip，分别上传。zip 里 FlyknitBuddy.app 的版本号要和下面填的一致。上传完不会立刻下发，确认无误后再点发布。" />
      <el-upload drag :auto-upload="false" :show-file-list="false" accept=".zip" :on-change="pick">
        <div class="drop">
          <el-icon :size="26"><Upload /></el-icon>
          <p>{{ file ? file.name : '把 zip 拖到这里，或点击选择' }}</p>
          <small v-if="file">{{ bytes(file.size) }}</small>
        </div>
      </el-upload>
      <el-form label-position="top" class="form">
        <el-form-item label="系统">
          <el-radio-group v-model="platform">
            <el-radio-button value="windows">Windows</el-radio-button>
            <el-radio-button value="macos-arm64">Mac（Apple 芯片）</el-radio-button>
            <el-radio-button value="macos-x64">Mac（Intel）</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="版本号">
          <el-input v-model="version" placeholder="0.3.0" />
        </el-form-item>
        <el-form-item label="更新日志">
          <el-input v-model="notes" type="textarea" :rows="5"
                    placeholder="员工点「更新日志」看到的就是这段，用他们看得懂的话写&#10;· 语音输入支持越南语&#10;· 修复了大表格偶尔卡住的问题" />
        </el-form-item>
      </el-form>
      <el-progress v-if="progress >= 0" :percentage="progress" :stroke-width="14" />
      <template #footer>
        <el-button :disabled="progress >= 0" @click="dialog = false">取消</el-button>
        <el-button type="primary" :loading="progress >= 0" @click="send">上传</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.bad-url {
  margin-left: 6px;
}
.url-alert {
  margin-top: 8px;
}
.formats {
  display: flex;
  flex-direction: column;
  gap: 8px;
  width: 100%;
}
.formats :deep(.el-radio) {
  box-sizing: border-box;
  width: 100%;
  height: auto;
  margin: 0 !important;
  padding: 10px 12px;
  align-items: flex-start;
  white-space: normal;
}
.formats :deep(.el-radio__label) {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.formats small {
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.5;
}
.notice {
  margin-bottom: 16px;
}
.notes {
  display: -webkit-box;
  overflow: hidden;
  color: var(--el-text-color-regular);
  font-size: 13px;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
  white-space: pre-wrap;
}
.drop {
  padding: 22px 10px;
  color: var(--el-text-color-secondary);
}
.drop p {
  margin: 8px 0 2px;
}
.form {
  margin-top: 16px;
}
.tickets {
  margin-top: 16px;
}
.tickets h3 small {
  margin-left: 10px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  font-weight: normal;
}
.hint-icon {
  margin-left: 4px;
  vertical-align: -2px;
  color: var(--el-text-color-secondary);
}
.landing .panel-title {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
}
.landing .panel-title h3 small {
  margin-left: 10px;
}
.landing-body {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px 16px;
}
.landing .muted {
  color: var(--ink-faint);
  font-size: 13px;
}
</style>
