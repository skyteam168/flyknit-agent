/**
 * 起后台 worker（代码编辑器、PDF 预览用）。
 *
 * Mac 版的界面走 app:// 自定义协议（WKWebView），直接 new Worker('app://…') 起不来，编辑器就一片空白。
 * 所以先把脚本取回来，用 blob: 地址起（Windows 的 WebView2 也认）；取不回来再按原地址试一次。
 * worker 脚本是打包好的单个文件（vite worker.format = 'es'，没有相对路径的 import），换成 blob: 地址不影响。
 */
const cache = new Map<string, Promise<string>>()

/** 先取回脚本，返回能同步起 worker 的函数（Monaco 的 getWorker 必须同步返回） */
export async function prepareWorker(url: string): Promise<() => Worker> {
  let blobUrl: string | null = null
  try {
    if (!cache.has(url)) {
      cache.set(url, fetch(url).then(async (r) => {
        if (!r.ok) throw new Error(String(r.status))
        return URL.createObjectURL(new Blob([await r.text()], { type: 'text/javascript' }))
      }))
    }
    blobUrl = await cache.get(url)!
  } catch {
    cache.delete(url)
  }
  return () => {
    if (blobUrl) {
      try {
        return new Worker(blobUrl, { type: 'module' })
      } catch {
        /* 退回原地址 */
      }
    }
    return new Worker(url, { type: 'module' })
  }
}
