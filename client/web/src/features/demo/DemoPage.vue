<script setup lang="ts">
/**
 * 演示一遍，AI 学会（docs/demonstrations.md）。
 * 开始 → 员工在浏览器或程序里操作 → 停止 → 审阅步骤（删、改）→ 生成草稿 → 存成技能或自己的快捷指令。
 * 录下来的只是草稿：存的是给 AI 看的做法说明，不会自动回放；密码框等只记「员工自己填」。
 */
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { AppWindow, Globe, Lock, Square, Trash2, X, Zap, Puzzle, RotateCcw, Sparkles } from '@lucide/vue'
import {
  cancelDemo,
  demo,
  makeDraft,
  removeStep,
  restartDemo,
  saveShortcut,
  saveSkill,
  startDemo,
  stopDemo,
} from './store'
import type { DemoStep } from './types'

const { t } = useI18n()
const polish = ref(true)

function kindText(s: DemoStep) {
  const k = ['open', 'click', 'input', 'select', 'submit', 'key'].includes(s.kind) ? s.kind : 'other'
  return t(`ui.demo.kind.${k}`)
}
function where(s: DemoStep) {
  return s.source === 'browser' ? s.title || s.url : s.app || s.title
}
</script>

<template>
  <div class="page-root">
    <div class="page">
      <header>
        <h2>{{ t('ui.demo.title') }}</h2>
      </header>
      <p class="sub">{{ t('ui.demo.subtitle') }}</p>

      <!-- 开始 -->
      <template v-if="demo.phase === 'idle'">
        <label class="field">
          <span>{{ t('ui.demo.taskName') }}</span>
          <input v-model="demo.title" maxlength="60" :placeholder="t('ui.demo.taskNamePlaceholder')" />
        </label>
        <div class="starts">
          <button
            v-if="demo.sources.includes('browser')"
            type="button"
            class="start"
            :disabled="demo.busy"
            @click="startDemo('browser')"
          >
            <Globe :size="22" />
            <b>{{ t('ui.demo.startBrowser') }}</b>
            <small>{{ t('ui.demo.startBrowserHint') }}</small>
          </button>
          <button
            v-if="demo.sources.includes('desktop')"
            type="button"
            class="start"
            :disabled="demo.busy"
            @click="startDemo('desktop')"
          >
            <AppWindow :size="22" />
            <b>{{ t('ui.demo.startDesktop') }}</b>
            <small>{{ t('ui.demo.startDesktopHint') }}</small>
          </button>
        </div>
        <p class="note"><Lock :size="13" /> {{ t('ui.demo.privacy') }}</p>
      </template>

      <!-- 录制中 -->
      <section v-else-if="demo.phase === 'recording'">
        <div class="sec-head">
          <h3><span class="dot" /> {{ t('ui.demo.recording', { n: demo.steps.length }) }}</h3>
          <span class="acts">
            <button type="button" class="act" :disabled="demo.busy" @click="stopDemo"><Square :size="13" /> {{ t('ui.demo.stop') }}</button>
            <button type="button" class="act ghost" @click="cancelDemo"><X :size="13" /> {{ t('ui.demo.cancel') }}</button>
          </span>
        </div>
        <p class="hint">{{ t(demo.source === 'browser' ? 'ui.demo.recordingBrowser' : 'ui.demo.recordingDesktop') }}</p>
        <ol class="steps">
          <li v-for="s in demo.steps" :key="s.id">
            <span class="kind">{{ kindText(s) }}</span>
            <span class="main">
              <b>{{ s.label || where(s) }}</b>
              <small v-if="s.sensitive"><Lock :size="11" /> {{ t('ui.demo.sensitive') }}</small>
              <small v-else-if="s.value">{{ s.value }}</small>
            </span>
          </li>
        </ol>
      </section>

      <!-- 审阅步骤 -->
      <section v-else-if="demo.phase === 'review'">
        <div class="sec-head">
          <h3>{{ t('ui.demo.review', { n: demo.steps.length }) }}</h3>
          <button type="button" class="act ghost" @click="restartDemo"><RotateCcw :size="13" /> {{ t('ui.demo.restart') }}</button>
        </div>
        <p class="hint">{{ t('ui.demo.reviewHint') }}</p>
        <p v-if="demo.dropped" class="hint">{{ t('ui.demo.dropped', { n: demo.dropped }) }}</p>
        <ol class="steps">
          <li v-for="s in demo.steps" :key="s.id">
            <span class="kind">{{ kindText(s) }}</span>
            <span class="main edit">
              <input v-model="s.label" maxlength="200" :placeholder="where(s)" :aria-label="t('ui.demo.label')" />
              <small v-if="s.sensitive" class="secret"><Lock :size="11" /> {{ t('ui.demo.sensitive') }}</small>
              <input
                v-else-if="s.kind === 'input' || s.kind === 'select'"
                v-model="s.value"
                maxlength="200"
                :aria-label="t('ui.demo.value')"
                :placeholder="t('ui.demo.valuePlaceholder')"
              />
              <small v-if="where(s)" class="where">{{ where(s) }}</small>
            </span>
            <button type="button" class="icon" :title="t('ui.demo.removeStep')" :aria-label="t('ui.demo.removeStep')" @click="removeStep(s.id)">
              <Trash2 :size="14" />
            </button>
          </li>
        </ol>
        <div class="foot">
          <label class="check"><input v-model="polish" type="checkbox" /> {{ t('ui.demo.polish') }}</label>
          <button type="button" class="act primary" :disabled="demo.busy || !demo.steps.length" @click="makeDraft(polish)">
            <Sparkles :size="13" /> {{ demo.busy ? t('ui.demo.drafting') : t('ui.demo.makeDraft') }}
          </button>
        </div>
      </section>

      <!-- 草稿 -->
      <template v-else-if="demo.phase === 'draft' && demo.draft">
        <p class="hint">{{ t(demo.polished ? 'ui.demo.draftPolished' : 'ui.demo.draftPlain') }}</p>
        <section>
          <div class="sec-head">
            <h3><Puzzle :size="15" /> {{ t('ui.demo.asSkill') }}</h3>
          </div>
          <p class="hint">{{ t('ui.demo.asSkillHint') }}</p>
          <label class="field">
            <span>{{ t('ui.demo.skillName') }}</span>
            <input v-model="demo.draft.name" maxlength="64" />
          </label>
          <label class="field">
            <span>{{ t('ui.demo.skillDescription') }}</span>
            <input v-model="demo.draft.description" maxlength="300" />
          </label>
          <label class="field">
            <span>{{ t('ui.demo.skillBody') }}</span>
            <textarea v-model="demo.draft.body" rows="12" />
          </label>
          <div class="foot">
            <button type="button" class="act primary" @click="saveSkill"><Puzzle :size="13" /> {{ t('ui.demo.saveSkill') }}</button>
          </div>
        </section>
        <section>
          <div class="sec-head">
            <h3><Zap :size="15" /> {{ t('ui.demo.asShortcut') }}</h3>
          </div>
          <p class="hint">{{ t('ui.demo.asShortcutHint') }}</p>
          <label class="field">
            <span>{{ t('ui.demo.shortcutName') }}</span>
            <input v-model="demo.draft.shortcutName" maxlength="32" />
          </label>
          <label class="field">
            <span>{{ t('ui.demo.shortcutTemplate') }}</span>
            <textarea v-model="demo.draft.shortcutTemplate" rows="6" />
          </label>
          <div class="foot">
            <button type="button" class="act primary" @click="saveShortcut"><Zap :size="13" /> {{ t('ui.demo.saveShortcut') }}</button>
          </div>
        </section>
        <div class="foot">
          <button type="button" class="act ghost" @click="demo.phase = 'review'">{{ t('ui.demo.backToSteps') }}</button>
          <button type="button" class="act ghost" @click="restartDemo"><RotateCcw :size="13" /> {{ t('ui.demo.restart') }}</button>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.page-root {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  overflow-y: auto;
  background: var(--loom);
}
.page {
  width: 100%;
  max-width: 860px;
  margin: 0 auto;
  padding: 22px 28px 28px;
}
h2 {
  margin: 0;
  font-size: var(--t-lg, 18px);
}
.sub,
.hint,
.note {
  margin: 4px 0 12px;
  color: var(--ink-faint);
  font-size: var(--t-sm);
}
.note {
  display: flex;
  gap: 6px;
  align-items: center;
}
.field {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin-bottom: 10px;
  font-size: var(--t-sm);
}
.field span {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
input:not([type='checkbox']),
textarea {
  width: 100%;
  min-width: 0;
  padding: 6px 8px;
  border: 1px solid var(--line-strong);
  border-radius: 8px;
  background: var(--paper, var(--cloth));
  color: inherit;
  font: inherit;
  font-size: var(--t-sm);
}
textarea {
  resize: vertical;
  font-family: var(--mono, ui-monospace, monospace);
}
.starts {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 12px;
  margin: 6px 0 12px;
}
.start {
  display: flex;
  flex-direction: column;
  gap: 6px;
  align-items: flex-start;
  padding: 16px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
  color: var(--ink);
  text-align: left;
}
.start:hover:not(:disabled) {
  border-color: var(--indigo);
}
.start svg {
  color: var(--indigo);
}
.start small {
  color: var(--ink-faint);
}
section {
  margin-bottom: 14px;
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 14px;
  background: var(--cloth);
}
.sec-head {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 6px;
}
h3 {
  display: inline-flex;
  gap: 6px;
  align-items: center;
  margin: 0;
  font-size: var(--t-sm);
}
.dot {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  background: var(--red);
  animation: blink 1.2s infinite;
}
@keyframes blink {
  50% {
    opacity: 0.3;
  }
}
.acts {
  display: inline-flex;
  gap: 6px;
}
.steps {
  margin: 0;
  padding: 0;
  list-style: none;
  counter-reset: step;
}
.steps li {
  display: flex;
  gap: 8px;
  align-items: flex-start;
  padding: 7px 0;
  border-top: 1px solid var(--line);
  counter-increment: step;
}
.steps li::before {
  flex: none;
  width: 22px;
  padding-top: 3px;
  color: var(--ink-faint);
  content: counter(step) '.';
  font-size: var(--t-xs);
}
.steps li:first-child {
  border-top: 0;
}
.kind {
  flex: none;
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--indigo-wash);
  color: var(--indigo);
  font-size: 11px;
}
.main {
  display: flex;
  flex: 1;
  flex-direction: column;
  gap: 4px;
  min-width: 0;
}
.main b,
.main small {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.main b {
  font-size: var(--t-sm);
  font-weight: 600;
}
.main small {
  display: inline-flex;
  gap: 4px;
  align-items: center;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.secret {
  color: #9a6a00 !important;
}
.foot {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  align-items: center;
  justify-content: flex-end;
  margin-top: 8px;
}
.check {
  display: inline-flex;
  gap: 6px;
  align-items: center;
  font-size: var(--t-sm);
}
.act {
  display: inline-flex;
  flex: none;
  gap: 4px;
  align-items: center;
  padding: 4px 12px;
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
.act.ghost {
  color: var(--ink-faint);
}
.act:disabled {
  opacity: 0.55;
}
.icon {
  display: grid;
  flex: none;
  place-items: center;
  width: 26px;
  height: 26px;
  border: 0;
  border-radius: 6px;
  background: none;
  color: var(--ink-faint);
}
.icon:hover {
  background: var(--indigo-wash);
  color: var(--ink);
}
@media (max-width: 560px) {
  .page {
    padding: 16px;
  }
}
</style>
