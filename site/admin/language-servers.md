# 编码模式的语言服务（LSP）

开发部门在编码模式里写代码时，**语言服务**提供：跳到定义、查找引用、补全、悬停看类型、函数签名、重命名、报错波浪线。AI 也会用它检查自己改的代码（`code_diagnostics` 等工具）。

语言服务由 **IT 统一安装**，员工电脑上的客户端不会从网上下载。没装的语言，编辑器照常能用，只是没有这些功能。

## 前提

- 安全中心打开「**开发者工具**」（编码模式本身也要它）。
- 员工第一次在某个项目里用时，编辑器上方会问「**信任并启用**」：语言服务会运行项目里的部分代码（比如 TypeScript 插件、构建脚本），和 VS Code 的「信任此文件夹」一样，只在员工信任的项目里启动。

## 支持的语言和安装方法

| 语言 | 语言服务 | 安装（装在员工电脑上；统一装法见下面「客户端去哪找」） | 依赖 |
| --- | --- | --- | --- |
| TypeScript / JavaScript / React | typescript-language-server（TS 5 / 6）或 TypeScript 7 自带的 `tsc --lsp` | `npm i -g typescript typescript-language-server` | Node.js |
| Vue | @vue/language-server | `npm i -g typescript @vue/language-server` | Node.js |
| Python | pyright | `npm i -g pyright` | Node.js |
| Go | gopls | `go install golang.org/x/tools/gopls@latest` | Go |
| Java | Eclipse JDT Language Server（jdtls） | 下载 jdtls，把启动脚本 `jdtls` 放进 PATH | JDK 17+ |
| C# | csharp-ls | `dotnet tool install -g csharp-ls` | .NET SDK |

TypeScript 会优先用项目自己 `node_modules` 里的版本（和项目一致）；项目里没有时用和语言服务装在一起的那个。装了 TypeScript 7 时，如果 typescript-language-server 起不来，会自动改用 `tsc --lsp`。

## 客户端去哪找

按顺序找，找到第一个能用的：

1. IT 目录里 `lsp.json` 写的命令（见下）；
2. IT 目录本身，以及它的 `bin`、`node_modules/.bin`；
3. 系统 PATH（Windows 上比如 `npm i -g` 装到的 `%APPDATA%\npm`；Mac 上是员工终端里的 PATH，包括 Homebrew 的 `/opt/homebrew/bin`）。

IT 目录：

| 系统 | 位置 |
| --- | --- |
| Windows | `C:\ProgramData\FlyknitBuddy\lsp\` |
| Mac | `/Library/Application Support/FlyknitBuddy/lsp/` |

推荐统一装到 IT 目录：这两个位置只有管理员能改，员工和项目里的文件改不了启动命令。装在这里大多数情况下**不用写 lsp.json**。

Windows（管理员身份打开 PowerShell，电脑上先装好 Node.js、Go、.NET SDK）：

```powershell
$D = "C:\ProgramData\FlyknitBuddy\lsp"
New-Item -ItemType Directory -Force "$D\bin" | Out-Null
npm install --prefix $D typescript typescript-language-server @vue/language-server pyright
$env:GOBIN = "$D\bin"; go install golang.org/x/tools/gopls@latest
dotnet tool install --tool-path "$D\bin" csharp-ls
```

Mac（终端里执行，需要管理员密码；先用 Homebrew 装好 node、go、dotnet，见 [安装与登录 · 装编程环境](/guide/install#装编程环境-写代码、编码模式用)）：

```bash
D="/Library/Application Support/FlyknitBuddy/lsp"
sudo mkdir -p "$D/bin"
sudo npm install --prefix "$D" typescript typescript-language-server @vue/language-server pyright
sudo GOBIN="$D/bin" go install golang.org/x/tools/gopls@latest
sudo dotnet tool install --tool-path "$D/bin" csharp-ls
```

## lsp.json（可选）

放在 IT 目录里，用来指定命令或关掉某种语言。可以写 `//` 注释；写错了、读不了就当没有，照常按上面的顺序找。

Windows（`C:\ProgramData\FlyknitBuddy\lsp\lsp.json`，路径里的反斜杠写两个）：

```jsonc
{
  "servers": {
    "typescript": { "command": "C:\\ProgramData\\FlyknitBuddy\\lsp\\node_modules\\.bin\\typescript-language-server.cmd", "args": ["--stdio"] },
    "vue":        { "command": "C:\\ProgramData\\FlyknitBuddy\\lsp\\node_modules\\.bin\\vue-language-server.cmd", "args": ["--stdio"] },
    "go":         { "command": "C:\\ProgramData\\FlyknitBuddy\\lsp\\bin\\gopls.exe", "args": [] },
    "csharp":     { "command": "C:\\ProgramData\\FlyknitBuddy\\lsp\\bin\\csharp-ls.exe", "args": [] },
    "java":       { "command": "D:\\tools\\jdtls\\bin\\jdtls.bat", "args": ["-data", "{data}"] }
  },
  // 公司不用的语言关掉，员工电脑上就不会启动
  "disabled": ["python"]
}
```

Mac（`/Library/Application Support/FlyknitBuddy/lsp/lsp.json`）：

```jsonc
{
  "servers": {
    // Homebrew 装的 node，npm -g 装的语言服务
    "typescript": { "command": "/opt/homebrew/bin/typescript-language-server", "args": ["--stdio"] },
    "vue":        { "command": "/opt/homebrew/bin/vue-language-server", "args": ["--stdio"] },
    // 装在 IT 目录 bin 里的，只写程序名也能找到
    "go":         { "command": "gopls", "args": [] },
    "csharp":     { "command": "csharp-ls", "args": [] }
  },
  "disabled": ["java", "python"]
}
```

- `servers` 里的 id：`typescript`（含 JavaScript、React）、`vue`、`python`、`go`、`java`、`csharp`；没写的语言照常自动找；
- `command` 写完整路径直接用，只写程序名就在 IT 目录和 PATH 里找；
- `{data}` 会换成这个项目的缓存目录（jdtls 需要）；
- `disabled` 里的语言不启动，员工看到「IT 已关闭」。

装好后员工要彻底退出 FlyknitBuddy 再打开，才会找到新装的语言服务。

## 资源占用

每个语言服务是一个后台进程，常见占用几百 MB（Java 更多）。客户端同时最多开 4 个，空闲 10 分钟自动关，退出客户端时一起关。

## 怎么确认装好了

员工在编码模式标签栏右边的「**…**」里能看到「语言服务」一栏：每种语言显示「可用 / 运行中 / 没装 / IT 已关闭」，鼠标移上去显示找到的程序路径，或者安装方法。
