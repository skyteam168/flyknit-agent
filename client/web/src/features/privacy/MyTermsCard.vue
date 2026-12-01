<script setup lang="ts">
/**
 * 我的保护词（设置 → 数据管理）：员工自己觉得不该给 AI 看的词（新配方、客户代号……），发给模型前也换成代号。
 * 存在服务器上、只对自己生效，只会让更多内容被换掉，关不掉企业的规则。
 */
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { X } from '@lucide/vue'
import { toast } from '../../store'
import { addMyTerm, loadMyTerms, removeMyTerm, type MyTerm } from './store'

const { t } = useI18n()
const terms = ref<MyTerm[]>([])
const loaded = ref(false)
const error = ref('')
const value = ref('')
const label = ref('')
const busy = ref(false)

async function load() {
  const r = await loadMyTerms()
  loaded.value = true
  error.value = r.ok ? '' : r.message || ''
  if (r.ok) terms.value = r.data ?? []
}
onMounted(load)

async function add() {
  const v = value.value.trim()
  if (v.length < 2) return toast(t('ui.privacy.mine.tooShort'))
  busy.value = true
  try {
    const r = await addMyTerm(v, label.value.trim())
    if (!r.ok) return toast(r.message || t('ui.privacy.mine.failed'))
    terms.value = r.data ?? []
    value.value = ''
  } finally {
    busy.value = false
  }
}

async function remove(id: number) {
  const r = await removeMyTerm(id)
  if (!r.ok) return toast(r.message || t('ui.privacy.mine.failed'))
  terms.value = r.data ?? []
}
</script>

<template>
  <section class="card my-terms">
    <h3>{{ t('ui.privacy.mine.title') }}</h3>
    <p class="hint">{{ t('ui.privacy.mine.hint') }}</p>
    <div v-if="loaded && error" class="load-failed">
      <p>{{ t('ui.common.loadFailed', { msg: error }) }}</p>
      <button type="button" class="btn" @click="load">{{ t('ui.common.retry') }}</button>
    </div>
    <template v-else>
      <form class="row" @submit.prevent="add">
        <input v-model="value" maxlength="200" :placeholder="t('ui.privacy.mine.value')" />
        <input v-model="label" class="label" maxlength="12" :placeholder="t('ui.privacy.mine.label')" />
        <button type="submit" class="btn primary" :disabled="busy || value.trim().length < 2">{{ t('ui.privacy.mine.add') }}</button>
      </form>
      <ul v-if="terms.length" class="list">
        <li v-for="x in terms" :key="x.id">
          <span class="v">{{ x.value }}</span>
          <span class="l">[{{ x.label }}_n]</span>
          <button type="button" class="del" :aria-label="t('ui.privacy.mine.remove')" :title="t('ui.privacy.mine.remove')" @click="remove(x.id)"><X :size="14" /></button>
        </li>
      </ul>
      <p v-else-if="loaded" class="hint empty">{{ t('ui.privacy.mine.empty') }}</p>
    </template>
  </section>
</template>

<style scoped>
.row {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.row input {
  flex: 1;
  min-width: 160px;
  height: 32px;
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--cloth);
  color: var(--ink);
}
.row input.label {
  flex: 0 1 140px;
  min-width: 100px;
}
.list {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  margin: 12px 0 0;
  padding: 0;
  list-style: none;
}
.list li {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  max-width: 100%;
  padding: 3px 4px 3px 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  font-size: var(--t-sm);
}
.v {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.l {
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.del {
  display: grid;
  place-items: center;
  width: 20px;
  height: 20px;
  border: 0;
  border-radius: 50%;
  background: transparent;
  color: var(--ink-soft);
  cursor: pointer;
}
.del:hover {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
  color: var(--red);
}
.empty {
  margin-top: 10px;
}
</style>
