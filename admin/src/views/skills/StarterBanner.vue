<script setup lang="ts">
/**
 * 一键开通推荐技能：随服务端发布的行业套件里标了 recommended 的几个（通用办公、数据分析、生产制造、项目质量、人事行政），
 * 还没导入时在技能库页顶上提示，点一下导入技能和套件（不建专家、不建首页卡片、全公司可用）。不用联网。
 * 已有的技能和套件不覆盖（行业套件导入本来就是这样）。点「不用了」记在这台浏览器上不再提示。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { get, post } from '@/api/http'

interface Suite { id: string; name: string; recommended?: boolean; installed: boolean; skills: { name: string }[] }

const emit = defineEmits<{ done: [] }>()
const DISMISS_KEY = 'flyknit.admin.skillStarterDismissed'

const suites = ref<Suite[]>([])
const dismissed = ref(localStorage.getItem(DISMISS_KEY) === '1')
const importing = ref(false)

onMounted(async () => {
  if (dismissed.value) return
  try {
    suites.value = await get<Suite[]>('/skill-suites/industry')
  } catch {
    suites.value = []
  }
})

const todo = computed(() => suites.value.filter((s) => s.recommended && !s.installed))
const skillCount = computed(() => new Set(todo.value.flatMap((s) => s.skills.map((k) => k.name))).size)

function dismiss() {
  localStorage.setItem(DISMISS_KEY, '1')
  dismissed.value = true
}

async function start() {
  importing.value = true
  try {
    const r = await post<{ imported_skills: string[]; created_suites: string[] }>('/skill-suites/industry/import', {
      ids: todo.value.map((s) => s.id), scope_departments: [], experts: 'skip', scenes: false,
    })
    ElMessage.success(`已开通：新建套件 ${r.created_suites.length} 个，导入技能 ${r.imported_skills.length} 个。员工在技能广场就能装了`)
    suites.value = await get<Suite[]>('/skill-suites/industry')
    emit('done')
  } finally {
    importing.value = false
  }
}
</script>

<template>
  <div v-if="!dismissed && todo.length" class="starter">
    <div class="text">
      <strong>一键开通推荐技能</strong>
      <span>{{ todo.map((s) => s.name).join('、') }}，共 {{ skillCount }} 个技能，随服务端一起发布、不用联网。导入后全公司可用，员工在技能广场按套件一键安装；已有的不覆盖，之后可以像自己建的一样改、停用、删除。</span>
    </div>
    <div class="actions">
      <el-button link @click="dismiss">不用了</el-button>
      <el-button type="primary" :loading="importing" @click="start">一键开通</el-button>
    </div>
  </div>
</template>

<style scoped>
.starter {
  display: flex;
  align-items: center;
  gap: 16px;
  margin-bottom: 12px;
  padding: 14px 16px;
  border: 1px solid var(--el-color-primary-light-7);
  border-radius: 12px;
  background: var(--el-color-primary-light-9);
}
.text {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 4px;
  font-size: 13px;
  line-height: 1.6;
}
.text strong {
  font-size: 14px;
  font-weight: 500;
}
.text span {
  color: var(--ink-soft, var(--ink-faint));
}
.actions {
  display: flex;
  flex-shrink: 0;
  gap: 8px;
}
</style>
