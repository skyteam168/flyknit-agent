<script setup lang="ts">
/**
 * 效果排行（docs/run-outcomes.md）：每个技能、专家、团队用得好不好——成功率、平均轮数、点踩原因。
 * 数据来自员工端每轮办事结束时上报的数字和员工的 👍 / 👎，不含对话正文。总开关默认关。
 */
import { computed, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Refresh } from '@element-plus/icons-vue'
import { get, put } from '@/api/http'

type Kind = 'skill' | 'expert' | 'team'
interface Reason { code: string; label: string; count: number }
interface Comment { text: string; reason: string; day: string }
interface Stats {
  runs: number
  users: number
  success_rate: number
  avg_steps: number
  avg_tool_calls: number
  avg_tokens: number
  unfinished: number
  budget_tokens?: number
  budget_stalled?: number
  budget_unknown?: number
  up: number
  down: number
  reasons: Reason[]
  comments: Comment[]
}
interface Item extends Stats { id: string; name: string; deleted: boolean }
interface Board { kind: Kind; days: number; baseline: Stats; items: Item[] }

const BASE = '/outcomes'
const KIND_LABEL: Record<Kind, string> = { skill: '技能', expert: '专家', team: '团队' }
const enabled = ref(false)
const kind = ref<Kind>('skill')
const days = ref(30)
const minRuns = ref(5)
const board = ref<Board | null>(null)
const loading = ref(false)

async function load() {
  loading.value = true
  try {
    const [s, b] = await Promise.all([
      get<{ enabled: boolean }>(`${BASE}/settings`),
      get<Board>(`${BASE}/board?kind=${kind.value}&days=${days.value}`),
    ])
    enabled.value = s.enabled
    board.value = b
  } finally {
    loading.value = false
  }
}
onMounted(load)
watch([kind, days], load)

async function toggle(v: string | number | boolean) {
  const on = Boolean(v)
  if (on) {
    await ElMessageBox.confirm(
      '打开后，员工端每轮办事结束会上报：停在哪、几轮、几次工具、用掉多少 token、用了哪些公司技能 / 专家 / 团队；员工点 👎 时可以选原因、写一句话。不上报对话内容。',
      '打开效果排行', { type: 'info' },
    )
  }
  enabled.value = (await put<{ enabled: boolean }>(`${BASE}/settings`, { enabled: on })).enabled
  ElMessage.success(on ? '已打开，员工端几秒内开始上报' : '已关闭，员工端停止上报（已有数据保留）')
}

const rows = computed(() => (board.value?.items ?? []).filter((x) => x.runs >= minRuns.value))
const hidden = computed(() => (board.value?.items.length ?? 0) - rows.value.length)
const pct = (x: number) => `${Math.round(x * 100)}%`
/** 比基准低 10 个点以上标红，高 10 个点以上标绿 */
function rateClass(x: number) {
  const base = board.value?.baseline.success_rate ?? 0
  if (!board.value?.baseline.runs) return ''
  return x <= base - 0.1 ? 'bad' : x >= base + 0.1 ? 'good' : ''
}
</script>

<template>
  <div class="page">
    <div class="head">
      <div>
        <h2>效果排行</h2>
        <p class="sub">每个技能、专家、团队用得好不好：成功率（正常做完且员工没点踩）、平均轮数、员工点踩的原因。
          和「全部任务」的基准比，明显偏低的先改。</p>
      </div>
      <el-button :icon="Refresh" @click="load">刷新</el-button>
    </div>

    <el-card shadow="never" class="switch">
      <div class="switch-row">
        <el-switch :model-value="enabled" @change="toggle" />
        <div>
          <b>{{ enabled ? '已打开' : '已关闭（默认）' }}</b>
          <p class="muted">只上报数字和公司技能 / 专家 / 团队的编号，不上报对话内容；员工自己学会的技能、个人团队不出现在这里。
            点踩时写的一句话会把手机号、身份证号打码。</p>
        </div>
      </div>
    </el-card>

    <div class="filters">
      <el-radio-group v-model="kind">
        <el-radio-button v-for="(label, k) in KIND_LABEL" :key="k" :value="k">{{ label }}</el-radio-button>
      </el-radio-group>
      <el-select v-model="days" style="width: 120px">
        <el-option :value="7" label="最近 7 天" />
        <el-option :value="30" label="最近 30 天" />
        <el-option :value="90" label="最近 90 天" />
      </el-select>
      <span class="muted">至少用过</span>
      <el-input-number v-model="minRuns" :min="1" :max="1000" size="small" />
      <span class="muted">次才排（次数太少的成功率不可信）</span>
    </div>

    <el-card v-if="board" shadow="never" class="baseline">
      <b>全部任务（基准）</b>
      <span>{{ board.baseline.runs }} 次 · {{ board.baseline.users }} 台电脑</span>
      <span>成功率 <b>{{ pct(board.baseline.success_rate) }}</b></span>
      <span>平均 {{ board.baseline.avg_steps }} 轮 / {{ board.baseline.avg_tool_calls }} 次工具</span>
      <span>👍 {{ board.baseline.up }} · 👎 {{ board.baseline.down }}</span>
    </el-card>

    <p v-if="!loading && board && !rows.length" class="empty">
      {{ board.items.length ? `有 ${hidden} 个${KIND_LABEL[kind]}用的次数不到 ${minRuns} 次，调低上面的门槛能看到。` : `最近 ${days} 天还没有用到${KIND_LABEL[kind]}的任务。` }}
    </p>
    <el-table v-else v-loading="loading" :data="rows" row-key="id" :default-sort="{ prop: 'runs', order: 'descending' }">
      <el-table-column type="expand">
        <template #default="{ row }">
          <div class="detail">
            <div v-if="row.reasons.length">
              <b>点踩原因</b>
              <el-tag v-for="r in row.reasons" :key="r.code" class="tag" type="danger" effect="plain">{{ r.label }} {{ r.count }}</el-tag>
            </div>
            <div v-if="row.comments.length">
              <b>最近的一句话</b>
              <p v-for="(c, i) in row.comments" :key="i" class="comment">「{{ c.text }}」<span class="muted">{{ c.reason }} · {{ c.day }}</span></p>
            </div>
            <p v-if="!row.reasons.length && !row.comments.length" class="muted">还没有人点踩。</p>
            <p class="muted">平均 {{ row.avg_tool_calls }} 次工具、{{ row.avg_tokens.toLocaleString() }} tokens；没正常做完的 {{ row.unfinished }} 次（超步数、超预算、出错、被停止）<template v-if="(row.budget_tokens ?? 0) + (row.budget_stalled ?? 0) + (row.budget_unknown ?? 0) > 0">，其中超预算：token 用完 {{ row.budget_tokens ?? 0 }} 次、连续几轮没进展 {{ row.budget_stalled ?? 0 }} 次<template v-if="row.budget_unknown">、旧版员工端报的分不清 {{ row.budget_unknown }} 次</template></template>。</p>
          </div>
        </template>
      </el-table-column>
      <el-table-column :label="KIND_LABEL[kind]" min-width="200">
        <template #default="{ row }">
          <b>{{ row.name }}</b>
          <el-tag v-if="row.deleted" size="small" type="info" class="tag">已删除</el-tag>
          <p v-if="row.name !== row.id" class="muted">{{ row.id }}</p>
        </template>
      </el-table-column>
      <el-table-column prop="runs" label="次数" width="90" sortable />
      <el-table-column prop="users" label="电脑" width="80" sortable />
      <el-table-column prop="success_rate" label="成功率" width="110" sortable>
        <template #default="{ row }"><span :class="rateClass(row.success_rate)">{{ pct(row.success_rate) }}</span></template>
      </el-table-column>
      <el-table-column prop="avg_steps" label="平均轮数" width="110" sortable />
      <el-table-column prop="up" label="👍" width="70" sortable />
      <el-table-column prop="down" label="👎" width="70" sortable />
      <el-table-column label="主要点踩原因" min-width="180">
        <template #default="{ row }">
          <span class="muted">{{ row.reasons.slice(0, 2).map((r: Reason) => `${r.label} ${r.count}`).join('、') || '—' }}</span>
        </template>
      </el-table-column>
    </el-table>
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
.sub,
.muted,
.empty {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.6;
}
.switch,
.baseline {
  margin-bottom: 12px;
}
.switch-row {
  display: flex;
  align-items: flex-start;
  gap: 12px;
}
.filters {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
  margin-bottom: 12px;
}
.baseline :deep(.el-card__body) {
  display: flex;
  flex-wrap: wrap;
  gap: 18px;
  font-size: 13px;
}
.detail {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 4px 48px;
}
.tag {
  margin-left: 6px;
}
.comment {
  margin: 4px 0 0;
  font-size: 13px;
}
.good {
  color: var(--el-color-success);
  font-weight: 600;
}
.bad {
  color: var(--el-color-danger);
  font-weight: 600;
}
</style>
