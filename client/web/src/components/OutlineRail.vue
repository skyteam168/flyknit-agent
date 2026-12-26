<script setup lang="ts">
import { onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'

/**
 * 文章节点导航（task.md B2a，参照你给的图一、图二）：
 * 长文稿左边一列细横线，一条代表一个标题（越深的级别越短），当前读到的那节高亮；
 * 鼠标划过去浮出标题列表（按级缩进），点一下跳到那一节，鼠标移开收回成细线。
 * 键盘：Tab 到细线上也会展开，方向键上下选、回车跳。
 */
export interface RailItem {
  level: number
  text: string
  el: HTMLElement
}

const props = defineProps<{ items: RailItem[]; container: HTMLElement | undefined }>()
const { t } = useI18n()

const active = ref(0)
const open = ref(false)
const cursor = ref(-1)
let closeTimer: ReturnType<typeof setTimeout> | undefined

const top = () => Math.min(...props.items.map((x) => x.level), 6)

/** 读到哪一节：最后一个顶到容器上沿（留一点余量）的标题 */
function update() {
  const box = props.container
  if (!box || !props.items.length) return
  const edge = box.getBoundingClientRect().top + 48
  let i = 0
  props.items.forEach((it, k) => {
    if (it.el.getBoundingClientRect().top <= edge) i = k
  })
  // 滚到底了：最后一节算读到
  if (box.scrollTop + box.clientHeight >= box.scrollHeight - 4) i = props.items.length - 1
  active.value = i
}

let bound: HTMLElement | undefined
watch(
  () => [props.container, props.items] as const,
  ([box]) => {
    bound?.removeEventListener('scroll', update)
    bound = box
    box?.addEventListener('scroll', update, { passive: true })
    update()
  },
  { immediate: true },
)
onBeforeUnmount(() => bound?.removeEventListener('scroll', update))

function show() {
  clearTimeout(closeTimer)
  open.value = true
}
function hide() {
  clearTimeout(closeTimer)
  // 稍等一下再收：鼠标从细线挪到列表上时不闪
  closeTimer = setTimeout(() => {
    open.value = false
    cursor.value = -1
  }, 160)
}
function jump(i: number) {
  props.items[i]?.el.scrollIntoView({ behavior: 'smooth', block: 'start' })
  active.value = i
}
function onKey(e: KeyboardEvent) {
  if (!open.value) return
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault()
    const n = props.items.length
    const from = cursor.value < 0 ? active.value : cursor.value
    cursor.value = (from + (e.key === 'ArrowDown' ? 1 : -1) + n) % n
  } else if (e.key === 'Enter' && cursor.value >= 0) {
    e.preventDefault()
    jump(cursor.value)
  } else if (e.key === 'Escape') {
    open.value = false
  }
}
</script>

<template>
  <nav
    class="rail"
    :class="{ open }"
    tabindex="0"
    :aria-label="t('ui.preview.outline')"
    @mouseenter="show"
    @mouseleave="hide"
    @focusin="show"
    @focusout="hide"
    @keydown="onKey"
  >
    <div class="lines" aria-hidden="true">
      <span
        v-for="(it, i) in items"
        :key="i"
        class="line"
        :class="{ on: i === active }"
        :style="{ width: Math.max(6, 18 - (it.level - top()) * 5) + 'px' }"
      />
    </div>
    <div v-if="open" class="list" role="list">
      <button
        v-for="(it, i) in items"
        :key="i"
        type="button"
        role="listitem"
        tabindex="-1"
        class="item"
        :class="{ on: i === active, cur: i === cursor, top: it.level === top() }"
        :style="{ paddingLeft: 10 + (it.level - top()) * 14 + 'px' }"
        @click="jump(i)"
      >
        {{ it.text }}
      </button>
    </div>
  </nav>
</template>

<style scoped>
.rail {
  position: absolute;
  top: 50%;
  left: 6px;
  z-index: 4;
  transform: translateY(-50%);
  outline: none;
}
.lines {
  display: flex;
  flex-direction: column;
  gap: 7px;
  max-height: 70vh;
  overflow: hidden;
  padding: 8px 6px;
  border-radius: 8px;
}
.rail:hover .lines,
.rail:focus-visible .lines {
  background: color-mix(in srgb, var(--ink) 5%, transparent);
}
.line {
  display: block;
  height: 2px;
  border-radius: 2px;
  background: color-mix(in srgb, var(--ink) 22%, transparent);
  transition: background 0.15s;
}
.line.on {
  background: var(--thread);
}
.list {
  position: absolute;
  top: 50%;
  left: 0;
  display: flex;
  flex-direction: column;
  width: 260px;
  max-height: 70vh;
  overflow-y: auto;
  padding: 6px;
  border: 1px solid var(--line);
  border-radius: var(--r-md, 10px);
  background: var(--cloth);
  box-shadow: 0 10px 30px rgb(0 0 0 / 14%);
  transform: translateY(-50%);
  animation: rail-in 0.14s ease-out;
}
@keyframes rail-in {
  from {
    opacity: 0;
    transform: translate(-6px, -50%);
  }
}
.item {
  overflow: hidden;
  flex: none;
  padding: 6px 10px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-soft);
  font-size: calc(13px * var(--font-scale));
  text-align: left;
  text-overflow: ellipsis;
  white-space: nowrap;
  cursor: pointer;
}
.item.top {
  color: var(--ink);
  font-weight: 600;
}
.item.on {
  color: var(--thread);
}
.item:hover,
.item.cur {
  background: var(--cloth-sunk);
}
@media (prefers-reduced-motion: reduce) {
  .list {
    animation: none;
  }
}
</style>
