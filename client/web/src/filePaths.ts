/**
 * 对话里提到的文件路径（AI 回答里的 `C:\报表\6月.xlsx`、`src/app.ts`）：认出来，点一下在右侧面板打开。
 * 只认「像文件」的：有常见扩展名、没有空白、不是网址；宁可少认，不把 `v1.2`、`foo.bar()` 当成文件。
 */
const FileExt = new Set([
  // 文档、表格、图片、网页（和预览能看的一致）
  'md', 'markdown', 'txt', 'csv', 'tsv', 'json', 'log', 'xlsx', 'xls', 'xlsm', 'docx', 'doc', 'pptx', 'ppt', 'pdf',
  'png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'svg', 'html', 'htm', 'xml', 'yaml', 'yml', 'toml', 'ini', 'cfg', 'conf',
  'zip', 'key', 'pages', 'numbers', 'mmd', 'dot', 'puml',
  // 代码
  'ts', 'tsx', 'js', 'jsx', 'mjs', 'cjs', 'vue', 'css', 'scss', 'less', 'py', 'cs', 'csproj', 'sln', 'xaml', 'java', 'kt',
  'go', 'rs', 'rb', 'php', 'c', 'h', 'cpp', 'hpp', 'swift', 'sql', 'sh', 'bat', 'cmd', 'ps1', 'psm1', 'r', 'lua', 'dart',
])

/** 认出路径：返回原样的路径，认不出返回 null */
export function filePathIn(text: string): string | null {
  const s = text.trim()
  if (!s || s.length > 260 || /\s/.test(s) && !/^[A-Za-z]:\\/.test(s)) return null
  if (/^[a-z][a-z0-9+.-]*:\/\//i.test(s) || /[<>"|*?()]/.test(s)) return null
  // 带行号的写法：src/app.ts:42
  const bare = s.replace(/:\d+(?::\d+)?$/, '')
  const ext = /\.([A-Za-z0-9]{1,8})$/.exec(bare)?.[1]?.toLowerCase()
  if (!ext || !FileExt.has(ext)) return null
  // 只有文件名、没有目录的（report.xlsx）也认：相对工作区
  return bare
}

/** 绝对路径？（Windows 盘符 / 网络路径 / macOS、Linux 根路径 / ~） */
export function isAbsolutePath(p: string): boolean {
  return /^[A-Za-z]:[\\/]/.test(p) || p.startsWith('\\\\') || p.startsWith('/') || p.startsWith('~/')
}

/** 相对路径按工作区补全；没有工作区就认不出来 */
export function resolvePath(p: string, workspace: string | null | undefined): string | null {
  if (isAbsolutePath(p)) return p
  if (!workspace) return null
  const sep = workspace.includes('\\') ? '\\' : '/'
  const rel = p.replace(/^\.[\\/]/, '').replace(/[\\/]/g, sep)
  return workspace.replace(/[\\/]+$/, '') + sep + rel
}
