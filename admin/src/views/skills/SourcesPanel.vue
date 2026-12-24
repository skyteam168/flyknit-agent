<script setup lang="ts">
/**
 * 推荐来源：官方和知名的公开技能库（服务端 app/skill_sources.json）。
 * 点「看看有什么」服务端下载并列出技能（只看不导），勾选了才导入；导入后默认先停用，IT 看过再打开下发。
 */
import { computed, onMounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { ArrowLeft } from '@element-plus/icons-vue'
import { get, post } from '@/api/http'

interface Source {
  id: string; name: string; publisher: string; url: string; subdir: string; license: string; category: string; description: string
}
interface SourceSkill {
  name: string; description: string; version: string; file_count: number; scripts: string[]; exists: boolean; existing_origin: string
}

const emit = defineEmits<{ imported: [names: string[]] }>()

const sources = ref<Source[]>([])
const current = ref<Source | null>(null)
const skills = ref<SourceSkill[]>([])
const picked = ref<string[]>([])
const browsing = ref('')
const importing = ref(false)
/** 导入后先停用：员工端看不到，IT 看过内容再在列表里打开 */
const startDisabled = ref(true)

onMounted(async () => {
  try {
    sources.value = await get<Source[]>('/skills/sources')
  } catch {
    sources.value = []
  }
})

function link(s: Source) {
  return s.subdir ? `${s.url}/tree/HEAD/${s.subdir}` : s.url
}

async function browse(s: Source) {
  browsing.value = s.id
  try {
    const r = await post<{ skills: SourceSkill[] }>('/skills/sources/browse', { source: s.id })
    skills.value = r.skills
    // 库里已经有同名的默认不勾：勾了会覆盖（IT 改过的分类、范围也会丢）
    picked.value = r.skills.filter((x) => !x.exists).map((x) => x.name)
    current.value = s
  } finally {
    browsing.value = ''
  }
}

const overwrites = computed(() => skills.value.filter((x) => x.exists && picked.value.includes(x.name)).map((x) => x.name))

function toggle(name: string, on: boolean) {
  picked.value = on ? [...picked.value, name] : picked.value.filter((n) => n !== name)
}
function toggleAll(on: boolean) {
  picked.value = on ? skills.value.map((x) => x.name) : []
}

async function doImport() {
  if (!current.value || !picked.value.length) return ElMessage.warning('至少勾选一个技能')
  importing.value = true
  try {
    const r = await post<{ imported: string[] }>('/skills/import', {
      source: current.value.id, names: picked.value, enabled: !startDisabled.value,
    })
    emit('imported', r.imported)
  } finally {
    importing.value = false
  }
}

defineExpose({ doImport, importing, picked, current })
</script>

<template>
  <div class="sources">
    <template v-if="!current">
      <p class="hint">官方和知名的公开技能库，点「看看有什么」先列出里面的技能，勾选了才导入。服务端要能访问 GitHub；内网离线的话，可以在能上网的电脑下载仓库 zip，再用「上传 zip」。</p>
      <div class="cards">
        <div v-for="s in sources" :key="s.id" class="card">
          <div class="card-head">
            <strong>{{ s.name }}</strong>
            <el-tag size="small" type="info" effect="plain">{{ s.license }}</el-tag>
          </div>
          <small class="publisher">{{ s.publisher }}</small>
          <p class="desc">{{ s.description }}</p>
          <div class="card-foot">
            <a :href="link(s)" target="_blank" rel="noopener">在 GitHub 上看</a>
            <el-button size="small" :loading="browsing === s.id" :disabled="!!browsing && browsing !== s.id" @click="browse(s)">看看有什么</el-button>
          </div>
        </div>
      </div>
      <p v-if="!sources.length" class="hint">没有拿到推荐来源列表（服务端版本可能比后台旧）。</p>
    </template>

    <template v-else>
      <div class="browse-head">
        <el-button link :icon="ArrowLeft" @click="current = null">返回</el-button>
        <strong>{{ current.name }}</strong>
        <small>{{ current.publisher }} · 共 {{ skills.length }} 个技能</small>
        <span class="spacer" />
        <el-checkbox :model-value="picked.length === skills.length" :indeterminate="!!picked.length && picked.length < skills.length"
          @change="(v: boolean | string | number) => toggleAll(!!v)">全选</el-checkbox>
      </div>
      <div class="list">
        <label v-for="x in skills" :key="x.name" class="row" :class="{ on: picked.includes(x.name) }">
          <el-checkbox :model-value="picked.includes(x.name)" @change="(v: boolean | string | number) => toggle(x.name, !!v)" />
          <span class="row-main">
            <span class="row-title">
              {{ x.name }}<span v-if="x.version" class="ver">v{{ x.version }}</span>
              <el-tag v-if="x.exists" size="small" type="warning" effect="plain">库里已有</el-tag>
              <el-tooltip v-if="x.scripts.length" :content="`带 ${x.scripts.join(' ')} 脚本：员工电脑上要有对应的运行环境（比如 Python），运行时照常经过命令确认`">
                <el-tag size="small" type="info" effect="plain">带脚本</el-tag>
              </el-tooltip>
            </span>
            <small>{{ x.description }}</small>
          </span>
        </label>
      </div>
      <el-alert v-if="overwrites.length" type="warning" show-icon :closable="false" class="overwrite"
        :title="`会覆盖库里同名的 ${overwrites.length} 个技能（${overwrites.join('、')}），IT 改过的分类、使用范围会恢复默认`" />
      <el-checkbox v-model="startDisabled">导入后先停用（员工看不到，看过内容再在列表里打开）</el-checkbox>
      <p class="hint">公开技能多数是英文写的，AI 照样能用；技能说明会原样显示在员工端技能广场。</p>
    </template>
  </div>
</template>

<style scoped>
.sources {
  display: flex;
  flex-direction: column;
  gap: 12px;
}
.hint {
  margin: 0;
  color: var(--ink-faint);
  font-size: 12.5px;
  line-height: 1.6;
}
.cards {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}
.card {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 12px 14px;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 10px;
}
.card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.card-head strong {
  font-weight: 500;
}
.publisher {
  color: var(--ink-faint);
  font-size: 12px;
}
.desc {
  flex: 1;
  margin: 4px 0;
  font-size: 12.5px;
  line-height: 1.55;
}
.card-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  font-size: 12px;
}
.browse-head {
  display: flex;
  align-items: center;
  gap: 8px;
}
.browse-head small {
  color: var(--ink-faint);
}
.spacer {
  flex: 1;
}
.list {
  display: flex;
  flex-direction: column;
  max-height: 46vh;
  overflow: auto;
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 10px;
}
.row {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 8px 12px;
  border-bottom: 1px solid var(--el-border-color-extra-light);
  cursor: pointer;
}
.row:last-child {
  border-bottom: none;
}
.row.on {
  background: var(--el-color-primary-light-9);
}
.row-main {
  display: flex;
  flex-direction: column;
  min-width: 0;
  line-height: 1.45;
}
.row-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 500;
}
.row-main small {
  display: -webkit-box;
  overflow: hidden;
  color: var(--ink-faint);
  font-size: 12px;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 2;
}
.ver {
  color: var(--ink-faint);
  font-size: 11.5px;
  font-weight: 400;
}
.overwrite {
  margin: 0;
}
</style>
