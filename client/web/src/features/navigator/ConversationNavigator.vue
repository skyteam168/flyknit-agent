<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { currentState, state } from '../../store'
import { activeIndex, createNavigatorBuilder } from './conversationNavigator'
import NavigatorFlyout from './NavigatorFlyout.vue'
import NavigatorRail from './NavigatorRail.vue'

/**
 * 对话导航（task.md D1）：聊天区左边一列细横线，鼠标移上去向右浮出目录，点一下滚到那里。
 * 放在消息列表滚动区里、贴着可视区顶部（sticky + 高度 0），不占位置、不挤消息、不出横向滚动条。
 * 消息怎么画、画了哪些（只画最近 150 条、一轮做完会折叠）由 MessageList 管：
 * resolve 找到已经画出来的元素，reveal 在需要时先把它画出来（显示更早的 / 落到折叠行）。
 */
const props = defineProps<{
  scroller: HTMLElement | undefined
  resolve: (messageId: string) => HTMLElement | null
  reveal: (messageId: string) => Promise<HTMLElement | null>
}>()
const { t } = useI18n()

// 每个对话一个构建器：切回来时前面算过的轮还在缓存里
const builders = new Map<string, ReturnType<typeof createNavigatorBuilder>>()
const nodes = computed(() => {
  const st = currentState.value
  const id = state.currentId
  if (!st || !id) return []
  let b = builders.get(id)
  if (!b) builders.set(id, (b = createNavigatorBuilder()))
  return b.build(st.messages, st.tools, st.busy)
})

const active = ref(0)
const open = ref(false)
const cursor = ref(-1)
const height = ref(400)
let closeTimer: ReturnType<typeof setTimeout> | undefined
let lockUntil = 0
let frame = 0

/** 读到哪个节点：顶端过了可视区上沿的最后一个；滚到底就是最后一个 */
function update() {
  frame = 0
  const box = props.scroller
  const list = nodes.value
  if (!box || !list.length) return
  if (Date.now() < lockUntil) return
  if (box.scrollTop + box.clientHeight >= box.scrollHeight - 4) {
    active.value = list.length - 1
    return
  }
  const edge = box.getBoundingClientRect().top + 72
  active.value = activeIndex(list.length, (i) => props.resolve(list[i].messageId)?.getBoundingClientRect().top ?? null, edge)
}
function schedule() {
  if (!frame) frame = requestAnimationFrame(update)
}

let bound: HTMLElement | undefined
const ro = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(() => {
  height.value = props.scroller?.clientHeight ?? 400
  schedule()
}) : undefined
watch(
  () => props.scroller,
  (box) => {
    bound?.removeEventListener('scroll', schedule)
    if (bound) ro?.unobserve(bound)
    bound = box
    if (box) {
      box.addEventListener('scroll', schedule, { passive: true })
      ro?.observe(box)
      height.value = box.clientHeight
    }
    schedule()
  },
  { immediate: true },
)
// 新消息进来 / 工具状态变了：节点变了，重新对一下位置（等这一帧画完）
watch(nodes, schedule)
// 换了对话：收起浮层，从头算
watch(
  () => state.currentId,
  () => {
    open.value = false
    cursor.value = -1
    lockUntil = 0
    active.value = 0
    schedule()
  },
)
onBeforeUnmount(() => {
  bound?.removeEventListener('scroll', schedule)
  ro?.disconnect()
  if (frame) cancelAnimationFrame(frame)
  clearTimeout(closeTimer)
})

/** 细线能放几条：可视区高度减去上下留白，每条 2px 线 + 7px 间距 */
const capacity = computed(() => Math.max(4, Math.floor((height.value - 64) / 9)))
/** 浮层最高：不超过视口的 85%，也不超出聊天区 */
const flyoutMax = computed(() => Math.max(160, Math.min(window.innerHeight * 0.85, height.value - 32)))

function show() {
  clearTimeout(closeTimer)
  open.value = true
}
function hide() {
  clearTimeout(closeTimer)
  // 等一会儿再收：鼠标从细线挪到浮层、或者手抖划出去一下，都不会闪
  closeTimer = setTimeout(() => {
    open.value = false
    cursor.value = -1
  }, 250)
}

async function jump(i: number) {
  const n = nodes.value[i]
  if (!n) return
  const el = await props.reveal(n.messageId)
  active.value = i
  // 平滑滚动的过程中别让高亮来回跳；滚到底放不到顶上时也保持点的那个
  lockUntil = Date.now() + 700
  el?.scrollIntoView({ behavior: 'smooth', block: 'start' })
  open.value = false
  cursor.value = -1
  // 平滑滚动途中上面的内容还可能变高（代码块、图表、图片陆续画出来）：滚完核对一次，偏了直接校正
  if (el) setTimeout(() => settle(el), 650)
}
function settle(el: HTMLElement) {
  const box = props.scroller
  if (!box || !el.isConnected) return
  const atBottom = box.scrollTop + box.clientHeight >= box.scrollHeight - 4
  const off = el.getBoundingClientRect().top - box.getBoundingClientRect().top - 16
  if (!atBottom && Math.abs(off) > 8) el.scrollIntoView({ block: 'start' })
}

function onKey(e: KeyboardEvent) {
  const n = nodes.value.length
  if (!n) return
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    e.preventDefault()
    open.value = true
    const from = cursor.value < 0 ? active.value : cursor.value
    cursor.value = (from + (e.key === 'ArrowDown' ? 1 : -1) + n) % n
  } else if (e.key === 'Enter' && cursor.value >= 0) {
    e.preventDefault()
    void jump(cursor.value)
  } else if (e.key === 'Escape') {
    open.value = false
    cursor.value = -1
  }
}
</script>

<template>
  <div v-if="nodes.length >= 4" class="nav-anchor">
    <nav
      class="chat-nav"
      :class="{ open }"
      tabindex="0"
      :aria-label="t('ui.chatNav.label')"
      @mouseenter="show"
      @mouseleave="hide"
      @focusin="show"
      @focusout="hide"
      @keydown="onKey"
    >
      <NavigatorRail :nodes="nodes" :active="active" :capacity="capacity" />
      <NavigatorFlyout v-if="open" :nodes="nodes" :active="active" :cursor="cursor" :max-height="flyoutMax" @jump="jump" />
    </nav>
  </div>
</template>

<style scoped>
/* 高度 0、贴着滚动区顶部：随滚动停在可视区左上，不占消息的位置 */
.nav-anchor {
  position: sticky;
  top: 0;
  z-index: 6;
  height: 0;
}
.chat-nav {
  position: absolute;
  top: 16px;
  left: 4px;
  outline: none;
}
.chat-nav:hover :deep(.lines),
.chat-nav:focus-visible :deep(.lines),
.chat-nav.open :deep(.lines) {
  background: color-mix(in srgb, var(--ink) 5%, transparent);
}
.chat-nav:hover :deep(.line:not(.on):not(.error)) {
  background: color-mix(in srgb, var(--ink) 38%, transparent);
}
.chat-nav:focus-visible :deep(.lines) {
  box-shadow: 0 0 0 2px var(--line-strong);
}
</style>
