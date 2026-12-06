<script setup lang="ts">
import { computed } from 'vue'
import {
  BarChart3,
  CalendarCheck,
  Clock,
  Factory,
  FileSearch,
  FileText,
  FolderInput,
  Globe,
  Image,
  Layers,
  ListChecks,
  Mail,
  PenLine,
  PieChart,
  Presentation,
  ShoppingCart,
  Sparkles,
  Video,
} from '@lucide/vue'
import type { Component } from 'vue'

/** 场景卡片的图标：服务端只给名字（白名单在 home_scene_service.ICONS），认不出的用文档图标 */
/** plain：只要图标本身（快捷按钮里用），不要带颜色的方块 */
const props = withDefaults(defineProps<{ icon: string; tone: string; size?: number; plain?: boolean }>(), { size: 17, plain: false })

const ICONS: Record<string, Component> = {
  doc: FileText,
  chart: BarChart3,
  slides: Presentation,
  list: ListChecks,
  search: FileSearch,
  folder: FolderInput,
  pen: PenLine,
  image: Image,
  layers: Layers,
  cart: ShoppingCart,
  mail: Mail,
  globe: Globe,
  cal: CalendarCheck,
  pie: PieChart,
  factory: Factory,
  clock: Clock,
  video: Video,
  sparkle: Sparkles,
}
const TONES = ['indigo', 'teal', 'amber', 'rose']
const icon = computed(() => ICONS[props.icon] ?? FileText)
const tone = computed(() => (TONES.includes(props.tone) ? props.tone : 'indigo'))
</script>

<template>
  <component :is="icon" v-if="plain" :size="size" />
  <span v-else class="ico" :class="tone"><component :is="icon" :size="size" /></span>
</template>

<style scoped>
.ico {
  display: grid;
  flex: none;
  place-items: center;
  width: 34px;
  height: 34px;
  border-radius: 10px;
}
.indigo {
  background: var(--indigo-wash);
  color: var(--indigo);
}
.teal {
  background: var(--thread-wash);
  color: var(--thread);
}
.amber {
  background: var(--amber-wash);
  color: var(--amber);
}
.rose {
  background: var(--red-wash);
  color: var(--red);
}
</style>
