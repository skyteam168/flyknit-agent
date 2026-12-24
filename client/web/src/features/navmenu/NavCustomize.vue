<script setup lang="ts">
/**
 * 自定义菜单（参照 WorkBuddy）：上面是一级菜单（侧栏里直接显示的），下面是「更多」里的。
 * 拖动一项调顺序，或者拖到另一组；也可以点每行右边的箭头直接挪过去（不方便拖的时候）。
 * 「新建任务」固定在最上面，不在这里。
 */
import { ref, type Component } from 'vue'
import { useI18n } from 'vue-i18n'
import { ArrowDown, ArrowUp, GripVertical, RotateCcw, X } from '@lucide/vue'
import { moveNav, navLayout, resetNav, type NavId, type NavZone } from './store'

const props = defineProps<{ items: Record<NavId, { icon: Component; label: string; hidden?: boolean }> }>()
const emit = defineEmits<{ close: [] }>()
const { t } = useI18n()

const visible = (zone: NavZone) => navLayout[zone].filter((id) => !props.items[id].hidden)

// ---------- 拖拽 ----------
const dragging = ref<NavId | null>(null)
/** 放下去会落在哪：哪一组、排在第几个（按这一组完整的排列算，含隐藏的项） */
const dropAt = ref<{ zone: NavZone; index: number } | null>(null)

function start(id: NavId, e: DragEvent) {
  dragging.value = id
  e.dataTransfer?.setData('text/plain', id)
  if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move'
}
function over(zone: NavZone, id: NavId, e: DragEvent) {
  if (!dragging.value) return
  e.preventDefault()
  const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
  const after = e.clientY > rect.top + rect.height / 2
  dropAt.value = { zone, index: navLayout[zone].indexOf(id) + (after ? 1 : 0) }
}
/** 拖到一组的空白处：放到这一组最后 */
function overZone(zone: NavZone, e: DragEvent) {
  if (!dragging.value) return
  e.preventDefault()
  if (e.target === e.currentTarget) dropAt.value = { zone, index: navLayout[zone].length }
}
function drop() {
  if (dragging.value && dropAt.value) moveNav(dragging.value, dropAt.value.zone, dropAt.value.index)
  end()
}
function end() {
  dragging.value = null
  dropAt.value = null
}
const lineBefore = (zone: NavZone, id: NavId) => dropAt.value?.zone === zone && dropAt.value.index === navLayout[zone].indexOf(id)
const lineEnd = (zone: NavZone) => dropAt.value?.zone === zone && dropAt.value.index >= navLayout[zone].length

/** 不拖也能挪：一级菜单 ↔ 更多 */
const flip = (id: NavId, zone: NavZone) => moveNav(id, zone === 'main' ? 'more' : 'main', zone === 'main' ? 0 : navLayout.main.length)
</script>

<template>
  <div class="scrim" @click.self="emit('close')" @keydown.esc="emit('close')">
    <div class="dialog" role="dialog" :aria-label="t('ui.navMenu.customize')">
      <header>
        <strong>{{ t('ui.navMenu.customize') }}</strong>
        <button type="button" class="icon" :aria-label="t('ui.navMenu.done')" @click="emit('close')"><X :size="16" /></button>
      </header>
      <p class="hint">{{ t('ui.navMenu.hint') }}</p>

      <!-- 标题和底部按钮固定，只有中间的列表滚动：小屏幕上列表再长也不会盖住「恢复默认 / 完成」 -->
      <div class="body">
      <template v-for="zone in (['main', 'more'] as NavZone[])" :key="zone">
        <h4>{{ zone === 'main' ? t('ui.navMenu.main') : t('ui.navMenu.more') }}</h4>
        <ul class="zone" :class="{ target: dropAt?.zone === zone }" @dragover="overZone(zone, $event)" @drop.prevent="drop">
          <li class="fixed" v-if="zone === 'main'">
            <span class="name">{{ t('sidebar.newChat') }}</span>
            <small>{{ t('ui.navMenu.fixed') }}</small>
          </li>
          <li
            v-for="id in visible(zone)"
            :key="id"
            draggable="true"
            :class="{ dragging: dragging === id, before: lineBefore(zone, id) }"
            @dragstart="start(id, $event)"
            @dragover="over(zone, id, $event)"
            @drop.prevent="drop"
            @dragend="end"
          >
            <component :is="items[id].icon" :size="16" class="ico" />
            <span class="name">{{ items[id].label }}</span>
            <button type="button" class="move" :title="zone === 'main' ? t('ui.navMenu.toMore') : t('ui.navMenu.toMain')" @click="flip(id, zone)">
              <component :is="zone === 'main' ? ArrowDown : ArrowUp" :size="14" />
            </button>
            <GripVertical :size="15" class="grip" />
          </li>
          <li v-if="lineEnd(zone)" class="end-line" />
          <li v-if="!visible(zone).length" class="empty">{{ t('ui.navMenu.dropHere') }}</li>
        </ul>
      </template>
      </div>

      <footer>
        <button type="button" class="link" @click="resetNav"><RotateCcw :size="13" /> {{ t('ui.navMenu.reset') }}</button>
        <span class="spacer" />
        <button type="button" class="btn primary" @click="emit('close')">{{ t('ui.navMenu.done') }}</button>
      </footer>
    </div>
  </div>
</template>

<style scoped>
.scrim {
  position: fixed;
  inset: 0;
  z-index: 80;
  display: grid;
  place-items: center;
  background: rgb(0 0 0 / 35%);
}
.dialog {
  display: flex;
  flex-direction: column;
  gap: 6px;
  width: min(420px, calc(100vw - 32px));
  max-height: calc(100vh - 32px);
  overflow: hidden;
  padding: 16px 18px;
  border: 1px solid var(--line);
  border-radius: 16px;
  background: var(--cloth);
  box-shadow: var(--shadow-pop);
}
.dialog > header,
.dialog > .hint,
.dialog > footer {
  flex: none;
}
.body {
  flex: 1 1 auto;
  min-height: 0;
  overflow-y: auto;
  margin: 0 -6px;
  padding: 0 6px;
}
header {
  display: flex;
  align-items: center;
  justify-content: center;
  position: relative;
  font-size: var(--t-md, 15px);
}
header .icon {
  position: absolute;
  right: 0;
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 7px;
  color: var(--ink-soft);
}
header .icon:hover {
  background: var(--chip);
}
.hint {
  margin: 2px 0 4px;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  text-align: center;
}
h4 {
  margin: 10px 0 2px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
  font-weight: 600;
}
.zone {
  flex: none;
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-height: 44px;
  margin: 0;
  padding: 4px;
  border: 1px dashed transparent;
  border-radius: 12px;
  list-style: none;
}
.zone.target {
  border-color: var(--indigo);
}
li {
  flex: none;
  position: relative;
  display: flex;
  align-items: center;
  gap: 10px;
  height: 40px;
  padding: 0 10px 0 12px;
  border-radius: 10px;
  background: var(--chip);
  color: var(--ink);
  font-size: var(--t-sm);
  cursor: grab;
  user-select: none;
}
li.fixed {
  cursor: default;
  opacity: 0.75;
}
li.fixed small {
  margin-left: auto;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
li.dragging {
  opacity: 0.4;
}
li.before::before,
li.end-line {
  content: '';
}
li.before::before {
  position: absolute;
  top: -4px;
  left: 6px;
  right: 6px;
  height: 2px;
  border-radius: 1px;
  background: var(--indigo);
}
li.end-line {
  height: 2px;
  padding: 0;
  margin: 0 6px;
  background: var(--indigo);
}
li.empty {
  justify-content: center;
  background: transparent;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  cursor: default;
}
.ico {
  flex: none;
  color: var(--ink-soft);
}
.name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.move {
  display: grid;
  place-items: center;
  width: 24px;
  height: 24px;
  border-radius: 6px;
  color: var(--ink-faint);
  opacity: 0;
}
li:hover .move {
  opacity: 1;
}
.move:hover {
  background: var(--line);
  color: var(--ink);
}
.grip {
  flex: none;
  color: var(--ink-faint);
}
footer {
  display: flex;
  align-items: center;
  margin-top: 10px;
}
.spacer {
  flex: 1;
}
.link {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  color: var(--ink-soft);
  font-size: var(--t-xs);
}
</style>
