<script setup lang="ts">
/**
 * 发送前提示：这段话里有几处会被换成代号再发给模型。只有「继续发送」「不发了」——没有原样发送，
 * 替换在服务端网关里做，员工端改不了。Composer 里挂一次（和拆分建议一样）。
 */
import { computed, nextTick, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ShieldCheck } from '@lucide/vue'
import { answerPrecheck, kindKey, privacy, sortedKinds } from './store'

const { t } = useI18n()
const quiet = ref(false)
const okBtn = ref<HTMLButtonElement>()
const items = computed(() => {
  const c = privacy.precheck?.counts ?? {}
  return sortedKinds(c).map((k) => {
    const key = kindKey(k)
    return { kind: k, label: key ? t(`ui.privacy.kind.${key}`) : k, n: c[k] }
  })
})
const secretOnly = computed(() => items.value.every((i) => kindKey(i.kind) === 'secret'))
watch(
  () => privacy.precheck,
  async (p) => {
    if (!p) return
    quiet.value = false
    await nextTick()
    okBtn.value?.focus()
  },
)
</script>

<template>
  <div v-if="privacy.precheck" class="scrim" @mousedown.self="answerPrecheck(false)" @keydown.esc="answerPrecheck(false)">
    <div class="dialog" role="alertdialog" aria-modal="true" :aria-label="t('ui.privacy.pre.title')">
      <h2><ShieldCheck :size="18" class="icon" />{{ t('ui.privacy.pre.title') }}</h2>
      <p>{{ t('ui.privacy.pre.body') }}</p>
      <ul>
        <li v-for="i in items" :key="i.kind">
          <span>{{ i.label }}</span><b>{{ t('ui.privacy.pre.count', { n: i.n }) }}</b>
        </li>
      </ul>
      <small>{{ secretOnly ? t('ui.privacy.hintSecret') : t('ui.privacy.pre.hint') }}</small>
      <label class="quiet"><input v-model="quiet" type="checkbox" />{{ t('ui.privacy.pre.quiet') }}</label>
      <div class="actions">
        <button type="button" class="btn" @click="answerPrecheck(false)">{{ t('ui.privacy.pre.cancel') }}</button>
        <button ref="okBtn" type="button" class="btn primary" @click="answerPrecheck(true, quiet)">{{ t('ui.privacy.pre.send') }}</button>
      </div>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: grid;
  place-items: center;
  background: color-mix(in srgb, var(--ink) 28%, transparent);
  padding: 16px;
}
.dialog {
  width: min(420px, 100%);
  padding: 20px 22px 16px;
  border-radius: var(--r-lg);
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
  animation: pop 160ms ease-out;
}
h2 {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0 0 6px;
  font-size: var(--t-lg);
  font-weight: 600;
}
.icon {
  color: var(--amber);
}
p {
  margin: 0 0 10px;
  color: var(--ink-soft);
}
ul {
  margin: 0 0 10px;
  padding: 8px 12px;
  list-style: none;
  border-radius: var(--r-md, 8px);
  background: var(--amber-wash);
}
li {
  display: flex;
  justify-content: space-between;
  padding: 3px 0;
}
small {
  display: block;
  color: var(--ink-soft);
  font-size: calc(12px * var(--font-scale));
  line-height: 1.5;
}
.quiet {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 12px 0 14px;
  color: var(--ink-soft);
  font-size: calc(12px * var(--font-scale));
  cursor: pointer;
}
.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
@keyframes pop {
  from {
    opacity: 0;
    transform: translateY(6px) scale(0.98);
  }
}
</style>
