<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { api } from '@/api'

/**
 * AI 浏览器：打开前每次都要员工确认的地址（命令策略 browser_confirm_hosts，审计 S-05）。
 * 内网默认直接打开；这里列的地址（人事、财务、系统管理页这类）每次都问，内网也一样，
 * 预先授权、完全权限、「以后不再问」都放行不了。名单为空 = 和以前一样。
 */
const props = defineProps<{ canEdit: boolean }>()

const hosts = ref<string[]>([])
const input = ref('')
const loading = ref(false)
const saving = ref(false)
const dirty = ref(false)

// 和服务端校验一致的粗略规整：网址剥成主机名；网段 / IP / 后缀原样（服务端再精确校验）
function normalize(raw: string): string {
  let text = raw.trim().toLowerCase()
  if (/^[0-9./]+$/.test(text)) return text
  text = text.replace(/^[a-z][a-z0-9+.-]*:\/\//, '').split(/[/?#]/)[0]
  text = text.split('@').pop()!.split(':')[0]
  return text.replace(/\.$/, '')
}

async function load() {
  loading.value = true
  try {
    const policy = await api.policy()
    hosts.value = [...((policy.browser_confirm_hosts as string[] | undefined) ?? [])]
    dirty.value = false
  } finally {
    loading.value = false
  }
}
onMounted(load)

function add() {
  for (const part of input.value.split(/[,，;；\s]+/)) {
    const host = normalize(part)
    if (host && !hosts.value.includes(host)) hosts.value.push(host)
  }
  input.value = ''
  dirty.value = true
}

function remove(host: string) {
  hosts.value = hosts.value.filter((h) => h !== host)
  dirty.value = true
}

async function save() {
  saving.value = true
  try {
    // 只改 browser_confirm_hosts 这一项，其余策略原样带回去
    const policy = await api.policy()
    policy.browser_confirm_hosts = hosts.value
    await api.savePolicy(policy)
    ElMessage.success('已保存，员工端下一轮任务起生效')
    await load()
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div v-loading="loading" class="confirm-hosts">
    <div class="head">
      <div>
        <h3>AI 浏览器：打开前必须确认的地址</h3>
        <p>
          内网系统默认直接打开。这里列的地址（人事、财务、系统管理页这类敏感页面）AI 每次打开都要员工确认，内网也一样，
          不能记成「以后不再问」。可以写主机名 <code>hr.corp</code>、后缀 <code>*.finance.corp</code>、IP 或网段 <code>10.8.0.0/16</code>。
          名单为空时和以前一样。
        </p>
      </div>
      <el-button type="primary" :loading="saving" :disabled="!props.canEdit || !dirty" @click="save">保存并下发</el-button>
    </div>
    <div class="tags">
      <el-tag v-for="h in hosts" :key="h" :closable="props.canEdit" @close="remove(h)">{{ h }}</el-tag>
      <span v-if="!hosts.length" class="empty">还没有添加地址</span>
    </div>
    <div v-if="props.canEdit" class="add">
      <el-input v-model="input" placeholder="输入地址，多个用逗号隔开，如 hr.corp, *.finance.corp, 10.8.0.0/16" @keyup.enter="add" />
      <el-button :disabled="!input.trim()" @click="add">添加</el-button>
    </div>
  </div>
</template>

<style scoped>
.confirm-hosts {
  margin-top: 24px;
  padding: 16px 18px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 10px;
}
.head {
  display: flex;
  justify-content: space-between;
  gap: 16px;
  align-items: flex-start;
}
h3 {
  margin: 0 0 6px;
  font-size: 15px;
}
p {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 13px;
  line-height: 1.6;
}
.tags {
  margin-top: 12px;
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.empty {
  color: var(--el-text-color-placeholder);
  font-size: 13px;
}
.add {
  margin-top: 12px;
  display: flex;
  gap: 8px;
  max-width: 560px;
}
</style>
