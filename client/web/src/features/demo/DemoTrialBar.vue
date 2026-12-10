<script setup lang="ts">
/**
 * 试跑技能时输入框上方的对照条（docs/demonstrations.md「试跑和转正」）：
 * 录下的步骤一条条列出来，AI 的操作对上的打勾；跑完员工判定——没问题转正、有问题回去改、加入定时任务。
 * 「对上」只是按名字粗略比对给员工看个大概，转不转正由员工说了算。
 */
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { CalendarClock, Check, ChevronDown, ChevronUp, FlaskConical, PencilLine, X } from '@lucide/vue'
import { currentState, state } from '../../store'
import { closeTrial, promoteTrial, reviseTrial, scheduleSkill, trialMatches, trials } from './store'

const { t } = useI18n()
const open = ref(true)
const busy = ref(false)

const id = computed(() => state.currentId)
const trial = computed(() => (id.value ? trials[id.value] ?? null : null))
const running = computed(() => !!currentState.value?.busy)
const matches = computed(() => (id.value && trial.value ? trialMatches(id.value) : []))
const matched = computed(() => matches.value.filter(Boolean).length)

function stepText(kind: string, label: string, where: string) {
  const k = ['open', 'click', 'input', 'select', 'submit', 'key', 'note'].includes(kind) ? kind : 'other'
  return `${t(`ui.demo.kind.${k}`)} ${label || where}`
}

async function promote() {
  if (!id.value) return
  busy.value = true
  try {
    await promoteTrial(id.value)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div v-if="trial && id" class="trial" role="status">
    <div class="head">
      <FlaskConical :size="14" class="icon" />
      <span class="text">
        <b>{{ t('ui.demo.trial.title', { name: trial.skill }) }}</b>
        <span class="count">{{ t('ui.demo.trial.matched', { n: matched, total: trial.steps.length }) }}</span>
      </span>
      <button type="button" class="ghost" :aria-label="t(open ? 'ui.demo.trial.hideSteps' : 'ui.demo.trial.showSteps')" @click="open = !open">
        <component :is="open ? ChevronDown : ChevronUp" :size="14" />
      </button>
      <button type="button" class="ghost" :aria-label="t('ui.demo.trial.close')" :title="t('ui.demo.trial.close')" @click="closeTrial(id)">
        <X :size="14" />
      </button>
    </div>
    <ol v-if="open" class="steps">
      <li v-for="(s, i) in trial.steps" :key="s.id" :class="{ ok: matches[i] }">
        <Check v-if="matches[i]" :size="12" class="tick" />
        <span v-else class="dot" />
        <span class="label">{{ stepText(s.kind, s.label, s.title || s.url || s.app) }}</span>
      </li>
    </ol>
    <p class="hint">{{ t(running ? 'ui.demo.trial.running' : trial.promoted ? 'ui.demo.trial.promotedHint' : 'ui.demo.trial.judge') }}</p>
    <div v-if="!running" class="acts">
      <template v-if="!trial.promoted">
        <button type="button" class="act primary" :disabled="busy" @click="promote"><Check :size="13" /> {{ t('ui.demo.trial.promote') }}</button>
        <button type="button" class="act" @click="reviseTrial(id)"><PencilLine :size="13" /> {{ t('ui.demo.trial.revise') }}</button>
      </template>
      <button type="button" class="act" @click="scheduleSkill(trial.skill, trial.title, trial.steps)">
        <CalendarClock :size="13" /> {{ t('ui.demo.trial.schedule') }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.trial {
  margin: 0 0 8px;
  padding: 8px 10px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--indigo-wash);
  font-size: var(--t-xs);
}
.head {
  display: flex;
  gap: 8px;
  align-items: center;
}
.icon {
  flex: none;
  color: var(--indigo);
}
.text {
  display: flex;
  flex: 1;
  flex-wrap: wrap;
  gap: 4px 10px;
  align-items: baseline;
  min-width: 0;
}
.count {
  color: var(--ink-faint);
}
.ghost {
  display: grid;
  flex: none;
  place-items: center;
  width: 22px;
  height: 22px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.ghost:hover {
  background: var(--cloth);
  color: var(--ink);
}
.steps {
  max-height: 140px;
  margin: 6px 0 0;
  padding: 0 0 0 4px;
  overflow-y: auto;
  list-style: none;
}
.steps li {
  display: flex;
  gap: 6px;
  align-items: center;
  padding: 2px 0;
  color: var(--ink-faint);
}
.steps li.ok {
  color: var(--ink);
}
.tick {
  flex: none;
  color: #16a34a;
}
.dot {
  flex: none;
  width: 6px;
  height: 6px;
  margin: 0 3px;
  border-radius: 50%;
  background: var(--line-strong);
}
.label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.hint {
  margin: 6px 0 0;
  color: var(--ink-faint);
}
.acts {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  margin-top: 6px;
}
.act {
  display: inline-flex;
  gap: 4px;
  align-items: center;
  padding: 3px 10px;
  border: 1px solid var(--line-strong);
  border-radius: 999px;
  background: var(--cloth);
  color: var(--indigo);
  font-size: var(--t-xs);
}
.act.primary {
  border-color: var(--indigo);
  background: var(--indigo);
  color: #fff;
}
.act:disabled {
  opacity: 0.55;
}
</style>
