// Mac 版（Photino / WKWebView）没有 window.chrome.webview，宿主通道是 window.external.sendMessage / receiveMessage，
// 收发的都是字符串。这里把它包成和 WebView2 一样的样子，bridge.ts、login/host.ts 不用分两套。
// 必须是入口文件里的第一个 import：bridge.ts、login/host.ts 在模块加载时就去找 chrome.webview。
// Windows 的 WebView2 里已经有 chrome.webview，这里什么也不做。

interface PhotinoExternal {
  sendMessage(message: string): void
  receiveMessage(handler: (message: string) => void): void
}

const external = (window as unknown as { external?: Partial<PhotinoExternal> }).external
// 通道口令：宿主每次启动随机生成，放在页面地址的 fk 参数里（见 Core 的 HostChannel.cs）。
// WKWebView 里预览用的沙箱 iframe 也能往宿主发消息，宿主只认带口令的。读到就从地址栏抹掉，
// 存进 sessionStorage 给页面刷新用（沙箱 iframe 是不透明源，读不到这里的地址和存储）
function channelToken(): string {
  const params = new URLSearchParams(location.search)
  const fromUrl = params.get('fk')
  if (fromUrl) {
    try {
      sessionStorage.setItem('flyknit.fk', fromUrl)
    } catch {
      // 存不了就只能用这一次
    }
    params.delete('fk')
    const query = params.toString()
    history.replaceState(history.state, '', location.pathname + (query ? `?${query}` : '') + location.hash)
    return fromUrl
  }
  try {
    return sessionStorage.getItem('flyknit.fk') ?? ''
  } catch {
    return ''
  }
}

if (!window.chrome?.webview && typeof external?.sendMessage === 'function' && typeof external.receiveMessage === 'function') {
  const photino = external as PhotinoExternal
  const token = channelToken()
  const send = (message: unknown) => photino.sendMessage(`${token}\n${JSON.stringify(message)}`)
  const listeners: ((e: { data: unknown }) => void)[] = []
  photino.receiveMessage((message) => {
    for (const l of listeners) l({ data: message })
  })
  const webview: WebView2Bridge = {
    postMessage: send,
    // WKWebView 拿不到拖进来的文件在磁盘上的路径：报上名字和大小，宿主从原生层刚记下的拖入路径里对回来（见 Mac/MacDrops.cs）。
    // 只报这两项，页面造不出别的路径
    postMessageWithAdditionalObjects: (message, files) =>
      send({
        ...(message as object),
        __files: Array.from(files as ArrayLike<File>).map((f) => ({ name: f.name, size: f.size })),
      }),
    addEventListener: (_type, listener) => {
      listeners.push(listener)
    },
  }
  window.chrome = { ...(window.chrome ?? {}), webview }
  document.documentElement.dataset.host = 'mac'
}

export {}
