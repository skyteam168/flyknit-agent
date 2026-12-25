<script setup lang="ts">
// 跨电脑同步（docs/roaming.md）：这台电脑和哪些电脑算同一个人。
// 域账号登录的按账号自动认；本机账号 / Mac 认不出是谁，要在这里手动关联。只影响同步快捷指令、技能、自己加的连接器，
// 用量、额度、安全设置照旧按电脑。
import { computed, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '@/api'
import type { Device, RoamingPerson } from '@/api/types'
import { relative } from '@/utils/format'

const props = defineProps<{ device: Device; devices: Device[] }>()
const emit = defineEmits<{ changed: [] }>()

const person = ref<RoamingPerson | null>(null)
const busy = ref(false)
const pick = ref<number | null>(null)

async function load() {
  person.value = null
  try {
    person.value = await api.roamingPerson(props.device.id)
  } catch {
    person.value = null
  }
}
watch(() => props.device.id, load, { immediate: true })

const candidates = computed(() => {
  const linked = new Set((person.value?.devices ?? []).map((d) => d.id))
  return props.devices.filter((d) => d.id !== props.device.id && !linked.has(d.id))
})

const how = computed(() => {
  const p = person.value
  if (!p) return ''
  if (!p.person_key) return p.manual ? '已解除关联：这台电脑单独算一个人' : '本机账号登录，认不出是谁：需要的话在下面手动关联'
  if (p.manual) return '由 IT 手动关联'
  return `按域账号自动认（${p.person_key.replace(/^domain:/, '')}）`
})

async function run(action: () => Promise<RoamingPerson>, done: string) {
  busy.value = true
  try {
    person.value = await action()
    ElMessage.success(done)
    pick.value = null
    emit('changed')
  } catch (e) {
    ElMessage.error((e as Error).message)
  } finally {
    busy.value = false
  }
}

async function link() {
  const other = props.devices.find((d) => d.id === pick.value)
  if (!other) return
  await ElMessageBox.confirm(
    `把「${other.machine_name}（${other.user_name}）」和这台电脑算成同一个人？两台电脑会共用快捷指令、AI 学会的技能、从技能库装的技能和自己加的连接器（两台都打开「跨电脑同步」才生效）。请确认是同一个员工。`,
    '关联电脑',
    { type: 'warning', confirmButtonText: '关联', cancelButtonText: '取消' },
  )
  await run(() => api.roamingLink(props.device.id, other.id), '已关联')
}

async function unlink() {
  await ElMessageBox.confirm('这台电脑以后单独算一个人（域账号的也不再自动认），不再和其它电脑同步。已经同步到服务器的内容留在原来那个人名下。', '解除关联', {
    type: 'warning', confirmButtonText: '解除', cancelButtonText: '取消',
  })
  await run(() => api.roamingUnlink(props.device.id), '已解除')
}
</script>

<template>
  <section class="block">
    <h3>同一个人的电脑 <small>跨电脑同步用；用量、额度、安全设置照旧按电脑</small></h3>
    <div v-if="person" class="roaming">
      <p class="muted">{{ how }}</p>
      <ul v-if="person.devices.length" class="list">
        <li v-for="d in person.devices" :key="d.id">
          <b>{{ d.machine_name }}</b> <span class="muted">{{ d.user_name }} · {{ d.last_seen ? relative(d.last_seen) : '没上线过' }}</span>
        </li>
      </ul>
      <p v-else class="muted">没有其它电脑。</p>
      <div class="row">
        <el-select v-model="pick" filterable placeholder="选一台电脑关联" size="small" style="width: 260px">
          <el-option v-for="d in candidates" :key="d.id" :label="`${d.machine_name} · ${d.user_name || '—'}`" :value="d.id" />
        </el-select>
        <el-button size="small" type="primary" :disabled="!pick" :loading="busy" @click="link">关联</el-button>
        <el-button v-if="person.person_key" size="small" :loading="busy" @click="unlink">解除关联</el-button>
        <el-button v-if="person.manual && person.auto_key" size="small" :loading="busy" @click="run(() => api.roamingAuto(device.id), '已恢复按域账号自动认')">
          恢复自动认
        </el-button>
      </div>
    </div>
  </section>
</template>

<style scoped>
.roaming .muted { color: var(--el-text-color-secondary); font-size: 12px; margin: 4px 0; }
.roaming .list { margin: 6px 0; padding-left: 18px; font-size: 13px; }
.roaming .row { display: flex; gap: 8px; align-items: center; margin-top: 8px; }
</style>
