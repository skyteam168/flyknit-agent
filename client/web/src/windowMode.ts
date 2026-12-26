/**
 * 这个界面是不是「拆出去的面板窗口」（task.md B5）：宿主打开面板窗口时地址带 panel=对话 ID。
 * 那个窗口只显示这个对话的右侧面板，和主窗口共用同一个宿主；不碰主窗口的东西（底色、当前对话、窗口拖动）。
 */
const q = new URLSearchParams(location.search)

export const panelWindow = q.get('panel')
export const panelWindowTab = q.get('tab')
export const panelWindowFile = q.get('file')
