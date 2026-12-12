<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { Download } from '@lucide/vue'
import { convFiles, extLabel, outputFiles, uploadedFiles } from '../conversationFiles'
import { download } from '../library'
import { kindIcon } from '../libraryIcons'
import type { LibraryItem } from '../types'

/**
 * 侧面板「产出」（相当于 Claude 的 Artifacts）：这个对话里 AI 生成的文件和员工上传的文件，点开弹窗预览。
 * 数据和顶栏的「本对话的文件」是同一份（conversationFiles.ts，换对话、一轮跑完时刷新）。
 */
const { t } = useI18n()

const groups = computed(() =>
  [
    { key: 'outputs', title: t('convFiles.outputs'), items: outputFiles.value },
    { key: 'uploads', title: t('convFiles.uploads'), items: uploadedFiles.value },
  ].filter((g) => g.items.length > 0),
)

function view(group: { title: string; items: LibraryItem[] }, item: LibraryItem) {
  convFiles.viewing = { title: group.title, items: [...group.items], id: item.id }
}
</script>

<template>
  <aside class="outputs">
    <p v-if="!groups.length" class="empty">{{ t('ui.right.noOutputs') }}</p>
    <section v-for="g in groups" :key="g.key" class="group">
      <header>
        <h3>{{ g.title }}</h3>
        <button v-if="g.key === 'outputs' && g.items.length > 1" type="button" class="all" @click="download(g.items.map((i) => i.id))">
          <Download :size="13" /> {{ t('convFiles.downloadAll') }}
        </button>
      </header>
      <button v-for="item in g.items" :key="item.id" type="button" class="row" :class="{ gone: !item.exists }" :title="item.name" @click="view(g, item)">
        <component :is="kindIcon[item.kind]" :size="16" class="kind" />
        <span class="name">{{ item.name }}</span>
        <span class="ext">{{ extLabel(item) }}</span>
      </button>
    </section>
  </aside>
</template>

<style scoped>
.outputs {
  width: 320px;
  overflow-y: auto;
  padding: 10px;
  background: var(--loom);
  font-size: var(--t-sm);
}
.empty {
  margin: 8px 4px;
  color: var(--ink-faint);
  line-height: 1.6;
}
.group + .group {
  margin-top: 12px;
}
header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin: 0 4px 4px;
}
h3 {
  margin: 0;
  color: var(--ink-faint);
  font-size: var(--t-xs);
  font-weight: 600;
}
.all {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  color: var(--indigo);
  font-size: var(--t-xs);
}
.row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 6px;
  border-radius: var(--r-sm);
  text-align: left;
}
.row:hover {
  background: var(--cloth-sunk);
}
.row.gone {
  opacity: 0.5;
}
.kind {
  flex: none;
  color: var(--ink-soft);
}
.name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  white-space: nowrap;
  text-overflow: ellipsis;
}
.ext {
  flex: none;
  color: var(--ink-faint);
  font-size: var(--t-xs);
}
</style>
