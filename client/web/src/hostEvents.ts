/**
 * 宿主事件：宿主推来的 chat.* / tool.* / approval.* / app.* 等事件落到界面状态上（从 store.ts 拆出来，行为不变）。
 * 功能模块订阅的事件（按前缀）先交给模块自己处理，见 store.ts 的 registerFeature。
 */
import {
  type ConversationState,
  TERMINAL_MAX_CHARS,
  autoPreviewSuppressors,
  convState,
  errorText,
  features,
  finishSpeech,
  handleShellRequest,
  isFinal,
  loadChanges,
  loadExperts,
  loadGroups,
  loadSchedules,
  loadSkills,
  newConversation,
  onExpertEvent,
  openConversation,
  openPreview,
  refreshList,
  refreshRunsSoon,
  refreshUsage,
  reloadMessages,
  restoreSubtasks,
  showDocument,
  sideItem,
  state,
  subtaskOf,
  terminalRun,
  toast,
  translateText,
  upsertTerminalRun,
} from './store'
import type { HostEvent } from './types'
import { i18n } from './i18n'
import { bridge } from './bridge'
/**
 * 这一轮整理过上下文（裁剪 / 去掉旧资料 / 压缩）：在这一轮下面留一句，员工知道对话再长也有人在管。
 * 只留最新的一句（同一轮里整理几次不刷屏），下一轮开始时和别的提示一起清掉。
 */
const contextNotice = new WeakMap<ConversationState, string>()
function setContextNotice(s: ConversationState, text: string) {
  const old = contextNotice.get(s)
  if (old) s.notices = s.notices.filter((x) => x !== old)
  contextNotice.set(s, text)
  s.notices.push(text)
}
/** 中文、越南语按「万」，英语按 K：两种都给，各语言的文案挑自己用的 */
function sizes(before: number, after: number) {
  const wan = (n: number) => (n / 10_000).toFixed(1)
  const k = (n: number) => `${Math.round(n / 1000)}K`
  return { before: wan(before), after: wan(after), beforeK: k(before), afterK: k(after) }
}

/** 压缩已经做完、进度条还停在 100% 的：下一步开始时收掉（正常情况 1.2 秒后自己消失） */
function clearDoneCompacting(conversationId: string) {
  if (state.compacting[conversationId]?.phase === 'done') delete state.compacting[conversationId]
}

/**
 * 不是从界面发起的运行（定时任务「立即运行」、宿主让打开的对话、后台指令）：
 * 收到第一段输出时补上「运行中」，这样草稿能显示出来，也能点停止。
 */
export function markRunning(conversationId: string): ConversationState {
  const s = convState(conversationId)
  if (!s.busy) {
    s.busy = true
    s.notice = null
    s.notices = []
  }
  return s
}

/** 一轮结束（正常结束或出错）：还在跑、还在等确认的工具卡片都算失败，收起压缩进度，刷新列表和用量 */
function finishRun(s: ConversationState, conversationId: string) {
  s.busy = false
  s.stopping = false
  s.paused = false
  s.batch = undefined
  for (const f of features) f.onRunFinished?.(conversationId)
  void loadChanges(conversationId)
  s.draft = null
  for (const t of Object.values(s.tools)) if (t.state === 'waiting' || t.state === 'running') t.state = 'failed'
  // 专家的结束事件没收到（宿主那边出错、事件丢了）：向宿主要一次最终状态，卡片不要一直转圈
  if (Object.values(s.subtasks).some((x) => !isFinal(x.status))) void restoreSubtasks(conversationId)
  delete state.compacting[conversationId]
  void refreshList()
  void refreshUsage()
}

export function onHostEvent(e: HostEvent) {
  handleHostEvent(e)
  // 旁听的模块：底座处理完再看（拿到的是更新后的状态）
  for (const f of features) {
    if (!f.observe) continue
    try {
      f.observe(e)
    } catch (err) {
      console.error(`功能模块 ${f.id} 旁听事件出错`, err)
    }
  }
}

function handleHostEvent(e: HostEvent) {
  // 功能模块订阅的事件（按类型前缀）交给模块自己处理
  for (const f of features) {
    if (f.eventPrefix && f.onEvent && e.type.startsWith(f.eventPrefix)) {
      f.onEvent(e)
      return
    }
  }
  switch (e.type) {
    case 'chat.delta': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.content += e.text
      break
    }
    case 'chat.reasoning': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.reasoning += e.text
      break
    }
    case 'chat.sources': {
      const s = markRunning(e.conversationId)
      s.draft ??= { content: '', reasoning: '' }
      s.draft.sources = e.sources
      break
    }
    case 'chat.message': {
      // 用户的话由宿主推来：插话交给 AI 了，或者排队的话接着发了（这时新的一轮开始）
      const s = e.message.role === 'user' ? markRunning(e.conversationId) : convState(e.conversationId)
      if (e.message.role === 'user' && s.messages.some((m) => m.id === e.message.id)) break
      if (e.message.role === 'user') s.inputs = s.inputs.filter((x) => x.id !== e.message.id)
      if (e.message.role === 'assistant' && s.draft?.sources?.length && !e.message.sources?.length) {
        e.message.sources = s.draft.sources
      }
      s.messages.push(e.message)
      if (e.message.role === 'assistant') s.draft = { content: '', reasoning: '' }
      break
    }
    case 'tool.started':
      clearDoneCompacting(e.conversationId)
      markRunning(e.conversationId).tools[e.callId] = {
        callId: e.callId,
        name: e.name,
        summary: e.summary,
        args: e.args,
        risk: e.risk,
        state: e.risk === 'blocked' ? 'blocked' : 'running',
      }
      break
    case 'tool.confirm': {
      // 要员工确认了：压缩进度条不能还挡在那里（定时器被拖慢时也不会留着）
      clearDoneCompacting(e.conversationId)
      const s = markRunning(e.conversationId)
      let t = s.tools[e.callId]
      // tool.started 丢失时仍要挂上确认，否则 AgentLoop 卡在 ConfirmAsync、界面只转圈无确认条
      // （手机远程会话、专家子任务都可能出现）
      if (!t) {
        const step = e.actor?.kind === 'expert' ? subtaskOf(s, e.actor.subtaskId)?.step : null
        t = s.tools[e.callId] = {
          callId: e.callId,
          name: step?.name ?? '',
          summary: step?.summary ?? '',
          risk: 'confirm',
          state: 'waiting',
          actor: e.actor,
        }
      }
      t.state = 'waiting'
      // 派遣时的一次授权挂在主助手那次 ask_expert 上：不把它标成专家自己的调用
      if (e.actor && !e.bundle) t.actor = e.actor
      t.confirm = {
        requestId: e.requestId,
        reason: e.reason,
        rationale: e.rationale,
        rememberable: e.rememberable ?? false,
        ruleDisplay: e.ruleDisplay,
        effect: e.effect ?? 'unknown',
        actor: e.actor,
        bundle: e.bundle,
      }
      break
    }
    case 'tool.confirmBatch':
      markRunning(e.conversationId).batch = { requestId: e.requestId, rationale: e.rationale, items: e.items }
      break
    case 'tool.confirmBatchResolved': {
      // 在系统通知里回答了，或者任务停了
      const s = convState(e.conversationId)
      if (s.batch?.requestId === e.requestId) s.batch = undefined
      break
    }
    case 'expert.started':
    case 'expert.step':
    case 'expert.finished':
      onExpertEvent(e)
      break
    case 'tool.finished': {
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        t.output = e.output
        t.confirm = undefined
        t.remembered = e.decision === 'remembered'
        t.reviewed = e.decision === 'reviewed'
        t.state =
          e.decision === 'blocked' ? 'blocked' : e.decision === 'rejected' ? 'rejected' : e.ok ? 'done' : 'failed'
      }
      break
    }
    case 'plan.updated':
      convState(e.conversationId).plan = e.plan
      break
    case 'chat.done': {
      const s = convState(e.conversationId)
      if (e.stopReason === 'Cancelled') s.notice = { kind: 'stopped' }
      else if (e.stopReason === 'Failed') s.notice = { kind: 'failed' }
      else if (e.stopReason === 'MaxSteps') s.notice = { kind: 'maxSteps' }
      else if (e.stopReason === 'TooManyFailures') s.notice = { kind: 'tooManyFailures' }
      else if (e.stopReason === 'Stuck') s.notice = { kind: 'stuck' }
      else if (e.stopReason === 'Budget' && e.budgetByTokens)
        // token 到了上限：说清用了多少、上限多少（单位万），而不是笼统的「用量太大」
        // 说清是哪个上限卡住的：这个任务的总额度、团队任务的上限、还是单次上限（开没开长任务说法不同）
        s.notice = {
          kind:
            e.budgetSource === 'task' ? 'budgetTask'
            : e.budgetSource === 'team' ? 'budgetTeam'
            : e.longMode ? 'budgetTokensLong'
            : 'budgetTokens',
          used: Math.round((e.budgetTokens ?? 0) / 10_000),
          limit: Math.round((e.budgetLimit ?? 0) / 10_000),
        }
      else if (e.stopReason === 'Budget') s.notice = { kind: 'budget' }
      if (e.modelName && state.app) state.app.modelName = e.modelName
      finishRun(s, e.conversationId)
      break
    }
    case 'chat.error': {
      const s = convState(e.conversationId)
      s.notice = { kind: 'error', text: errorText(e.message) }
      finishRun(s, e.conversationId)
      break
    }
    case 'conversation.updated': {
      const i = state.conversations.findIndex((c) => c.id === e.conversation.id)
      if (i >= 0) state.conversations[i] = e.conversation
      else state.conversations.unshift(e.conversation)
      break
    }
    case 'library.changed':
      window.dispatchEvent(new CustomEvent('flyknit:library-changed'))
      break
    case 'files.added':
      state.pending.push(...e.attachments)
      break
    case 'screenshot.taken':
      // 截图提问：开一个新对话，截图作为附件，员工接着打字问
      newConversation()
      state.pending = [e.attachment]
      window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
      break
    case 'shell.request':
      void handleShellRequest(e)
      break
    case 'update.state':
      state.update = { stage: e.stage, version: e.version, notes: e.notes, progress: e.progress, message: e.message }
      break
    case 'app.status':
      if (state.app) {
        state.app.connected = e.connected
        state.app.serverMessage = e.serverMessage
        if (e.modelName) state.app.modelName = e.modelName
        if (e.department !== undefined) state.app.department = e.department
        if (e.owner !== undefined) state.app.owner = e.owner
        // IT 改了安全中心配置后跟着变，不用重启
        if (e.sandboxed !== undefined) state.app.sandboxed = e.sandboxed
        if (e.notifications !== undefined) state.app.notifications = e.notifications
        if (e.notificationSound !== undefined) state.app.notificationSound = e.notificationSound
        if (e.soundEvents !== undefined) state.app.soundEvents = e.soundEvents
        if (e.notificationsLocked !== undefined) state.app.notificationsLocked = e.notificationsLocked
        if (e.soundLocked !== undefined) state.app.soundLocked = e.soundLocked
        if (e.keepAwakeAllowed !== undefined) state.app.keepAwakeAllowed = e.keepAwakeAllowed
        if (e.keepScreenAllowed !== undefined) state.app.keepScreenAllowed = e.keepScreenAllowed
        if (e.contextDetails !== undefined) state.app.contextDetails = e.contextDetails
        if (e.longTasks !== undefined) state.app.longTasks = e.longTasks
        if (e.routerSplit !== undefined) state.app.routerSplit = e.routerSplit
        if (e.teams !== undefined) state.app.teams = e.teams
        if (e.teamCreate !== undefined) state.app.teamCreate = e.teamCreate
        if (e.teamMaxMembers !== undefined) state.app.teamMaxMembers = e.teamMaxMembers
        if (e.developerTools !== undefined) state.app.developerTools = e.developerTools
        if (e.sandboxTasks !== undefined) state.app.sandboxTasks = e.sandboxTasks
        if (e.webSearchEnabled !== undefined) state.app.webSearchEnabled = e.webSearchEnabled
        if (e.deepThinking !== undefined) state.app.deepThinking = e.deepThinking
        if (e.webSearch !== undefined) state.app.webSearch = e.webSearch
        for (const f of features) f.onAppChanged?.()
      }
      break
    case 'tool.ask': {
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        t.state = 'waiting'
        t.ask = { requestId: e.requestId, questions: e.questions ?? [] }
      }
      break
    }
    case 'tool.askResolved': {
      // 回答了、跳过了、任务被停了或等太久：卡片收起来
      const t = convState(e.conversationId).tools[e.callId]
      if (t?.ask || (t && t.state === 'waiting' && !t.confirm)) {
        t.ask = undefined
        if (t.state === 'waiting') t.state = 'running'
      }
      break
    }
    case 'tool.confirmResolved': {
      // 在系统通知里确认或拒绝
      const t = convState(e.conversationId).tools[e.callId]
      if (t) {
        const bundle = !!t.confirm?.bundle
        t.confirm = undefined
        t.state = e.choice === 'reject' && !bundle ? 'rejected' : 'running'
      }
      break
    }
    case 'sidechat.delta': {
      const item = sideItem(e.requestId)
      if (item) item.content += e.text
      break
    }
    case 'sidechat.done': {
      const item = sideItem(e.requestId)
      if (item) {
        if (!item.content && e.content) item.content = e.content
        item.status = 'done'
      }
      break
    }
    case 'sidechat.error': {
      const item = sideItem(e.requestId)
      if (item) {
        item.status = 'error'
        item.content = item.content ? `${item.content}\n\n（${e.message}）` : e.message
      }
      break
    }
    case 'browser.state':
      state.browser = { active: e.active, url: e.url, title: e.title, action: e.action ?? '', shot: e.shot ?? state.browser.shot }
      if (e.active && !state.rightClosed) state.rightTab = 'browser'
      break
    case 'document.changed':
      showDocument(e.conversationId, e.path)
      break
    case 'terminal.started':
      upsertTerminalRun(e.run)
      // 后台命令（开发服务器之类）一启动就切到终端，员工看得到、能随时停；普通命令只在终端标签里多一条
      if (e.run.background && e.run.conversationId === state.currentId && !state.rightClosed) state.rightTab = 'terminal'
      break
    case 'terminal.output': {
      const run = terminalRun(e.conversationId, e.runId)
      if (run) {
        const out = (run.output ?? '') + e.text
        run.output = out.length > TERMINAL_MAX_CHARS ? out.slice(out.length - TERMINAL_MAX_CHARS) : out
      }
      break
    }
    case 'terminal.ended':
      upsertTerminalRun(e.run)
      break
    case 'runs.changed':
      refreshRunsSoon()
      break
    case 'chat.paused':
      convState(e.conversationId).paused = e.paused
      break
    case 'group.updated':
      // 拆开的几件事有进展：原对话的汇总卡、侧栏（新开的子对话）跟着刷新；全部结束时汇总写进了原对话，重读消息
      void loadGroups(e.conversationId)
      if (e.finished) void reloadMessages(e.conversationId)
      void refreshList()
      refreshRunsSoon()
      break
    case 'task.watchdog':
      // 看门狗提醒 / 停下了一个任务：任务中心跟着刷新
      refreshRunsSoon()
      break
    case 'pr.updated': {
      const list = state.prs[e.conversationId] ?? []
      const i = list.findIndex((w) => w.id === e.watch.id)
      if (i >= 0) list.splice(i, 1, e.watch)
      else list.unshift(e.watch)
      state.prs[e.conversationId] = list
      break
    }
    case 'sandbox.state': {
      const prev = state.sandbox[e.conversationId]
      state.sandbox[e.conversationId] = { ...prev, ...e, on: e.state !== 'off' }
      break
    }
    case 'chat.pending':
      convState(e.conversationId).inputs = e.items
      break
    case 'chat.notice': {
      const s = convState(e.conversationId)
      if (!s.notices.includes(e.text)) s.notices.push(e.text)
      break
    }
    case 'speech.tick': {
      if (state.speech.phase === 'recording') {
        // 响度取较大值再缓慢回落，不然竖条会抖得很难看
        const level = Math.max(e.level, state.speech.level * 0.72)
        state.speech = { phase: 'recording', level, elapsedMs: e.elapsedMs, maxMs: e.maxMs }
      }
      break
    }
    case 'speech.autoStop':
      // 录满上限，自动收尾去识别
      void finishSpeech()
      break
    case 'chat.trace': {
      // 链路要整轮跑完才齐，而回答是边生成边推上来的，所以这里补挂到对应那条回答上
      const s = convState(e.conversationId)
      const target =
        s.messages.find((m) => m.id === e.messageId) ??
        [...s.messages].reverse().find((m) => m.role === 'assistant')
      if (target) target.trace = e.trace
      break
    }
    case 'files.produced': {
      // 产出文件挂到当前这条回答上；第一个能预览的自动在右侧打开
      const s = convState(e.conversationId)
      const last = [...s.messages].reverse().find((m) => m.role === 'assistant')
      if (last) last.outputs = [...(last.outputs ?? []), ...e.files]
      if (state.autoPreview && e.conversationId === state.currentId && !state.preview && !autoPreviewSuppressors.some((f) => f())) {
        // Markdown 文稿由文档画布打开（document.changed），这里不再另开一份只读预览
        const first = e.files.find((f) => f.previewable && f.exists && !/\.(md|markdown)$/i.test(f.path))
        if (first) void openPreview(first)
      }
      break
    }
    case 'context.compacting': {
      const id = e.conversationId
      state.compacting[id] = { percent: e.phase === 'done' ? 100 : e.percent, phase: e.phase, messages: e.messages }
      if (e.phase === 'done') {
        // 进度条跑到 100% 停一下再消失，不然一闪而过看不清
        setTimeout(() => {
          if (state.compacting[id]?.phase === 'done') delete state.compacting[id]
        }, 1200)
      }
      break
    }
    case 'context.usage':
      state.contextUsage[e.conversationId] = e.usage
      break
    case 'context.compacted': {
      const c = state.conversations.find((x) => x.id === e.conversationId)
      if (c) c.summaryUpto = e.uptoMessageId
      if (e.conversationId === state.currentId) toast(i18n.global.t('ui.context.compacted'))
      setContextNotice(convState(e.conversationId), i18n.global.t('ui.context.compactedNote', sizes(e.tokensBefore, e.tokensAfter)))
      break
    }
    case 'context.trimmed': {
      const text = e.kind === 'earlier_runs'
        ? i18n.global.t('ui.context.trimmedEarlier', { n: e.count })
        : i18n.global.t('ui.context.trimmedTools', { n: e.count, ...sizes(e.tokensBefore, e.tokensAfter) })
      setContextNotice(convState(e.conversationId), text)
      break
    }
    case 'memory.learned': {
      const n = e.items.length
      if (e.skill) toast(i18n.global.t('ui.memory.learnedSkill', { name: e.skill }))
      else if (n > 0) toast(i18n.global.t('ui.memory.learned', { n }))
      break
    }
    case 'app.openConversation':
      void (async () => {
        if (!state.conversations.some((c) => c.id === e.conversationId)) await refreshList()
        await openConversation(e.conversationId, { restoreView: true })
      })()
      break
    case 'window.state':
      state.maximized = e.maximized
      if (e.fullscreen !== undefined) state.fullscreen = e.fullscreen
      break
    case 'mcp.changed': {
      // 只换那一张卡片：连接、断开、要登录
      const i = state.mcp.findIndex((v) => v.id === e.id)
      if (e.vendor && i >= 0) state.mcp[i] = e.vendor
      else if (e.vendor) state.mcp.push(e.vendor)
      else if (i >= 0) state.mcp.splice(i, 1)
      break
    }
    case 'experts.changed':
      // 管理员发布、下线了专家
      void loadExperts()
      break
    case 'skills.changed':
      // 技能目录被安装、卸载或手动改动，重新注册后刷新界面
      void loadSkills()
      break
    case 'schedules.changed':
      // 定时任务到点运行、状态变化
      if (state.view === 'schedules') void loadSchedules()
      break
    case 'app.focusInput':
      window.dispatchEvent(new CustomEvent('flyknit:focus-input'))
      break
    case 'app.openSettings':
      // 托盘菜单点了「设置」
      state.settingsOpen = true
      break
    case 'app.translate':
      // 划词翻译浮窗里点了「在主窗口继续」
      void translateText(e.text, e.from, e.to)
      break
  }
}
