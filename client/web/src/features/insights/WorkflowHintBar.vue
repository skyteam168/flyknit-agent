<script setup lang="ts">
/**
 * 做完一件事后输入框上方的一行小提示（docs/personal-insights.md）：
 * 「这类事你做过 3 次了」「这是定期要做的事」→ 存成我的快捷指令 / 每周自动做 / 不再提示。
 * 只是打开编辑：快捷指令点了才存；定时任务只是打开定时任务页、填好内容，员工看过点保存才建。
 */
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { CalendarClock, Sparkles, Zap, X } from '@lucide/vue'
import { currentState, state } from '../../store'
import { dismissHint, hasCommand, hintsOff, insights, saveHintAsCommand, scheduleHint } from './store'

const { t } = useI18n()

const id = computed(() => state.currentId)
const hint = computed(() => (id.value && !currentState.value?.busy ? insights.hints[id.value] ?? null : null))
const saving = ref(false)

async function save() {
  if (!id.value || !hint.value) return
  saving.value = true
  try {
    await saveHintAsCommand(id.value, hint.value)
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div v-if="hint && id" class="hint" role="status">
    <Sparkles :size="14" class="spark" />
    <span class="text">
      {{ hint.reason === 'repeat' ? t('ui.insights.hint.repeat', { n: hint.times }) : t('ui.insights.hint.periodic') }}
    </span>
    <button v-if="!hasCommand(hint)" type="button" class="act" :disabled="saving" @click="save">
      <Zap :size="13" /> {{ t('ui.insights.hint.saveCommand') }}
    </button>
    <button v-if="hint.canSchedule" type="button" class="act" @click="scheduleHint(id, hint)">
      <CalendarClock :size="13" /> {{ t(`ui.insights.hint.schedule.${hint.cadence}`) }}
    </button>
    <button type="button" class="off" @click="hintsOff">{{ t('ui.insights.hint.off') }}</button>
    <button type="button" class="close" :aria-label="t('ui.insights.close')" :title="t('ui.insights.close')" @click="dismissHint(id)">
      <X :size="14" />
    </button>
  </div>
</template>

<style scoped>
.hint {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px 8px;
  margin: 0 0 8px;
  padding: 7px 10px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--indigo-wash);
  font-size: var(--t-xs);
}
.spark {
  flex: none;
  color: var(--indigo);
}
.text {
  flex: 1;
  min-width: 140px;
  color: var(--ink);
}
.act {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 9px;
  border: 1px solid var(--line-strong);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-xs);
}
.act:hover:not(:disabled) {
  border-color: var(--indigo);
}
.off {
  border: 0;
  background: none;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.off:hover {
  color: var(--ink);
  text-decoration: underline;
}
.close {
  display: grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.close:hover {
  background: var(--cloth);
  color: var(--ink);
}
</style>
