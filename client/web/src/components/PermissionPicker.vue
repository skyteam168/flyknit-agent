<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Bot, Check, ChevronDown, Eye, FolderPen, Lock, ShieldAlert } from '@lucide/vue'
import Popover from './Popover.vue'
import FullAccessDialog from './FullAccessDialog.vue'
import { selectedPermission, setPermission, state } from '../store'
import type { Permission } from '../types'
import { bridge } from '../bridge'

const { t } = useI18n()
const askFull = ref(false)

// 工作区隔离开着时「完全权限」实际按「工作区内修改」算。所以这里直接置灰并说明为什么，
// 而不是让人选完了再发现写不出去——选项能点却不生效，比没有这个选项更让人困惑
const fullLocked = computed(() => state.app?.sandboxed !== false)

const options: { key: Permission; icon: unknown }[] = [
  { key: 'readonly', icon: Eye },
  { key: 'workspace', icon: FolderPen },
  { key: 'full', icon: ShieldAlert },
]
// 自动审核（AI 审核员替你点「允许」）：IT 在安全中心打开 auto_review 才显示。和权限档是两回事：
// 权限档决定 AI 能做什么，自动审核决定本来要问你的那些由谁来看
const review = ref<{ allowed: boolean; on: boolean }>({ allowed: false, on: false })
onMounted(async () => {
  try {
    const r = await bridge.reviewGet()
    review.value = { allowed: r.allowed, on: r.on }
  } catch {
    // 旧版宿主没有这个功能：不显示
  }
})
async function toggleReview() {
  try {
    const r = await bridge.reviewSet(!review.value.on)
    review.value = { allowed: r.allowed, on: r.on }
  } catch {
    // 忽略：开关保持原样
  }
}

const currentIcon = computed(() => options.find((o) => o.key === selectedPermission.value)!.icon)

async function choose(p: Permission, close: () => void) {
  if (p === 'full' && fullLocked.value) return // 点不动，弹窗也不弹
  close()
  if (p === selectedPermission.value) return
  if (p === 'full') {
    askFull.value = true // 先弹窗确认风险
    return
  }
  await setPermission(p)
}

async function confirmFull() {
  askFull.value = false
  await setPermission('full')
}
</script>

<template>
  <Popover :width="320">
    <template #trigger="{ toggle, open }">
      <button
        type="button"
        class="trigger"
        :class="[selectedPermission, { open }]"
        :title="t('ui.permission.title')"
        @click="toggle"
      >
        <component :is="currentIcon" :size="14" />
        <span class="label">{{ t(`ui.permission.${selectedPermission}`) }}</span>
        <Bot v-if="review.allowed && review.on" :size="12" class="auto" :title="t('ui.permission.autoReview')" />
        <ChevronDown :size="13" class="chev" />
      </button>
    </template>
    <template #default="{ close }">
      <div class="head">{{ t('ui.permission.title') }}</div>
      <button
        v-for="o in options"
        :key="o.key"
        type="button"
        class="opt"
        :class="[o.key, { on: selectedPermission === o.key, locked: o.key === 'full' && fullLocked }]"
        :disabled="o.key === 'full' && fullLocked"
        @click="choose(o.key, close)"
      >
        <component :is="o.icon" :size="16" class="ico" />
        <span class="text">
          <strong>
            {{ t(`ui.permission.${o.key}`) }}
            <Lock v-if="o.key === 'full' && fullLocked" :size="11" />
          </strong>
          <small>{{ o.key === 'full' && fullLocked ? t('ui.permission.fullManaged') : t(`ui.permission.${o.key}Hint`) }}</small>
        </span>
        <Check v-if="selectedPermission === o.key" :size="15" class="tick" />
      </button>
      <button v-if="review.allowed" type="button" class="opt review" :class="{ on: review.on }" role="switch" :aria-checked="review.on" @click="toggleReview">
        <Bot :size="16" class="ico" />
        <span class="text">
          <strong>{{ t('ui.permission.autoReview') }}</strong>
          <small>{{ t('ui.permission.autoReviewHint') }}</small>
        </span>
        <span class="switch" :class="{ on: review.on }"><span /></span>
      </button>
      <p class="hint">{{ t('ui.permission.always') }}</p>
    </template>
  </Popover>
  <FullAccessDialog v-if="askFull" @ok="confirmFull" @cancel="askFull = false" />
</template>

<style scoped>
.trigger {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 26px;
  padding: 0 8px;
  border-radius: 7px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 500;
  white-space: nowrap;
}
.trigger:hover,
.trigger.open {
  background: var(--chip);
  color: var(--ink);
}
.trigger.full {
  color: var(--amber);
  background: var(--amber-wash);
}
.chev {
  flex: none;
  color: var(--ink-faint);
}
.head {
  padding: 6px 8px;
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.opt {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  width: 100%;
  padding: 9px 8px;
  border-radius: 8px;
  text-align: left;
}
.opt:hover {
  background: var(--chip);
}
.ico {
  flex: none;
  margin-top: 1px;
  color: var(--ink-faint);
}
.on .ico {
  color: var(--indigo);
}
.opt.full .ico {
  color: var(--amber);
}
/* 这几条要排在 .opt.full .ico 后面：同优先级下写在后面的赢 */
.opt.locked {
  cursor: not-allowed;
}
.opt.locked .ico,
.opt.locked strong {
  color: var(--ink-faint);
}
.opt:disabled:hover {
  background: transparent;
}
.text {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
  line-height: 1.4;
}
.text strong {
  color: var(--ink);
  font-weight: 500;
  font-size: var(--t-sm);
}
.text small {
  font-size: var(--t-xs);
  color: var(--ink-faint);
}
.tick {
  flex: none;
  margin-top: 2px;
  color: var(--indigo);
}
.opt.review {
  margin-top: 4px;
  border-top: 1px solid var(--line);
  border-radius: 0 0 8px 8px;
}
.auto {
  flex: none;
  color: var(--indigo);
}
.switch {
  flex: none;
  position: relative;
  width: 30px;
  height: 18px;
  margin-top: 2px;
  border-radius: 9px;
  background: var(--line);
  transition: background 0.15s;
}
.switch span {
  position: absolute;
  top: 2px;
  left: 2px;
  width: 14px;
  height: 14px;
  border-radius: 50%;
  background: var(--panel, #fff);
  transition: transform 0.15s;
}
.switch.on {
  background: var(--indigo);
}
.switch.on span {
  transform: translateX(12px);
}
.hint {
  margin: 6px 8px 6px;
  padding-top: 8px;
  border-top: 1px solid var(--line);
  font-size: var(--t-xs);
  color: var(--ink-faint);
  line-height: 1.45;
}
</style>
