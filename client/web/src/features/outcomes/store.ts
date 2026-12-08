/**
 * 效果排行（docs/run-outcomes.md）：员工点 👎 后，IT 打开了效果排行时在这条回答下面问一句「哪里不好」。
 * 选的原因和一句话报给服务端，后台按技能 / 专家 / 团队排出点踩原因。可以不填，不填也照样记一次 👎。
 */
import { reactive } from 'vue'
import { bridge } from '../../bridge'
import { registerFeature, toast } from '../../store'
import { i18n } from '../../i18n'

export const outcomes = reactive<{ askingFor: string | null; reasons: string[] }>({ askingFor: null, reasons: [] })

/** 点了 👎（或取消了）之后调。IT 没打开时什么都不显示。 */
export async function afterThumbsDown(messageId: string, nowDown: boolean) {
  if (!nowDown) {
    if (outcomes.askingFor === messageId) outcomes.askingFor = null
    return
  }
  const status = await bridge.outcomesStatus().catch(() => null)
  if (!status?.enabled) return
  outcomes.reasons = status.reasons
  outcomes.askingFor = messageId
  // 先记一次没有原因的 👎：员工不选就关掉也算
  void bridge.outcomesRate(messageId, -1, '', '').catch(() => {})
}

export async function sendReason(messageId: string, reason: string, comment: string) {
  outcomes.askingFor = null
  try {
    await bridge.outcomesRate(messageId, -1, reason, comment.trim())
    toast(i18n.global.t('ui.outcomes.sent'))
  } catch {
    /* 上报失败不打扰员工 */
  }
}

export function skipReason() {
  outcomes.askingFor = null
}

registerFeature({
  id: 'outcomes',
  // 下一轮跑完时收起没填完的选择（回答已经换了）
  onRunFinished() {
    outcomes.askingFor = null
  },
})
