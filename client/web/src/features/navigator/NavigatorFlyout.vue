<script setup lang="ts">
import { nextTick, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { mcpToolLabel } from '../../store'
import type { NavNode } from './conversationNavigator'

/**
 * 展开后的浮层：从细线右边浮出来，按顺序列出节点，当前读到的高亮，点一下跳过去。
 * 绝对定位，不挤聊天内容；太长在浮层里面滚。
 */
const props = defineProps<{ nodes: NavNode[]; active: number; cursor: number; maxHeight: number }>()
const emit = defineEmits<{ jump: [index: number] }>()
const { t, te } = useI18n()
const list = ref<HTMLElement>()

function toolName(name: string) {
  return mcpToolLabel(name) ?? (te(`tool.names.${name}`) ? t(`tool.names.${name}`) : name)
}

function label(n: NavNode): string {
  switch (n.kind) {
    case 'start':
      return t('ui.chatNav.start')
    case 'tools': {
      const names = (n.tools ?? []).slice(0, 3).map(toolName).join(t('ui.fold.sep')) + ((n.tools?.length ?? 0) > 3 ? t('ui.fold.more') : '')
      return t('ui.chatNav.tools', { n: n.steps ?? 0, names })
    }
    case 'agent':
      return n.title || t(n.tools?.[0] === 'ask_expert' ? 'ui.fold.expert' : 'ui.fold.subagent')
    case 'plan':
      return n.title || t('ui.chatNav.plan')
    case 'user':
      return n.title || t('ui.chatNav.userEmpty')
    default:
      return n.title || t('ui.chatNav.answer')
  }
}

function tag(n: NavNode): string {
  switch (n.kind) {
    case 'agent':
      return t(n.tools?.[0] === 'ask_expert' ? 'ui.fold.expert' : 'ui.fold.subagent')
    case 'plan':
      return t('ui.chatNav.tagPlan')
    case 'final':
      return t('ui.chatNav.tagFinal')
    default:
      return ''
  }
}

/** 打开时 / 键盘挪动时，把当前那一项滚进浮层可视区 */
function reveal(i: number) {
  void nextTick(() => list.value?.querySelector<HTMLElement>(`[data-i="${i}"]`)?.scrollIntoView({ block: 'nearest' }))
}
onMounted(() => reveal(props.active))
watch(
  () => props.cursor,
  (c) => c >= 0 && reveal(c),
)
</script>

<template>
  <div ref="list" class="flyout" role="list" :style="{ maxHeight: maxHeight + 'px' }">
    <button
      v-for="(n, i) in nodes"
      :key="n.key"
      type="button"
      role="listitem"
      tabindex="-1"
      class="item"
      :class="[n.kind, { on: i === active, cur: i === cursor, error: n.error }]"
      :data-i="i"
      :aria-current="i === active ? 'true' : undefined"
      @click="emit('jump', i)"
    >
      <span class="text">{{ label(n) }}</span>
      <span v-if="n.error" class="badge bad">{{ t('ui.chatNav.failed') }}</span>
      <span v-else-if="n.running" class="badge">{{ t('ui.chatNav.running') }}</span>
      <span v-else-if="tag(n)" class="badge">{{ tag(n) }}</span>
    </button>
  </div>
</template>

<style scoped>
.flyout {
  position: absolute;
  top: 0;
  left: 100%;
  display: flex;
  flex-direction: column;
  width: 240px;
  overflow-y: auto;
  padding: 6px;
  margin-left: 4px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: color-mix(in srgb, var(--cloth) 97%, transparent);
  box-shadow: var(--shadow-pop, 0 10px 30px rgb(0 0 0 / 18%));
  backdrop-filter: blur(8px);
  animation: nav-in 0.16s ease-out;
}
@keyframes nav-in {
  from {
    opacity: 0;
    transform: translateX(-6px);
  }
}
.item {
  display: flex;
  flex: none;
  align-items: center;
  gap: 8px;
  padding: 6px 10px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
  text-align: left;
  cursor: pointer;
  transition: background 0.15s ease;
}
.text {
  overflow: hidden;
  flex: 1;
  min-width: 0;
  text-overflow: ellipsis;
  white-space: nowrap;
}
/* 员工的话、总结是骨架：字深一点；工具步骤是过程：缩进、淡一点 */
.item.user,
.item.final,
.item.start {
  color: var(--ink);
}
.item.tools,
.item.agent,
.item.plan {
  padding-left: 20px;
  font-size: calc(12.5px * var(--font-scale));
}
.item.tools {
  color: var(--ink-faint);
}
.item.error .text {
  color: var(--red);
}
.item:hover,
.item.cur {
  background: var(--cloth-sunk);
}
.item.on {
  background: color-mix(in srgb, var(--ink) 8%, transparent);
  color: var(--ink);
  font-weight: 600;
}
.badge {
  flex: none;
  padding: 0 6px;
  border: 1px solid var(--line);
  border-radius: 4px;
  color: var(--ink-faint);
  font-size: calc(11px * var(--font-scale));
  font-weight: 400;
  line-height: 18px;
}
.badge.bad {
  border-color: color-mix(in srgb, var(--red) 40%, transparent);
  color: var(--red);
}
@media (prefers-reduced-motion: reduce) {
  .flyout {
    animation: none;
  }
}
</style>
