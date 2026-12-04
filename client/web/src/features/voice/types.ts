/** 语音对话第二期的个人开关和 IT 允许情况（宿主 Core/Voice/VoiceFeature 的 voice.status / voice.prefs） */
export interface VoicePrefs {
  /** 员工打开了「喊唤醒词」 */
  wake: boolean
  /** 员工打开了「说话就能打断」 */
  bargeIn: boolean
  /** IT 允许唤醒词，而且这台电脑的员工端支持 */
  wakeAllowed: boolean
  /** 提示员工说哪句（你好小飞 / Hey Flyknit） */
  wakePhrase: string
  /** 唤醒词开不起来的原因（没装语音识别、系统不让用麦克风……） */
  wakeProblem: string
  /** 能分辨回声（录得到扬声器的声音） */
  bargeInSupported: boolean
  /** IT 允许说「确认」代替点按钮 */
  confirmAllowed: boolean
}
