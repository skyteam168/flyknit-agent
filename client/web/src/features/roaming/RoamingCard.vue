<script setup lang="ts">
/**
 * 设置 →「数据」里的「跨电脑同步」（宿主 Core/Roaming，docs/roaming.md）：显示和哪些电脑一起同步、上次同步的结果，可以马上同步一次。
 * IT 没打开时只显示一句说明；认人、放行都在服务端。
 */
import { computed, onMounted, reactive } from 'vue'
import { useI18n } from 'vue-i18n'
import { RefreshCw } from '@lucide/vue'
import { bridge, type RoamingStatus } from '../../bridge'

const { t } = useI18n()
const state = reactive<{ loaded: boolean; busy: boolean; status: RoamingStatus | null }>({ loaded: false, busy: false, status: null })

async function load() {
  try {
    state.status = await bridge.roamingStatus()
  } catch {
    state.status = null // 旧版宿主没有
  }
  state.loaded = true
}
onMounted(() => void load())

async function syncNow() {
  state.busy = true
  try {
    state.status = await bridge.roamingSync()
  } finally {
    state.busy = false
  }
}

async function toggleMemory(event: Event) {
  const on = (event.target as HTMLInputElement).checked
  state.busy = true
  try {
    state.status = await bridge.roamingMemory(on)
  } finally {
    state.busy = false
  }
}

async function toggleChats(event: Event) {
  const on = (event.target as HTMLInputElement).checked
  state.busy = true
  try {
    state.status = await bridge.roamingChats(on)
  } finally {
    state.busy = false
  }
}

const when = computed(() => {
  const at = state.status?.lastAt
  const d = at ? new Date(at) : null
  return d && !Number.isNaN(d.getTime()) ? d.toLocaleString(undefined, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }) : ''
})
</script>

<template>
  <section v-if="state.loaded && state.status" class="card roaming">
    <h3>{{ t('ui.roaming.title') }}</h3>
    <p class="hint">{{ t('ui.roaming.hint') }}</p>
    <p v-if="!state.status.allowed" class="hint off">{{ t('ui.roaming.notAllowed') }}</p>
    <template v-else>
      <p v-if="state.status.lastAt && !state.status.enabled" class="hint off">{{ t('ui.roaming.notLinked') }}</p>
      <template v-else-if="state.status.lastAt">
        <p class="line">
          {{ state.status.devices.length ? t('ui.roaming.devices', { names: state.status.devices.join('、') }) : t('ui.roaming.noDevices') }}
        </p>
        <small>{{ t('ui.roaming.last', { when, up: state.status.uploaded, down: state.status.downloaded, removed: state.status.removed }) }}</small>
        <small v-if="state.status.failed" class="warn">{{ t('ui.roaming.failed', { n: state.status.failed }) }}</small>
        <small v-if="state.status.error" class="warn">{{ state.status.error }}</small>
      </template>
      <small v-else>{{ t('ui.roaming.never') }}</small>
      <label v-if="state.status.memoryAllowed" class="memory">
        <input type="checkbox" :checked="!!state.status.memory" :disabled="state.busy" @change="toggleMemory" />
        <span>
          {{ t('ui.roaming.memory') }}
          <small>{{ t('ui.roaming.memoryHint') }}</small>
        </span>
      </label>
      <p v-if="state.status.templatesAllowed" class="hint">{{ t('ui.roaming.templates') }}</p>
      <label v-if="state.status.chatsAllowed" class="memory">
        <input type="checkbox" :checked="!!state.status.chats" :disabled="state.busy" @change="toggleChats" />
        <span>
          {{ t('ui.roaming.chats') }}
          <small>{{ t('ui.roaming.chatsHint') }}</small>
          <small v-if="state.status.chats && state.status.chatResult">
            {{ t('ui.roaming.chatsLast', { up: state.status.chatResult.uploaded, down: state.status.chatResult.downloaded, removed: state.status.chatResult.removed }) }}
            <template v-if="state.status.chatResult.more">{{ t('ui.roaming.chatsMore') }}</template>
          </small>
          <small v-if="state.status.chats && state.status.chatResult?.failed" class="warn">{{ t('ui.roaming.failed', { n: state.status.chatResult.failed }) }}</small>
        </span>
      </label>
      <div class="row">
        <button type="button" class="btn" :disabled="state.busy" @click="syncNow">
          <RefreshCw :size="14" /> {{ state.busy ? t('ui.roaming.syncing') : t('ui.roaming.sync') }}
        </button>
      </div>
    </template>
  </section>
</template>

<style scoped>
.roaming small,
.hint.off {
  display: block;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
.roaming .warn {
  color: var(--warn, #b7791f);
}
.roaming .line {
  margin: 8px 0 2px;
}
.memory {
  display: flex;
  gap: 8px;
  align-items: flex-start;
  margin-top: 10px;
  cursor: pointer;
}
.memory input {
  margin-top: 3px;
}
.row {
  display: flex;
  gap: 8px;
  margin-top: 10px;
}
</style>
