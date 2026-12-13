<script setup lang="ts">
/**
 * 首页欢迎区右边的插画（企业版样式）：吉祥物抱着电脑，身后一圈光环，周围浮着文档卡片、图表卡片、完成对勾。
 * 全部用内联 SVG + CSS 变量画，跟着浅色 / 暗色主题变；纯装饰，读屏跳过。
 * 光环分前后两半：后半圈画在吉祥物后面，前半圈压在吉祥物前面，看起来是绕着它转。
 */
import KnitMark from '../../components/KnitMark.vue'
</script>

<template>
  <div class="hero-art" aria-hidden="true">
    <span class="glow" />
    <svg class="back" viewBox="0 0 380 230">
      <defs>
        <linearGradient id="ha-ring" x1="0" y1="0" x2="1" y2="0">
          <stop offset="0" class="ring-a" />
          <stop offset="0.5" class="ring-b" />
          <stop offset="1" class="ring-a" />
        </linearGradient>
        <linearGradient id="ha-card" x1="0" y1="0" x2="0" y2="1">
          <stop offset="0" class="card-a" />
          <stop offset="1" class="card-b" />
        </linearGradient>
      </defs>
      <!-- 光环后半圈 + 一道更细的外圈 -->
      <g transform="rotate(-9 200 168)">
        <path d="M 40 168 A 160 36 0 0 1 360 168" class="ring" stroke="url(#ha-ring)" />
        <path d="M 22 170 A 178 44 0 0 1 378 170" class="ring thin" stroke="url(#ha-ring)" />
      </g>
      <!-- 左边：文档卡片（后面还叠一张淡的） -->
      <g class="float f1">
        <rect x="18" y="38" width="66" height="54" rx="11" class="card ghost" />
        <rect x="34" y="56" width="74" height="60" rx="12" fill="url(#ha-card)" class="card" />
        <rect x="45" y="68" width="16" height="16" rx="5" class="accent" />
        <rect x="67" y="70" width="30" height="5" rx="2.5" class="line strong" />
        <rect x="67" y="80" width="22" height="4" rx="2" class="line" />
        <rect x="45" y="93" width="52" height="4" rx="2" class="line" />
        <rect x="45" y="102" width="38" height="4" rx="2" class="line" />
      </g>
      <!-- 右上：柱状图卡片 -->
      <g class="float f2">
        <rect x="282" y="10" width="78" height="62" rx="12" fill="url(#ha-card)" class="card" />
        <rect x="294" y="22" width="26" height="4" rx="2" class="line strong" />
        <rect x="296" y="50" width="8" height="12" rx="2" class="bar b1" />
        <rect x="309" y="42" width="8" height="20" rx="2" class="bar b2" />
        <rect x="322" y="46" width="8" height="16" rx="2" class="bar b1" />
        <rect x="335" y="34" width="8" height="28" rx="2" class="bar b3" />
        <path d="M 298 44 L 313 36 L 326 40 L 341 28" class="trend" />
      </g>
      <!-- 右下：完成对勾 -->
      <g class="float f3">
        <rect x="296" y="104" width="46" height="46" rx="13" fill="url(#ha-card)" class="card" />
        <circle cx="319" cy="127" r="13" class="ok" />
        <path d="M 313 127.5 L 317.5 132 L 325.5 122.5" class="tick" />
      </g>
      <!-- 零星的小光点 -->
      <circle cx="120" cy="30" r="3" class="spark" />
      <circle cx="262" cy="96" r="2.5" class="spark" />
      <circle cx="96" cy="150" r="2" class="spark" />
    </svg>
    <span class="mascot"><KnitMark :size="168" /></span>
    <!-- 光环前半圈：压在吉祥物前面 -->
    <svg class="front" viewBox="0 0 380 230">
      <g transform="rotate(-9 200 168)">
        <path d="M 40 168 A 160 36 0 0 0 360 168" class="ring" stroke="url(#ha-ring)" />
      </g>
    </svg>
  </div>
</template>

<style scoped>
.hero-art {
  position: relative;
  width: 380px;
  height: 230px;
  flex: none;
  pointer-events: none;
}
.glow {
  position: absolute;
  left: 50%;
  top: 46%;
  width: 300px;
  height: 220px;
  border-radius: 50%;
  transform: translate(-46%, -50%);
  background: radial-gradient(closest-side, color-mix(in srgb, var(--cloth) 80%, transparent), color-mix(in srgb, var(--cloth) 0%, transparent));
}
svg {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  overflow: visible;
}
.mascot {
  position: absolute;
  left: 50%;
  top: 4px;
  transform: translateX(-44%);
  filter: drop-shadow(0 16px 22px color-mix(in srgb, var(--indigo) 32%, transparent));
  animation: bob 5s ease-in-out infinite;
}
.ring {
  fill: none;
  stroke-width: 7;
  stroke-linecap: round;
  opacity: 0.95;
  /* 发光的蓝色轨道：外面一圈淡蓝光晕 */
  filter: drop-shadow(0 0 6px color-mix(in srgb, var(--indigo) 45%, transparent));
}
.ring.thin {
  stroke-width: 1.5;
  opacity: 0.7;
  filter: none;
}
.ring-a {
  stop-color: color-mix(in srgb, var(--indigo) 30%, transparent);
}
.ring-b {
  stop-color: color-mix(in srgb, var(--cloth) 55%, var(--indigo));
}
.card-a {
  stop-color: color-mix(in srgb, var(--cloth) 88%, transparent);
}
.card-b {
  stop-color: color-mix(in srgb, var(--cloth) 62%, var(--indigo) 6%);
}
.card {
  stroke: color-mix(in srgb, var(--indigo) 16%, transparent);
  stroke-width: 1;
  filter: drop-shadow(0 8px 14px color-mix(in srgb, var(--indigo) 18%, transparent));
}
.card.ghost {
  fill: color-mix(in srgb, var(--cloth) 45%, transparent);
  filter: none;
}
.accent {
  fill: color-mix(in srgb, var(--indigo) 70%, var(--cloth));
}
.line {
  fill: color-mix(in srgb, var(--indigo) 16%, transparent);
}
.line.strong {
  fill: color-mix(in srgb, var(--indigo) 34%, transparent);
}
.bar.b1 {
  fill: color-mix(in srgb, var(--indigo) 30%, transparent);
}
.bar.b2 {
  fill: color-mix(in srgb, var(--indigo) 50%, transparent);
}
.bar.b3 {
  fill: var(--indigo);
}
.trend {
  fill: none;
  stroke: color-mix(in srgb, var(--indigo) 60%, var(--cloth));
  stroke-width: 2;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.ok {
  fill: #19b36b;
}
.tick {
  fill: none;
  stroke: #fff;
  stroke-width: 2.6;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.spark {
  fill: color-mix(in srgb, var(--cloth) 90%, var(--indigo));
}
/* 卡片轻轻上下浮动，节奏错开 */
.float {
  transform-box: fill-box;
  animation: drift 6s ease-in-out infinite;
}
.f2 {
  animation-delay: -2s;
}
.f3 {
  animation-delay: -4s;
}
@keyframes drift {
  50% {
    transform: translateY(-5px);
  }
}
@keyframes bob {
  50% {
    transform: translateX(-44%) translateY(-4px);
  }
}
@media (prefers-reduced-motion: reduce) {
  .float,
  .mascot {
    animation: none;
  }
}
</style>
