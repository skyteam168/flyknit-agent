# 项目参考文件夹

参照 WorkBuddy 5.11.3「分组关联电脑上的文件夹」：员工把攒下的设计规范、样例、模板挂到项目上，项目里的任务先看这些、沿用风格。

- 数据：`Project.References`（`Core/Projects/ProjectFeature.cs`），`{ Path, Primary }`，最多 16 个，存在 `projects.json`（老数据没有 = 空）。
  第一个加进来的是主要的；去掉主要的，剩下的第一个接任。
- 能挂哪些：`ProjectFeature.ReferenceProblem`——位置检查复用 `TrustedFolders.Ineligible`（磁盘根、网络共享 / 网络盘、系统目录、
  用户目录本身和第一层、AppData、不存在的都不行）；不能是项目文件夹里面的（本来就能看到），也不能包含项目文件夹。
- 界面方法：`project.addReference`（不传 path 时宿主弹选文件夹，只选、不加进工作区）、`project.removeReference`、`project.setPrimaryReference`；
  `project.list` 多 `references: [{ path, primary, exists }]`。
- 给 AI：`ProjectRunExtension` 在项目里的任务第一次发消息时，项目说明里多一段「参考文件夹」（主要的在前、标「（主要）」，写明只读）；
  只有参考文件夹、没写目标说明的项目也给；参考文件夹变了再给一次。
- 只读：宿主把任务所在项目的参考文件夹放进 `ToolContext.ReadOnlyFolders`（专家、子代理同样）：
  - 写文件、删除（`AssessWrite`）在任何权限档都拦下；
  - `run_shell` 本来会自动跑、又不是只读命令的，提到参考文件夹（解析出的路径，或命令原文里出现文件夹路径——引号里带空格的路径解析器会拆开）就改成确认，不能记成「以后自动」。
  - 读文件本来在哪都能读，不用额外放开。
- 测试：`ProjectReferenceTests`。
