<script setup lang="ts">
/**
 * 语音对话浮层（docs/voice-chat.md）：中间是「星尘」——五百多颗光点组成的球，
 * 听的时候随员工的声音起伏，思考时转快、变紫，念回答时随朗读起伏。下面是一排声波，跟着同一个音量起伏。
 * 不显示字幕：说的和念的都写进了对话，浮层只管「像打电话一样聊」。只留要员工看的字：确认、出错、正在做的那一步。
 * 要员工点确认时收成右下角的小球，让出对话里的确认卡片。
 * 第二期：能用嘴确认的那一步不收起，显示要做的事和「确认 / 取消」按钮；右上角齿轮里开关唤醒词、说话打断。
 */
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { X, Minimize2, Settings2 } from '@lucide/vue'
import { closeVoice, confirmByButton, currentStep, setVoicePrefs, tapOrb, voice, type VoicePhase } from './store'

const { t } = useI18n()

const canvas = ref<HTMLCanvasElement>()
const wave = ref<HTMLCanvasElement>()
const mini = ref<HTMLCanvasElement>()

type Rgb = [number, number, number]
const PAL: Record<VoicePhase, [Rgb, Rgb, Rgb]> = {
  idle: [[56, 189, 248], [79, 70, 229], [167, 243, 208]],
  listening: [[56, 189, 248], [99, 102, 241], [167, 243, 208]],
  thinking: [[168, 85, 247], [99, 102, 241], [244, 114, 182]],
  speaking: [[45, 212, 191], [56, 189, 248], [236, 253, 245]],
  confirm: [[251, 191, 36], [249, 115, 22], [254, 243, 199]],
}

// 球面上均匀分布的点（斐波那契球），第四个数是每颗点自己的起伏相位
const POINTS: [number, number, number, number][] = []
{
  const n = 520
  const g = Math.PI * (3 - Math.sqrt(5))
  for (let i = 0; i < n; i++) {
    const y = 1 - (2 * (i + 0.5)) / n
    const r = Math.sqrt(1 - y * y)
    const th = g * i
    const h = Math.sin(i * 12.9898) * 43758.5453
    POINTS.push([Math.cos(th) * r, y, Math.sin(th) * r, h - Math.floor(h)])
  }
}

let pal = PAL.idle.map((c) => c.slice()) as Rgb[]
let level = 0
let spin = 1
let angle = 0
let raf = 0
let last = performance.now()
const reduced = typeof matchMedia !== 'undefined' && matchMedia('(prefers-reduced-motion: reduce)').matches

const rgba = (c: number[], a: number) => `rgba(${c[0] | 0},${c[1] | 0},${c[2] | 0},${a})`

function fit(el: HTMLCanvasElement) {
  const d = Math.min(2, devicePixelRatio || 1)
  const w = el.clientWidth
  const h = el.clientHeight
  if (el.width !== Math.round(w * d) || el.height !== Math.round(h * d)) {
    el.width = Math.round(w * d)
    el.height = Math.round(h * d)
  }
  const ctx = el.getContext('2d')!
  ctx.setTransform(d, 0, 0, d, 0, 0)
  return { ctx, w, h }
}

function draw(el: HTMLCanvasElement, t: number, scale: number, small: boolean) {
  const { ctx, w, h } = fit(el)
  ctx.clearRect(0, 0, w, h)
  const cx = w / 2
  const cy = h / 2
  const thinking = voice.phase === 'thinking'
  const R = Math.min(w, h) * scale * (1 + 0.12 * level) * (thinking ? 0.9 + 0.03 * Math.sin(t * 3) : 1)
  // 背后的光晕
  // 外圈半径不超过画布：不然光晕在画布边上被切成一个方块
  const outer = Math.max(R * 0.7, Math.min(R * 2, Math.min(w, h) / 2))
  const g = ctx.createRadialGradient(cx, cy, R * 0.6, cx, cy, outer)
  g.addColorStop(0, rgba(pal[0], 0.2 + 0.3 * level))
  g.addColorStop(1, rgba(pal[0], 0))
  ctx.fillStyle = g
  ctx.fillRect(0, 0, w, h)
  // 光点：绕 Y 轴转、往前倾一点，越靠前越大越亮
  const ry = angle
  const rx = 0.45
  const cY = Math.cos(ry)
  const sY = Math.sin(ry)
  const cX = Math.cos(rx)
  const sX = Math.sin(rx)
  ctx.globalCompositeOperation = 'lighter'
  const step = small ? 3 : 1
  for (let i = 0; i < POINTS.length; i += step) {
    const p = POINTS[i]
    const x = p[0] * cY + p[2] * sY
    const z = -p[0] * sY + p[2] * cY
    const y = p[1] * cX - z * sX
    const z2 = p[1] * sX + z * cX
    const d = 1 + level * 0.35 * (0.5 + 0.5 * Math.sin(p[3] * 20 + t * 6))
    const k = (z2 + 1) / 2
    const mix = (y + 1) / 2
    const col = pal[0].map((v, j) => v + (pal[1][j] - v) * mix)
    ctx.fillStyle = rgba(col, 0.2 + 0.75 * k)
    ctx.beginPath()
    ctx.arc(cx + x * R * d, cy + y * R * d, (0.6 + 1.9 * k) * (small ? 0.8 : 1), 0, Math.PI * 2)
    ctx.fill()
  }
  ctx.globalCompositeOperation = 'source-over'
}

// 声波：左右对称的一排竖条，中间高两边低；每根有自己的起伏，没声音时收成一排小点
const BARS = 56
function drawWave(el: HTMLCanvasElement, t: number) {
  const { ctx, w, h } = fit(el)
  ctx.clearRect(0, 0, w, h)
  const cy = h / 2
  const gap = w / BARS
  const bw = Math.max(1.5, gap * 0.38)
  const quiet = voice.phase === 'idle' || voice.phase === 'confirm'
  for (let i = 0; i < BARS; i++) {
    const u = (i + 0.5) / BARS
    const env = Math.pow(Math.sin(Math.PI * u), 1.6)
    const jitter = reduced ? 0.6 : 0.55 + 0.45 * Math.sin(t * (5 + (i % 7)) + i * 1.3) * Math.sin(t * 2.3 + i * 0.7)
    const amp = quiet ? 0 : voice.phase === 'thinking' ? 0.12 + 0.06 * Math.sin(t * 3) : Math.min(1, Math.sqrt(level) * 1.3)
    const bh = Math.max(bw, h * 0.92 * env * amp * Math.abs(jitter))
    const col = pal[0].map((v, j) => v + (pal[2][j] - v) * env * 0.6)
    ctx.fillStyle = rgba(col, 0.35 + 0.6 * env)
    const x = i * gap + (gap - bw) / 2
    ctx.beginPath()
    ctx.roundRect(x, cy - bh / 2, bw, bh, bw / 2)
    ctx.fill()
  }
}

function frame(now: number) {
  const dt = Math.min(0.1, (now - last) / 1000)
  last = now
  const t = now / 1000
  const target = PAL[voice.phase]
  pal = pal.map((c, i) => c.map((v, j) => v + (target[i][j] - v) * 0.06)) as Rgb[]
  level += (voice.level - level) * 0.25
  spin += ((voice.phase === 'thinking' ? 3 : 1) - spin) * 0.05
  if (!reduced) angle += dt * 0.4 * spin
  if (voice.collapsed) {
    if (mini.value) draw(mini.value, t, 0.36, true)
  } else if (canvas.value) {
    draw(canvas.value, t, 0.3, false)
    if (wave.value) drawWave(wave.value, t)
  }
  raf = requestAnimationFrame(frame)
}

onMounted(() => {
  last = performance.now()
  raf = requestAnimationFrame(frame)
  window.addEventListener('keydown', onKey, true)
})
onBeforeUnmount(() => {
  cancelAnimationFrame(raf)
  window.removeEventListener('keydown', onKey, true)
})

function onKey(e: KeyboardEvent) {
  if (!voice.open || voice.collapsed) return
  if (e.key === 'Escape' && settingsOpen.value) {
    e.preventDefault()
    e.stopPropagation()
    settingsOpen.value = false
    return
  }
  if (e.key === 'Escape') {
    e.preventDefault()
    e.stopPropagation()
    void closeVoice()
  } else if (e.key === ' ' || e.key === 'Enter') {
    e.preventDefault()
    e.stopPropagation()
    tapOrb()
  }
}

const label = computed(() => t(`ui.voice.phase.${voice.confirm ? 'confirm' : voice.phase}`))
const settingsOpen = ref(false)
const prefs = computed(() => voice.prefs)
/** 齿轮里有东西可开才显示齿轮 */
const hasSettings = computed(() => !!prefs.value && (prefs.value.wakeAllowed || prefs.value.bargeInSupported))
function toggleWake() {
  const p = prefs.value
  if (p) void setVoicePrefs(!p.wake, p.bargeIn)
}
function toggleBargeIn() {
  const p = prefs.value
  if (p) void setVoicePrefs(p.wake, !p.bargeIn)
}
const hint = computed(() => {
  if (voice.confirm) return t('ui.voice.hint.confirm')
  switch (voice.phase) {
    case 'listening':
      return t('ui.voice.hint.listening')
    case 'speaking':
      return t('ui.voice.hint.speaking')
    case 'idle':
      return t('ui.voice.hint.idle')
    default:
      return t('ui.voice.hint.thinking')
  }
})
/** 念回答没用后台配的语音模型时说明原因（电脑自带的声音生硬，员工能拿这句去问 IT） */
const ttsNote = computed(() => {
  const src = voice.ttsLocal
  if (!src) return ''
  if (src.reason === 'notConfigured') return t('ui.voice.ttsLocal.notConfigured')
  if (src.reason === 'noVoice') return t('ui.voice.ttsLocal.noVoice', { lang: t(`ui.readAloud.lang.${src.lang}`) })
  return t('ui.voice.ttsLocal.failed', { message: src.message || '-' })
})

const orbButton = ref<HTMLButtonElement>()
watch(
  () => voice.collapsed,
  (c) => !c && nextTick(() => orbButton.value?.focus()),
)
onMounted(() => nextTick(() => orbButton.value?.focus()))
</script>

<template>
  <div v-if="!voice.collapsed" class="voice-ov" role="dialog" aria-modal="true" :aria-label="t('ui.voice.title')">
    <div class="top">
      <span class="status" :class="voice.phase"><i />{{ label }}</span>
      <span class="sp" />
      <div v-if="hasSettings" class="set-wrap">
        <button type="button" class="icon" :class="{ on: settingsOpen }" :title="t('ui.voice.settings')" :aria-expanded="settingsOpen" @click="settingsOpen = !settingsOpen">
          <Settings2 :size="18" />
        </button>
        <div v-if="settingsOpen && prefs" class="settings" role="group" :aria-label="t('ui.voice.settings')">
          <label v-if="prefs.wakeAllowed" class="row">
            <input type="checkbox" :checked="prefs.wake" @change="toggleWake()" />
            <span>
              <b>{{ t('ui.voice.wake') }}</b>
              <small>{{ t('ui.voice.wakeHint', { phrase: prefs.wakePhrase }) }}</small>
              <small v-if="prefs.wake && prefs.wakeProblem" class="warn">{{ prefs.wakeProblem }}</small>
            </span>
          </label>
          <label v-if="prefs.bargeInSupported" class="row">
            <input type="checkbox" :checked="prefs.bargeIn" @change="toggleBargeIn()" />
            <span>
              <b>{{ t('ui.voice.bargeIn') }}</b>
              <small>{{ t('ui.voice.bargeInHint') }}</small>
            </span>
          </label>
        </div>
      </div>
      <button type="button" class="icon" :title="t('ui.voice.collapse')" @click="voice.collapsed = true"><Minimize2 :size="18" /></button>
      <button type="button" class="icon" :title="t('ui.voice.close')" @click="closeVoice()"><X :size="20" /></button>
    </div>
    <button ref="orbButton" type="button" class="orb" :aria-label="hint" @click="tapOrb()">
      <canvas ref="canvas" />
    </button>
    <canvas ref="wave" class="wave" aria-hidden="true" />
    <div class="cap" aria-live="polite">
      <div v-if="voice.checking" class="a">{{ t('ui.voice.checking') }}</div>
      <div v-else-if="voice.error" class="err">{{ voice.error }}</div>
      <div v-else-if="voice.confirm" class="ask">
        <div class="what">{{ voice.confirm.label }}</div>
        <div class="detail" :title="voice.confirm.summary">{{ voice.confirm.summary }}</div>
        <div class="say">{{ t('ui.voice.confirmSay') }}</div>
        <div class="btns">
          <button type="button" class="ok" @click="confirmByButton(true)">{{ t('ui.voice.confirmYes') }}</button>
          <button type="button" class="no" @click="confirmByButton(false)">{{ t('ui.voice.confirmNo') }}</button>
        </div>
      </div>
      <div v-if="currentStep && voice.phase === 'thinking'" class="step">{{ currentStep }}…</div>
    </div>
    <div v-if="ttsNote" class="tts-note" :title="ttsNote">{{ ttsNote }}</div>
    <div class="foot">{{ hint }} · {{ t('ui.voice.escHint') }}</div>
  </div>
  <button v-else type="button" class="voice-mini" :class="voice.phase" :title="t(voice.phase === 'confirm' ? 'ui.voice.confirmHint' : 'ui.voice.expand')" @click="voice.collapsed = false">
    <canvas ref="mini" />
    <span>{{ voice.phase === 'confirm' ? t('ui.voice.confirmHint') : label }}</span>
  </button>
</template>

<style scoped>
.voice-ov {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: flex;
  flex-direction: column;
  align-items: center;
  background: radial-gradient(120% 90% at 50% 40%, #0b1226, #05070e);
  color: #e6ecff;
  animation: vo-in 0.28s ease-out;
}
@keyframes vo-in {
  from {
    opacity: 0;
    transform: scale(0.98);
  }
}
.top {
  display: flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  padding: 12px 14px;
}
.sp {
  flex: 1;
}
.icon {
  display: grid;
  place-items: center;
  width: 34px;
  height: 34px;
  border: 0;
  border-radius: 10px;
  background: transparent;
  color: #9fb0d6;
  cursor: pointer;
}
.icon:hover,
.icon.on {
  background: rgba(255, 255, 255, 0.08);
  color: #fff;
}
.set-wrap {
  position: relative;
}
.tts-note {
  max-width: min(560px, 90vw);
  margin: 0 auto;
  padding: 0 16px;
  font-size: calc(12px * var(--font-scale, 1));
  color: #94a3b8;
  text-align: center;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.settings {
  position: absolute;
  top: 40px;
  right: 0;
  z-index: 1;
  width: min(300px, calc(100vw - 32px));
  padding: 6px;
  border: 1px solid #2a3654;
  border-radius: 12px;
  background: #0f1830;
  box-shadow: 0 12px 32px rgba(0, 0, 0, 0.45);
}
.settings .row {
  display: flex;
  gap: 10px;
  align-items: flex-start;
  padding: 8px;
  border-radius: 8px;
  cursor: pointer;
}
.settings .row:hover {
  background: rgba(255, 255, 255, 0.05);
}
.settings input {
  margin-top: 3px;
  accent-color: #38bdf8;
}
.settings span {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.settings b {
  font-weight: 600;
  font-size: calc(13px * var(--font-scale, 1));
}
.settings small {
  color: #8ea0c8;
  font-size: calc(12px * var(--font-scale, 1));
  line-height: 1.45;
}
.settings small.warn {
  color: #fbbf24;
}
.cap .ask {
  margin-top: 8px;
}
.cap .what {
  display: inline-block;
  max-width: 100%;
  padding: 8px 14px;
  border: 1px solid rgba(251, 191, 36, 0.45);
  border-radius: 10px;
  color: #fde68a;
  font-size: calc(16px * var(--font-scale, 1));
  overflow-wrap: anywhere;
}
.cap .detail {
  max-width: 100%;
  margin-top: 6px;
  overflow: hidden;
  color: #64748b;
  font-size: calc(12px * var(--font-scale, 1));
  white-space: nowrap;
  text-overflow: ellipsis;
}
.cap .say {
  margin-top: 8px;
  color: #8ea0c8;
  font-size: calc(13px * var(--font-scale, 1));
}
.cap .btns {
  display: flex;
  justify-content: center;
  gap: 10px;
  margin-top: 12px;
}
.cap .btns button {
  min-width: 96px;
  padding: 8px 18px;
  border: 1px solid #2a3654;
  border-radius: 999px;
  background: transparent;
  color: #e6ecff;
  font-size: calc(14px * var(--font-scale, 1));
  cursor: pointer;
}
.cap .btns .ok {
  border-color: transparent;
  background: #f59e0b;
  color: #1f1300;
}
.cap .btns button:hover {
  filter: brightness(1.1);
}
.status {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  font-size: calc(13px * var(--font-scale, 1));
  color: #9fb0d6;
}
.status i {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: #38bdf8;
  box-shadow: 0 0 10px currentColor;
}
.status.thinking i {
  background: #a855f7;
}
.status.speaking i {
  background: #2dd4bf;
}
.status.confirm i {
  background: #fbbf24;
}
.status.idle i {
  background: #64748b;
}
.status.listening i {
  animation: vo-pulse 1.2s ease-in-out infinite;
}
@keyframes vo-pulse {
  50% {
    opacity: 0.35;
  }
}
.orb {
  flex: 1;
  width: 100%;
  min-height: 200px;
  padding: 0;
  border: 0;
  background: transparent;
  cursor: pointer;
}
.orb:focus-visible {
  outline: none;
}
.orb canvas {
  display: block;
  width: 100%;
  height: 100%;
}
.wave {
  display: block;
  width: min(360px, calc(100% - 64px));
  height: 64px;
  margin-bottom: 18px;
}
.cap {
  width: min(720px, calc(100% - 32px));
  min-height: 72px;
  text-align: center;
}
.cap .a {
  min-height: 32px;
  margin-top: 8px;
  font-size: calc(20px * var(--font-scale, 1));
  line-height: 1.5;
}
.cap .err {
  margin-top: 8px;
  color: #fca5a5;
  font-size: calc(15px * var(--font-scale, 1));
}
.cap .step {
  display: inline-block;
  margin-top: 10px;
  padding: 4px 12px;
  border: 1px solid #2a3654;
  border-radius: 999px;
  color: #9fb0d6;
  font-size: calc(13px * var(--font-scale, 1));
}
.foot {
  padding: 14px 16px 22px;
  color: #64748b;
  font-size: calc(12px * var(--font-scale, 1));
  text-align: center;
}
.voice-mini {
  position: fixed;
  top: 64px;
  right: 18px;
  z-index: 60;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 14px 6px 6px;
  border: 1px solid rgba(148, 163, 184, 0.3);
  border-radius: 999px;
  background: #0b1226;
  color: #e6ecff;
  font-size: calc(13px * var(--font-scale, 1));
  box-shadow: 0 8px 28px rgba(0, 0, 0, 0.35);
  cursor: pointer;
}
.voice-mini.confirm {
  border-color: rgba(251, 191, 36, 0.6);
}
.voice-mini canvas {
  width: 40px;
  height: 40px;
}
</style>
