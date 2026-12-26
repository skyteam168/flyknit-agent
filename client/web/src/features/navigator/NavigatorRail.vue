<script setup lang="ts">
import { computed } from 'vue'
import { railWindow, type NavNode } from './conversationNavigator'

/**
 * 收起时的细横线：一条一个节点。员工的话、总结长一点，工具步骤短一点；没做成的偏红；当前读到的那条加深。
 * 节点太多放不下时只画当前附近的一段（capacity 条），不出现滚动条。
 */
const props = defineProps<{ nodes: NavNode[]; active: number; capacity: number }>()

const range = computed(() => railWindow(props.nodes.length, props.active, props.capacity))
const shown = computed(() => props.nodes.slice(range.value[0], range.value[1]).map((n, k) => ({ n, i: range.value[0] + k })))

const Width: Record<NavNode['kind'], number> = { start: 14, user: 16, final: 16, answer: 12, agent: 10, plan: 10, tools: 7 }
</script>

<template>
  <div class="lines" aria-hidden="true">
    <span
      v-for="{ n, i } in shown"
      :key="n.key"
      class="line"
      :class="[n.kind, { on: i === active, error: n.error }]"
      :style="{ width: Width[n.kind] + (i === active ? 4 : 0) + 'px' }"
    />
  </div>
</template>

<style scoped>
.lines {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 7px;
  padding: 8px 6px;
  border-radius: 8px;
  transition: background 0.15s ease;
}
.line {
  display: block;
  flex: none;
  height: 2px;
  border-radius: 2px;
  background: color-mix(in srgb, var(--ink) 18%, transparent);
  transition:
    width 0.18s ease,
    background 0.18s ease;
}
.line.user,
.line.final,
.line.start {
  background: color-mix(in srgb, var(--ink) 30%, transparent);
}
.line.error {
  background: color-mix(in srgb, var(--red) 55%, transparent);
}
.line.on {
  background: var(--ink);
}
@media (prefers-reduced-motion: reduce) {
  .lines,
  .line {
    transition: none;
  }
}
</style>
