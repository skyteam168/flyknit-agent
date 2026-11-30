<script setup lang="ts">
/** 分享的几个弹层（勾选消息、分享弹窗、只读查看）。App 里挂一次 */
import { watch } from 'vue'
import { state } from '../../store'
import SharePicker from './SharePicker.vue'
import ShareDialog from './ShareDialog.vue'
import ShareViewer from './ShareViewer.vue'
import SharePoster from './SharePoster.vue'
import { loadShareStatus, share } from './store'

// 宿主准备好（拿到 app 设置）再问服务端能不能分享；之后 IT 改了设置由 onAppChanged 再问
watch(
  () => !!state.app,
  (ready) => ready && !share.loaded && void loadShareStatus(),
  { immediate: true },
)
</script>

<template>
  <ShareViewer v-if="share.viewing" />
  <SharePicker v-if="share.picking" :key="share.picking.conversationId + (share.picking.shareId ?? '')" />
  <ShareDialog v-if="share.managing" :key="share.managing.id" />
  <SharePoster v-if="share.poster" :key="share.poster.conversationId" />
</template>
