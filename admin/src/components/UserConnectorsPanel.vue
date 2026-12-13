<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Delete, FolderAdd, Refresh } from '@element-plus/icons-vue'
import { api } from '@/api'
import type { UserConnectorAdmin } from '@/api/types'
import { dateTime } from '@/utils/format'

/**
 * 员工自己添加的连接器：安全中心「员工自己添加连接器」打开的电脑才能加，只在那台电脑上能用。
 * 这里能看到谁加了什么、删掉不合适的，觉得好用的可以「收进公司目录」变成公司连接器
 * （收进去默认是关的，配好使用范围、密钥再打开）。密钥只存在员工电脑上，这里看不到。
 */
const emit = defineEmits<{ adopted: [] }>()
const items = ref<UserConnectorAdmin[]>([])
const loading = ref(false)
const keyword = ref('')

async function load() {
  loading.value = true
  try {
    items.value = await api.userConnectors()
  } finally {
    loading.value = false
  }
}
onMounted(load)

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return items.value
  return items.value.filter((c) =>
    [c.name, c.url, c.machine_name, c.user_name, c.department, c.category].some((s) => s?.toLowerCase().includes(k)),
  )
})

const authLabel: Record<string, string> = { none: '不用登录', fields: '填写密钥', oauth: '浏览器授权登录' }

async function remove(c: UserConnectorAdmin) {
  await ElMessageBox.confirm(
    `删除「${c.name}」（${c.machine_name || '电脑 #' + c.device_id}）？员工那台电脑同步后会断开、不再显示（员工在本机填过的密钥只在那台电脑上，后台删不到）。`,
    '删除员工添加的连接器',
    { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' },
  )
  await api.deleteUserConnector(c.id)
  ElMessage.success('已删除')
  await load()
}

function defaultId(c: UserConnectorAdmin) {
  return c.id.replace(/^my-/, '').replace(/-[0-9a-f]{4}$/, '')
}

async function adopt(c: UserConnectorAdmin) {
  const { value } = await ElMessageBox.prompt(
    '收进公司目录后是一个新的公司连接器，默认关闭；在上面的列表里配好使用范围、密钥再打开。员工自己添加的这份不受影响。',
    `收进公司目录 · ${c.name}`,
    {
      inputValue: defaultId(c),
      inputPlaceholder: '标识，例如 linear',
      inputPattern: /^(?!my-)[a-z0-9][a-z0-9_-]{0,39}$/,
      inputErrorMessage: '小写字母、数字、- 和 _，不能以 my- 开头',
      confirmButtonText: '收进去',
      cancelButtonText: '取消',
    },
  )
  await api.adoptUserConnector(c.id, value)
  ElMessage.success('已收进公司目录（默认关闭）')
  emit('adopted')
}
</script>

<template>
  <div class="panel user-conn">
    <div class="panel-title">
      <h3>
        员工自己添加的
        <small>安全中心打开「员工自己添加连接器」的电脑可以自己加在线连接器，只在那台电脑上能用；密钥只存在员工电脑上，这里看不到</small>
      </h3>
      <div class="tools">
        <el-input v-model="keyword" placeholder="名称 / 网址 / 电脑 / 员工" clearable class="search" />
        <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
      </div>
    </div>
    <el-table v-loading="loading" :data="filtered" size="small" empty-text="还没有员工自己添加连接器">
      <el-table-column label="连接器" min-width="220">
        <template #default="{ row }">
          <div class="name">
            <img v-if="row.icon" :src="row.icon" alt="" class="logo" />
            <b>{{ row.name }}</b>
            <el-tag v-if="row.source === 'registry'" size="small" effect="plain" type="info">官方目录</el-tag>
          </div>
          <div class="muted ellipsis">{{ row.description }}</div>
        </template>
      </el-table-column>
      <el-table-column label="地址" min-width="240">
        <template #default="{ row }">
          <div class="mono ellipsis">{{ row.url }}</div>
          <div class="muted">{{ row.transport === 'sse' ? 'SSE' : 'HTTP' }} · {{ authLabel[row.auth] ?? row.auth }}</div>
        </template>
      </el-table-column>
      <el-table-column label="电脑 / 员工" min-width="180">
        <template #default="{ row }">
          <div>{{ row.machine_name || `电脑 #${row.device_id}` }}</div>
          <div class="muted">{{ [row.user_name, row.department].filter(Boolean).join(' · ') }}</div>
        </template>
      </el-table-column>
      <el-table-column label="添加时间" width="150">
        <template #default="{ row }"><span class="muted">{{ dateTime(row.created_at) }}</span></template>
      </el-table-column>
      <el-table-column label="操作" width="190" fixed="right">
        <template #default="{ row }">
          <el-button link type="primary" :icon="FolderAdd" @click="adopt(row as UserConnectorAdmin)">收进公司目录</el-button>
          <el-button link type="danger" :icon="Delete" @click="remove(row as UserConnectorAdmin)">删除</el-button>
        </template>
      </el-table-column>
    </el-table>
  </div>
</template>

<style scoped>
.user-conn .panel-title {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  flex-wrap: wrap;
}
.user-conn .panel-title h3 small {
  margin-left: 10px;
}
.tools {
  display: flex;
  gap: 8px;
}
.search {
  width: 220px;
}
.name {
  display: flex;
  align-items: center;
  gap: 6px;
}
.logo {
  width: 18px;
  height: 18px;
  border-radius: 4px;
  object-fit: cover;
}
.muted {
  color: var(--ink-faint);
  font-size: 12.5px;
}
.mono {
  font-family: ui-monospace, Menlo, Consolas, monospace;
  font-size: 12.5px;
}
.ellipsis {
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
</style>
