"""安全中心里每一项的定义、默认值，以及这台机器的用户能不能自己改。

设计上的关键一条：**开关归 IT 管，不归员工管。**

参考的那个界面来自开发者工具，跑在开发者自己的电脑上，所以所有开关归本地用户。
FlyknitBuddy 跑在纳管的工厂 PC 上，用户是车间员工，策略归 IT——照搬过来，员工
就能自己关掉沙箱，整个管控模型当场失效。

所以每一项带一个 locked：
  locked=True   界面上显示当前值和一把锁，改不了，鼠标移上去说明「由 IT 统一配置」
  locked=False  正常开关，改动存本地

默认只放开「改了也不降低安全线」的那几项（备份、通知）。要给某台机器更多权限，
IT 在后台针对那台机器单独放开，而不是全厂一起放。
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Literal

SettingKind = Literal["bool", "int"]


@dataclass(frozen=True)
class Setting:
    key: str
    kind: SettingKind
    default: Any
    #: 默认是否锁住。锁住 = 只有 IT 能改
    locked: bool
    title: str
    #: 关掉它会怎样。界面在用户关闭时把这句话原样显示出来
    risk: str
    minimum: int | None = None
    maximum: int | None = None

    def coerce(self, value: Any) -> Any:
        """把外部传进来的值规整成合法值；不合法就退回默认值。"""
        if self.kind == "bool":
            if isinstance(value, bool):
                return value
            if isinstance(value, (int, float)):
                return bool(value)
            if isinstance(value, str):
                return value.strip().lower() in ("1", "true", "yes", "on")
            return self.default
        try:
            number = int(value)
        except (TypeError, ValueError):
            return self.default
        if self.minimum is not None:
            number = max(self.minimum, number)
        if self.maximum is not None:
            number = min(self.maximum, number)
        return number


#: 安全中心的全部条目。加一项就在这里加一行，界面和校验都跟着走，不用改别处。
SETTINGS: tuple[Setting, ...] = (
    # ---- 默认放开：改了也不降低安全线 ----
    Setting(
        key="auto_backup", kind="bool", default=True, locked=False,
        title="修改文件前自动备份",
        risk="关闭后 AI 覆盖文件将无法还原。删除仍会进回收站，但覆盖写不会。",
    ),
    Setting(
        key="backup_quota_mb", kind="int", default=512, locked=False,
        title="备份容量上限（MB）", minimum=64, maximum=20480,
        risk="调小之后较早的备份会被提前清掉。",
    ),
    Setting(
        key="notifications", kind="bool", default=True, locked=False,
        title="任务完成通知",
        risk="关闭后任务跑完不会提醒，需要自己回来看。",
    ),
    Setting(
        key="notification_sound", kind="bool", default=False, locked=False,
        title="通知提示音",
        risk="",
    ),
    # ---- 默认锁住：关掉会实打实降低安全性 ----
    Setting(
        key="sandbox", kind="bool", default=True, locked=True,
        title="工作区隔离",
        risk="关闭后 AI 可以在工作区之外读写文件。危险命令仍会拦截，但范围限制没有了。",
    ),
    Setting(
        key="trusted_folders", kind="bool", default=False, locked=True,
        title="AI 专用文件夹（少弹确认）",
        risk="打开后，员工可以把一个文件夹标成「AI 专用」（比如 D:\\AIWORK，专门放 AI 的产出）。任务的工作区是这个文件夹时，"
             "里面的删除（进回收站）、Python 脚本这类认不出的命令、只动这个文件夹的删除 / 覆盖命令都不再逐个确认。"
             "只放宽文件夹里面：碰到文件夹外的路径照样确认，禁止规则、动态执行（下载即执行、编码命令）、系统级工具、网络白名单、"
             "读到疑似提示词注入后的确认都不受影响。磁盘根目录、网络盘、系统目录、用户目录和桌面 / 文档 / 下载整个文件夹不能标。"
             "标记只存在员工自己的电脑上。默认关闭。",
    ),
    Setting(
        key="data_migration", kind="bool", default=False, locked=True,
        title="数据迁移（换电脑）",
        risk="打开后，员工可以在设置里把这台电脑上的对话记录、项目、定时任务（可选带上长期记忆）导出成一个加密的迁移包，"
             "拿到新电脑上导入。迁移包必须设密码，不经过服务器；导入的定时任务默认关着。导出聊天记录属于数据外带，"
             "每次导出、导入都会上报审计。技能、专家、连接器由服务器下发，不在迁移包里。默认关闭。",
    ),
    Setting(
        key="roaming", kind="bool", default=False, locked=True,
        title="跨电脑同步",
        risk="打开后，同一个员工的几台电脑（同一个域账号自动认；本机账号要 IT 在「设备」里手动关联）共用一份："
             "员工自己添加的连接器（密钥不同步，新电脑上要重新填）、从公司技能库装的技能、我的快捷指令、AI 学会的技能。"
             "这些内容存在服务器上。用量、额度、安全设置、密码保管箱、「以后自动」规则照旧按电脑，不同步。"
             "两台电脑都打开了才互相同步。默认关闭。",
    ),
    Setting(
        key="roaming_memory", kind="bool", default=False, locked=True,
        title="跨电脑同步长期记忆",
        risk="还要「跨电脑同步」打开。打开后，AI 记住的偏好、常用信息、经验教训也在同一个员工的几台电脑之间同步，"
             "加密存在服务器上；员工还要在「设置 → 数据管理 → 跨电脑同步」自己勾上。像密码、密钥、令牌的内容"
             "员工端和服务器都会拒收；员工在一台电脑上删掉的记忆，另一台也删。默认关闭。",
    ),
    Setting(
        key="roaming_chats", kind="bool", default=False, locked=True,
        title="跨电脑同步对话记录",
        risk="还要「跨电脑同步」打开。打开后，员工的对话记录（标题和全部消息，含 AI 读到的文件内容、工具输出）加密存在服务器上，"
             "同一个员工的几台电脑都能看到、接着聊；员工可以在「设置 → 数据管理 → 跨电脑同步」里取消。"
             "对话的权限、工作区、用量照旧按电脑；放进回收站的对话另一台也放进回收站。后台看不到对话内容。默认关闭。",
    ),
    Setting(
        key="roaming_templates", kind="bool", default=False, locked=True,
        title="跨电脑同步模板",
        risk="还要「跨电脑同步」打开，员工端还要打开「个人资产」。打开后，员工存的模板（Word、Excel、PPT、PDF、图片等文件，"
             "每个不超过 25MB）加密存在服务器上，同一个员工的几台电脑都能用；在一台电脑上删掉的模板，另一台也删。默认关闭。",
    ),
    Setting(
        key="conversation_share", kind="bool", default=False, locked=True,
        title="分享对话",
        risk="打开后，员工可以把对话里选中的消息生成链接分享给同事：选中的内容会上传一份到服务器，"
             "同事在自己的员工端里只读查看，也能复制一份接着问。只有登录过的员工端能打开，浏览器打不开内容。"
             "每次分享、查看、加人、停止分享都记审计。默认关闭。",
    ),
    Setting(
        key="share_outside_department", kind="bool", default=False, locked=True,
        title="分享对话可以给本部门以外的人",
        risk="打开后，分享的对话可以设成全公司可看，或者邀请其他部门的人和部门。关着时只能分享给本部门。默认关闭。",
    ),
    Setting(
        key="share_attachments", kind="bool", default=False, locked=True,
        title="分享对话可以带附件",
        risk="打开后，分享对话时可以把消息里的附件（文档、表格、图片、PDF）一起上传到服务器给同事下载。"
             "只收常见办公文件和图片，程序、脚本、网页一律不收；单个文件大小见下一项。默认关闭。",
    ),
    Setting(
        key="share_attachment_mb", kind="int", default=20, locked=True, minimum=1, maximum=200,
        title="分享附件单个文件上限（MB）",
        risk="调大之后，员工能把更大的文件随对话分享出去，服务器占用也更多。",
    ),
    Setting(
        key="image_generation", kind="bool", default=False, locked=True,
        title="AI 生图",
        risk="打开后员工可以让 AI 生成图片（按张计费，比文字贵）；描述照常经过数据脱敏，每次生成记审计。"
             "还要在「模型路由」给「生图」场景配好模型。默认关闭。",
    ),
    Setting(
        key="image_daily_limit", kind="int", default=20, locked=True, minimum=1, maximum=1000,
        title="AI 生图：每台电脑每天最多几张",
        risk="调大之后单台电脑一天能生成更多图片，费用相应增加。",
    ),
    Setting(
        key="meeting_minutes", kind="bool", default=False, locked=True,
        title="录音纪要",
        risk="打开后员工可以录会议（麦克风和电脑播放的声音），实时转成文字并让 AI 整理纪要。录音存在员工自己的电脑上，"
             "转写经服务端交给「实时语音识别」场景配的模型；开始录音时会提醒员工告知参会人。还要在「模型路由」给「实时语音识别」"
             "配好模型。绑定了手机的员工也能在手机上录（整场录完上传，服务端用「录音文件转写」场景转写后交给这台电脑出纪要，"
             "电脑领走后服务端删掉录音）。默认关闭。",
    ),
    Setting(
        key="meeting_daily_minutes", kind="int", default=240, locked=True, minimum=10, maximum=1440,
        title="录音纪要：每台电脑每天最多转写几分钟",
        risk="实时识别按时长计费，调大之后单台电脑一天能转写更久，费用相应增加。手机录音的转写也记在绑定的电脑上，共用这个时长。",
    ),
    Setting(
        key="voice_chat", kind="bool", default=False, locked=True,
        title="语音对话",
        risk="打开后员工可以按快捷键或点按钮跟 AI 说话：说的话经服务端交给「实时语音识别」场景配的模型转成文字，"
             "AI 的回答用「朗读」场景念出来（没配时用电脑自带语音）。只在员工打开语音对话时收音：轮到员工说话时转写，"
             "AI 说话时只在员工电脑上比较音量、听员工有没有开口打断（这时不上传）；对话照常记在聊天里，删除、覆盖这类操作照样要在屏幕上点确认。转写时长和录音纪要共用"
             "「每台电脑每天最多转写几分钟」。还要在「模型路由」给「实时语音识别」配好模型。默认关闭。",
    ),
    Setting(
        key="voice_wake_word", kind="bool", default=False, locked=True,
        title="语音对话：唤醒词",
        risk="打开后员工可以在自己电脑上打开「喊『你好小飞』唤醒」：语音对话关着时，用 Windows 自带的离线语音识别一直听这几个固定的词，"
             "声音不离开员工电脑、不经过服务端、不花转写时长；听到了才打开语音对话。员工要自己打开开关，录音纪要正在录时不听。"
             "还要打开「语音对话」。默认关闭。",
    ),
    Setting(
        key="voice_confirm", kind="bool", default=False, locked=True,
        title="语音对话：说「确认」也能确认",
        risk="打开后，语音对话里遇到需要确认的操作，员工可以说「确认」或「取消」代替点按钮。只限只读、普通写入这类轻的本机操作，"
             "而且只能「允许这一次」：删除、覆盖、改系统设置、认不出的命令、IT 规定必须确认的、读到可疑内容之后的、"
             "连接器、网页、操作其他程序这些仍然必须在屏幕上点。每次语音确认都记审计（voice.confirm）。默认关闭。",
    ),
    Setting(
        key="mcp_task_approval", kind="bool", default=False, locked=True,
        title="连接器「本任务内同意一次」",
        risk="打开后，后台勾了「本任务内同意一次」的连接器（如 playwright 这类浏览器自动化），声明会删改数据的操作"
             "在同一个任务里员工同意一次就不再询问；新任务重新问，不会永久记住；读到疑似注入的内容后照样每次问。默认关闭。",
    ),
    Setting(
        key="user_connectors", kind="bool", default=False, locked=True,
        title="员工自己添加连接器",
        risk="打开后员工可以在「连接器」里自己添加第三方的在线 MCP 服务（填网址，或从 MCP 官方目录搜索），不用等 IT 下发。"
             "只收在线服务，不能装本机程序；只这台电脑能用；第三方的密钥只存在员工电脑上。AI 调用时照样要确认，"
             "写入类操作每次都问、不能记成「以后自动」，每次调用都记审计（来源记成员工自己添加）。"
             "注意：第三方服务能看到 AI 发给它的内容。建议只给懂行的人（按部门或单台电脑）打开。默认关闭。",
    ),
    Setting(
        key="delete_protection", kind="bool", default=True, locked=True,
        title="删除保护（回收站）",
        risk="关闭后 AI 删除的文件直接永久删除，不进回收站，无法恢复。",
    ),
    Setting(
        key="network_allowlist", kind="bool", default=True, locked=True,
        title="网络访问白名单",
        risk="关闭后 AI 可以访问任意网址。",
    ),
    Setting(
        key="system_tools", kind="bool", default=False, locked=True,
        title="系统级工具（注册表 / 服务 / 计划任务 / WMI）",
        risk="开启后 AI 可以改注册表、服务和计划任务。这些东西留在工作区之外，长期生效，隔离和删除保护都管不着。",
    ),
    Setting(
        key="batch_delete_threshold", kind="int", default=20, locked=True,
        title="批量删除确认阈值", minimum=1, maximum=10000,
        risk="调大之后，一次删除更多文件也不再额外确认。",
    ),
    # ---- 学习策略：AI 自动学习哪些东西。默认都学、由 IT 统一管 ----
    # 关掉只是不让 AI 自己记；员工在记忆面板里亲手加的不受影响，已经记下的也不会被删。
    Setting(
        key="learn_preferences", kind="bool", default=True, locked=True,
        title="学习用户偏好",
        risk="关闭后 AI 不再记住员工的习惯和要求（如报表存哪、用什么格式），每次都要重新交代。",
    ),
    Setting(
        key="learn_facts", kind="bool", default=True, locked=True,
        title="学习常用信息",
        risk="关闭后 AI 不再记住路径、系统地址、同事称呼这类信息。",
    ),
    Setting(
        key="learn_experience", kind="bool", default=True, locked=True,
        title="学习经验与教训",
        risk="关闭后 AI 不再总结做成的办法和踩过的坑，同样的错可能再犯。",
    ),
    Setting(
        key="learn_episodes", kind="bool", default=True, locked=True,
        title="记录历史任务",
        risk="关闭后不再保存做过的任务及当时的做法；技能也因此无法自动沉淀。",
    ),
    Setting(
        key="learn_skills", kind="bool", default=True, locked=True,
        title="自动沉淀技能",
        risk="关闭后同类任务做成多次也不会自动总结成技能。",
    ),
    # ---- 任务质量：只提醒、不拦截，出错时自动退回原来的做法。默认开；想先小范围试，可以全厂关、单台机器开 ----
    Setting(
        key="plan_guidance", kind="bool", default=True, locked=True,
        title="规划提醒",
        risk="关闭后 AI 做多步任务时不再被提醒先列计划，卡住时也不提醒先调整计划。",
    ),
    Setting(
        key="verify_outputs", kind="bool", default=True, locked=True,
        title="检查产出文件",
        risk="关闭后 AI 生成的文件不再自动检查（是否存在、能否打开、行数页数），文件没保存成功或打不开时可能发现不了。",
    ),
    Setting(
        key="long_tasks", kind="bool", default=True, locked=True,
        title="长任务模式",
        risk="关闭后员工不能开长任务模式：每次任务最多走设置里的步数，到了就停下等人说「继续」。"
             "开着时，开了长任务模式的对话步数上限放宽到 300 步，到上限会自动接着做（最多再续 5 次），每一轮仍受单次任务的 token 预算约束。",
    ),
    Setting(
        key="task_token_budget", kind="int", default=0, locked=True,
        title="单个任务 token 上限（万）", minimum=0, maximum=1000000,
        risk="一件事（一个任务）所有轮次合计最多用多少 token，单位万：员工说一句话后 AI 连着做的几轮、长任务模式的自动续跑、"
             "中断后续跑都算同一个任务；手机、钉钉、定时任务、指令中心、PR 自动修复每次触发各算一个。用完后不再自动续跑，"
             "这一轮也不会超过剩下的额度，任务记成「任务额度用完」；员工再说话算新任务。单次任务的上限照样生效。默认 0 = 不限。",
    ),
    Setting(
        key="watchdog", kind="bool", default=False, locked=True,
        title="看门狗：检查任务有没有进展",
        risk="打开后，员工端每分钟看一眼正在跑的任务：一直在动、却十几分钟没有新进展（没有新操作、计划没推进、没产出文件）时，"
             "请便宜模型（title 场景，用量记在「看门狗」用途下）看一眼是不是卡住或跑偏了，是就提醒 AI 换办法、通知员工。"
             "命令执行中（编译、跑测试）、等员工确认、暂停时不计时。关着时只有原来的「同一个操作反复做」检测。",
    ),
    Setting(
        key="watchdog_auto_stop", kind="bool", default=False, locked=True,
        title="看门狗：提醒后仍没进展就自动停下",
        risk="需要先打开「看门狗」。打开后，提醒过一次、再过一段时间程序和模型仍都认定没进展的任务会被自动停下（和员工点停止一样，"
             "已经做完的不会撤回），任务记成「看门狗：长时间没有进展」。关着时只提醒和通知，由员工决定停不停。模型判断失败时从不自动停。",
    ),
    Setting(
        key="watchdog_minutes", kind="int", default=10, locked=True,
        title="看门狗：多久没进展算可疑（分钟）", minimum=5, maximum=60,
        risk="任务一直在动、却连续这么多分钟没有新进展，才请模型判断。长任务模式的对话按 2 倍算。调小会更早提醒，也更容易误报。",
    ),
    Setting(
        key="router", kind="bool", default=False, locked=True,
        title="调度：归档追问、合并重复事件",
        risk="打开后，钉钉 / 企业微信里同一个人有事在办时，新消息先由便宜模型（title 场景，用量记在「调度」用途下）判断："
             "是追问就交给正在做的那件（不再新开对话），问进度就按任务记录直接回复（不跑 AI），是新的事照常排队。"
             "事件触发同样内容 10 分钟内只处理一次。调度只做归档决定，不执行任何操作、不放宽权限。手机端不受影响。",
    ),
    Setting(
        key="router_split", kind="bool", default=False, locked=True,
        title="调度：一句话里的几件事分开做",
        risk="打开后，员工一句话里像有好几件互相独立的事时，会问一句「要分开做吗？」，员工点了才拆："
             "每件事在自己的对话里做，原对话汇总进度、合并确认（高危操作仍要逐条点）。不会自动拆。",
    ),
    Setting(
        key="router_parallel", kind="int", default=1, locked=True,
        title="分开做时同时做几件", minimum=1, maximum=3,
        risk="1 = 一件接一件（默认）。调大后几件同时做，读可以并行，写文件、跑会改东西的命令仍然排队一次一个；"
             "同时做会同时用 token，也会同时弹确认。",
    ),
    Setting(
        key="isolated_writes", kind="bool", default=False, locked=True,
        title="调度：拆开的几件在独立的沙箱 / 工作副本里各自改代码",
        risk="需要同时打开「一句话里的几件事分开做」「开发者工具」，「分开做时同时做几件」≥ 2，且工作区是 git 仓库。"
             "打开后，会改代码的几件各在自己的环境里改、各出一个 flyknit/ 分支和 PR，互不覆盖、员工的工作副本不被碰："
             "原对话开着沙箱时每件一个容器（真正同时改）；否则每件一个 git worktree（在员工电脑上，照常确认，改文件仍一次一个）。"
             "不自动合并；PR 合并 / 关闭或 7 天没动静后清理 worktree，有未提交的改动不删。",
    ),
    Setting(
        key="teams", kind="bool", default=False, locked=True,
        title="团队模式",
        risk="打开后，员工端侧栏出现「团队」：把 2～8 位专家组成团队，主助手当队长列分工计划、员工确认后成员分头做、最后汇总报告。"
             "团队只能在专家原有配置上收紧，确认和安全规则照旧；一次团队任务会同时用好几位专家的 token。",
    ),
    Setting(
        key="team_create", kind="bool", default=True, locked=True,
        title="团队：员工可以自己建团队",
        risk="关掉后员工只能用 IT 下发的团队；已建的部门团队、个人团队仍可使用，但不能再新建。",
    ),
    Setting(
        key="team_max_members", kind="int", default=8, locked=True,
        title="团队：最多几位成员", minimum=2, maximum=8,
        risk="一个团队最多几位专家（不含队长）。成员越多，一次任务花的 token 越多。",
    ),
    Setting(
        key="team_parallel", kind="int", default=3, locked=True,
        title="团队：同时干活的成员", minimum=1, maximum=4,
        risk="一次团队任务里最多几位成员同时进行。只读的成员可以同时查；会改东西的成员仍按写入排队或在独立工作副本里做。",
    ),
    Setting(
        key="team_token_budget", kind="int", default=100, locked=True,
        title="团队：单次任务 token 上限（万）", minimum=10, maximum=10000,
        risk="一次团队任务（含队长和所有成员）最多用多少 token，单位万；用到 80% 提醒，用完后已在做的成员收尾交卷，"
             "队长用已有结果出报告。同时受每日额度约束。",
    ),
    Setting(
        key="dlp_enabled", kind="bool", default=False, locked=True,
        title="数据脱敏：发给模型前把身份证、银行卡、手机号、邮箱换成占位符",
        risk="开着时，所有发给外部模型的内容（对话、办事、专家、翻译……）先在服务端把身份证号、银行卡号、手机号、邮箱换成 [身份证_1] 这样的占位符，"
             "密码、密钥直接隐藏；模型的回答回来时再换回真实值，员工看到的、AI 写进文件里的都是真实值，模型服务商见不到原值。"
             "关掉后这些数据原样发给模型服务商。图片里的号码、姓名住址等自由文本不在识别范围内。",
    ),
    Setting(
        key="dlp_contacts", kind="bool", default=True, locked=True,
        title="数据脱敏：手机号、邮箱也换成占位符",
        risk="关掉后只换身份证、银行卡，手机号和邮箱原样发给模型（业务邮件、供应商电话多的部门可以按部门关掉）。",
    ),
    Setting(
        key="subtask_token_budget", kind="int", default=40, locked=True,
        title="专家 / 子代理：单个子任务 token 上限（万）", minimum=5, maximum=500,
        risk="派一位专家或开一个子代理，最多从主任务剩下的预算里占多少 token，单位万。"
             "缓存命中的输入按一成计；子任务会自动裁剪较早的工具输出，同样的额度能走更多步。"
             "主任务这一轮剩下的不够 6 万时不再派遣（派出去也会刚开始就停）。调大会让单个子任务花得更多。",
    ),
    Setting(
        key="run_token_budget", kind="int", default=200, locked=True,
        title="单次任务 token 上限（万）", minimum=0, maximum=100000,
        risk="一次办事任务（员工说一句话引起的一轮）最多用多少 token，输入 + 输出累计，单位万；用到 70% 提醒 AI 收尾，用完就停下总结、等员工说「继续」。"
             "每调用一次模型都会把整段上下文算一遍，读大文件、几十步的任务很容易累计到几百万。开了「长任务模式」的对话按 5 倍算，到上限自动接着做。"
             "填 0 表示不限（只受每日额度约束）。调大会让单个任务花得更多。",
    ),
    Setting(
        key="context_compact_at", kind="int", default=20, locked=True,
        title="自动压缩线：「自动」档（万 token）", minimum=0, maximum=100,
        risk="对话上下文涨到这么多 token 时，把较早的内容压成摘要再接着做，单位万。员工在「会话信息」里选「自动」时用这个值。"
             "AI 每走一步都要把整段上下文重发一遍，压缩线越高，长对话里每一步越贵：1M 上下文的模型以前要到约 75 万才压缩，"
             "一个十几步的小任务就能用掉几百万 token。填 0 表示按模型上下文长度的 75% 算（老办法）。调大会更费 token，调太小摘要会丢细节。",
    ),
    Setting(
        key="context_compact_max", kind="int", default=80, locked=True,
        title="自动压缩线：员工最多能调到（万 token）", minimum=0, maximum=100,
        risk="员工在「会话信息」里能选 10 / 20 / 40 / 60 / 80 万，超过这个值的档位不显示，「自动」档也不超过它。"
             "填 0 表示员工不能自己选，一律用「自动」档。调大会让愿意多花的员工每一步更贵。",
    ),
    Setting(
        key="browser_tools", kind="bool", default=False, locked=True,
        title="浏览器操作（AI 浏览器）",
        risk="打开后，办事模式下 AI 能在一个看得见的浏览器窗口里打开网页、读内容、点击、填表（公司内部的网页系统最有用）。"
             "外部网站、提交 / 保存 / 删除类按钮、身份证银行卡号会先问员工；密码和验证码一律不代填；「仅可查看」权限下不能填写和提交。默认关闭。",
    ),
    Setting(
        key="computer_use", kind="bool", default=False, locked=True,
        title="电脑操作（AI 操作 Windows 程序）",
        risk="打开后，办事模式下 AI 能读取并操作 IT 允许的 Windows 程序窗口（ERP、WMS 等没有接口的老客户端）：按控件点击、填写、按键、滚动，"
             "读的是系统的无障碍信息，不截图。只能操作「允许的程序」名单里的程序（名单为空 = 一个都不能操作）；命令行、系统管理工具、"
             "资源管理器、浏览器、远程桌面和 FlyknitBuddy 自己永远不能操作。密码框不代填，会提交、保存、删除的操作先问员工，"
             "「仅可查看」权限下不能填写和提交；AI 操作时屏幕顶部有提示条，员工随时可以点「停止」。默认关闭。",
    ),
    Setting(
        key="computer_guide", kind="bool", default=False, locked=True,
        title="指给我看（AI 指出点哪里，员工自己操作）",
        risk="打开后，办事模式下员工可以让 AI「教我怎么做」：AI 读取 IT 允许的程序窗口（和「电脑操作」同一份「允许的程序」名单），"
             "用绿色的 AI 鼠标指出下一步点哪里、填什么，由员工自己点、自己填；AI 看到界面变化后再指下一步。"
             "AI 自己不点击、不填写、不按键，不改程序里的任何东西，适合新员工培训和老系统上手。只开这一项时 AI 只能指、不能代操作；"
             "和「电脑操作」一起开时两种都有，员工说「教我 / 指给我看」时只指不点。员工按 Esc 或点提示条上的「停止」立刻结束。默认关闭。",
    ),
    Setting(
        key="computer_vision", kind="bool", default=False, locked=True,
        title="看图识别界面（电脑操作的视觉兜底）",
        risk="打开后，遇到读不到按钮和输入框的程序（自己画的界面、老的 Delphi / VB 程序），AI 可以截下这一个程序窗口（只截这个窗口，不截整个屏幕），"
             "经公司服务器交给「识图」场景的模型认出按钮在哪，再按位置点击或指给员工看。只对「允许的程序」名单里的程序有效，"
             "还要「电脑操作」或「指给我看」开着；系统认得出的密码框在员工电脑上先涂掉再上传，截图不在员工电脑上保存。"
             "按截图位置点击每次都要员工确认，不能设成「以后自动」，AI 审核员也不能替员工放行；看图认出来的输入框 AI 不填写。"
             "需要在「场景」里给识图（vision）配好模型。默认关闭。",
    ),
    Setting(
        key="demonstrations", kind="bool", default=False, locked=True,
        title="演示一遍，AI 学会",
        risk="打开后，员工可以在 AI 浏览器或 Windows 程序里操作一遍，FlyknitBuddy 录下点了什么、在哪里填了什么、选了什么，"
             "员工审阅、删改后存成自己的技能（AI 学会的技能，用得好才转正）或快捷指令。密码框、验证码、卡号、像密钥的内容不录，"
             "网址里的令牌参数去掉；录制只在员工自己的电脑上，不上传服务器。存下来的只是给 AI 看的做法说明，不会自动回放，"
             "AI 照着做时每一步照常确认。一次最多录 30 分钟。默认关闭。",
    ),
    Setting(
        key="password_vault", kind="bool", default=False, locked=True,
        title="密码保管箱（AI 代填登录密码）",
        risk="打开后，员工可以把常用系统的账号密码存在自己电脑上（用 Windows 账号加密，不上传服务器，换电脑或换 Windows 账号就读不出来），"
             "并登记只能用在哪些网站 / 程序上。AI 办事遇到这些登录框时按名字代填，密码不经过模型、不进对话记录和日志；"
             "网址不完全一致（疑似仿冒页面）不填，只填到密码框里。员工保存时可以勾「以后直接用，不再问」，否则每次代填前先问；"
             "读到可疑网页内容后照样每次问。验证码、短信码不代填。默认关闭。",
    ),
    Setting(
        key="auto_review", kind="bool", default=False, locked=True,
        title="自动审核（AI 审核员代替员工点「允许」）",
        risk="打开后，员工可以在输入框的权限菜单里打开「自动审核」：本来要弹窗确认的操作，先交给另一个模型（「AI 审核员」场景，"
             "没单独配置时用「任务」的模型）按员工的原话判断——看得出是员工要做的、风险低的直接执行，明显越界的（员工没要求、往外发数据、"
             "像被网页内容带偏）不执行，拿不准的照旧问员工；定时任务到点自动跑时拿不准的直接跳过。"
             "审核员只是替员工点「允许」，放宽不了底线：删除 / 覆盖 / 改系统 / 装卸软件、删除和付款类按钮、密码代填、推送代码、"
             "连接器的破坏性操作、读到疑似提示词注入后的操作、IT 规则和钩子要求确认的操作照样每次问员工；禁止规则照样拦。"
             "每次放行和拦下都写进安全记录（带审核员的理由）。每次审核会多一次模型调用，计入当天用量。默认关闭。",
    ),
    Setting(
        key="computer_use_confirm_all", kind="bool", default=True, locked=True,
        title="电脑操作：每一步都先确认",
        risk="关闭后，电脑操作里普通的点击、填写、翻页不再逐次确认（会提交、保存、删除的操作、敏感信息照样先问）。"
             "建议先开着用一段时间，确认 AI 在你们的程序上操作可靠后再关。默认打开。"
             "开着时也有三种情况不再逐次问：用密码保管箱代填密码后紧接着点「登录」、定时任务预先授权的程序、"
             "员工打开了「自动审核」（AI 审核员判断放行）。",
    ),
    Setting(
        key="background_commands", kind="bool", default=False, locked=True,
        title="后台命令（调试用）",
        risk="打开后，办事模式下 AI 能在后台启动一直运行的程序（开发服务器、监听编译），随时查看输出、用完停掉，用来调试程序和网页。"
             "命令本身仍按权限和命令规则判定（该确认的照样确认、该拦的照样拦）；每个对话最多同时 4 个，员工可以在右侧「终端」里随时停止，"
             "删掉对话、退出程序时全部停掉。默认关闭。",
    ),
    Setting(
        key="developer_tools", kind="bool", default=False, locked=True,
        title="开发者工具（写程序用）",
        risk="打开后，办事模式下 AI 多了按内容搜代码（grep）、一次改多处（multi_edit）和 git 工具（查看状态 / 改动 / 历史、提交），"
             "这类任务走「编程任务」场景（后台没单独配模型时用「任务」的模型），输入框可以用 /init 生成项目说明 FLYKNIT.md。"
             "提交照样按权限和命令规则确认；推送、强制推送、删分支、丢弃修改等 git 操作按高危逐次确认。只给写程序的同事打开。默认关闭。",
    ),
    Setting(
        key="subagents", kind="bool", default=False, locked=True,
        title="子代理（AI 开分身干活）",
        risk="打开后，办事模式下 AI 可以按任务临时开子代理（spawn_agent）：把翻代码、查资料这类要很多步的调研交给子代理，"
             "几个只读子代理可以同时跑，做完把结果交回主助手。子代理用的是同一台电脑的模型额度、同一套权限和确认规则（只会更少）："
             "只读子代理只能查看、不弹确认；能改东西的一次一个，每个操作照常要员工确认。不能再开子代理、不能向员工提问、不写长期记忆。"
             "一个任务最多开 8 个，会多用 token。每个子代理跑完会把状态和用量报给后台（「专家」页的子代理记录，不含任务说明和回答）。默认关闭。",
    ),
    Setting(
        key="project_memory", kind="bool", default=False, locked=True,
        title="项目记忆（AI 记住项目里的约定）",
        risk="打开后，任务在员工建的某个项目里时，AI 可以把只对这个项目有用的事记到项目里（project_remember：文件放在哪、按什么格式、用哪个模板、谁负责），"
             "这个项目以后的任务开头都会看到。和长期记忆一样：密码、密钥这类不记，公司关了「常用信息」的学习就不记，"
             "员工原话核对过才标成「员工说的」。记下的存在这台电脑的项目清单里、不上传，员工在项目页能看、能删。"
             "关掉后不再记、也不再给 AI 看，已经记下的留在项目里。默认关闭。",
    ),
    Setting(
        key="workspace_snapshots", kind="bool", default=False, locked=True,
        title="工作区快照（改坏了能一键回去）",
        risk="打开后，开了开发者工具的办事任务每一轮开始前，给工作区拍一张快照（存在这台电脑的数据目录里，用单独的 git 仓库，不碰项目自己的 git、不在项目里留文件；.gitignore 里的和 node_modules 这类大目录不拍）。AI 改坏了，员工可以在侧面板「快照」里一键回到某一轮之前；恢复前会先把当前状态再拍一张，恢复也能撤回；之后新建的文件不删，列出来让员工决定。AI 不能自己恢复。文件超过 2 万个或 500 MB、磁盘根 / 用户目录 / 系统目录不拍。会多占一些磁盘。默认关闭。",
    ),
    Setting(
        key="cli_access", kind="bool", default=False, locked=True,
        title="命令行 / IDE 接入",
        risk="打开后，这台电脑可以用 flyknit 命令行（flyknit -p \"要做的事\"，给脚本和 CI 用）和 ACP 服务（flyknit acp，"
             "让 Zed、JetBrains 等开发工具把 FlyknitBuddy 当 AI 助手用）无界面地执行办事任务。"
             "用的是员工端的登录和同一套安全设置：权限档、命令规则、IT 工具规则、额度、审计都一样，审计里来源记为 cli / ide。"
             "命令行默认拒绝所有需要确认的操作（加 --allow-writes 只放行普通写入）；IDE 里需要确认的操作由 IDE 弹确认框；"
             "删除、覆盖、改系统设置等高危操作只能逐次确认、不能设成自动。没有长期记忆、浏览器、连接器。只给写程序的同事打开。默认关闭。",
    ),
    # ---- 服务端执行池：见 docs/server-runner-design.md ----
    Setting(
        key="server_runner", kind="bool", default=False, locked=True,
        title="服务端执行池",
        risk="打开后，以这台电脑（或这个部门的电脑）名义建的回归评测可以选「交给执行池」：题目不再派给员工电脑，"
             "而是由公司服务器上的执行节点在一次性 Docker 容器里跑，员工电脑关机也照样出分数。"
             "容器里碰不到任何员工电脑，也没有浏览器、电脑操作、密码保管箱、长期记忆和连接器；需要确认的操作一律拒绝；"
             "用量记在这台电脑上，审计里来源记为 runner。目前只接回归评测。需要先部署执行节点（见帮助中心）。默认关闭。",
    ),
    # ---- 沙箱任务（本机 Docker）：见 docs/sandbox-execution-design.md ----
    Setting(
        key="sandbox_tasks", kind="bool", default=False, locked=True,
        title="沙箱任务（本机 Docker）",
        risk="打开后，开了开发者工具、装了 Docker Desktop 的电脑可以把写代码的任务交给沙箱：AI 在一次性的 Docker 容器里拉代码、改代码、"
             "装依赖、跑测试，全程不弹确认（影响出不了容器，员工的工作副本不会被碰）；做完只能把任务分支（flyknit/…）推到 GitHub 并建 PR，"
             "不能推 main、不能强推，PR 由人审核合并。容器里没有 GitHub 令牌，推送用员工自己的登录在容器外完成。默认关闭。",
    ),
    Setting(
        key="sandbox_network", kind="bool", default=True, locked=True,
        title="沙箱可以上网",
        risk="沙箱容器能不能访问网络（装依赖、拉代码都要）。关掉后容器完全断网，大多数开发任务做不了。",
    ),
    Setting(
        key="sandbox_allow_ci_changes", kind="bool", default=False, locked=True,
        title="沙箱可以改 CI 配置",
        risk="打开后，沙箱任务推出去的分支可以包含 .github/workflows 等 CI 配置的改动。CI 配置能拿到仓库的密钥，默认不允许。",
    ),
    Setting(
        key="sandbox_cpus", kind="int", default=4, locked=True, minimum=1, maximum=32,
        title="沙箱 CPU 核数",
        risk="每个沙箱容器最多用几个 CPU 核。",
    ),
    Setting(
        key="sandbox_memory_gb", kind="int", default=8, locked=True, minimum=1, maximum=128,
        title="沙箱内存（GB）",
        risk="每个沙箱容器最多用多少内存。",
    ),
    # ---- 运维代理自升级：见 docs/agent-self-update.md。代理以 SYSTEM 身份把自己换成新版本，默认关 ----
    Setting(
        key="agent_self_update", kind="bool", default=False, locked=True,
        title="运维代理自动升级",
        risk="打开后，运维代理（FlyknitAgent，SYSTEM 身份的 Windows 服务）替员工端升级时，如果新版本里带的代理比自己新，"
             "会在空闲时把自己也换成新版本：只用代理自己下载并校验过的员工端安装包里的代理，只升不降；"
             "新版本启动后 3 分钟内没连上服务器就自动换回原版本，同一个版本失败两次就不再尝试。代理版本每次变化都记审计。"
             "关闭时代理只替员工端升级、补命令行 flyknit 的 PATH，自己不变。默认关闭。",
    ),
    # ---- 个性化：员工可以在设置里选回复语气、给 AI 起名字。这两项决定哪些能选 ----
    Setting(
        key="persona_playful", kind="bool", default=True, locked=True,
        title="允许玩笑类语气（天马行空、毒舌吐槽）",
        risk="关闭后这两种语气不能选，已经选了的按默认语气回答。",
    ),
    Setting(
        key="persona_custom", kind="bool", default=True, locked=True,
        title="允许自定义语气和 AI 的名字",
        risk="关闭后员工不能自己写语气说明、不能给 AI 改名字，已经设置的按默认处理。",
    ),
    # ---- 锁屏运行：阻止电脑睡眠，让定时任务和下发的指令在锁屏后照常执行 ----
    Setting(
        key="keep_awake", kind="bool", default=True, locked=True,
        title="允许锁屏运行（阻止电脑睡眠）",
        risk="关闭后电脑按系统电源设置正常睡眠，睡着时定时任务不会执行、收不到下发的指令。",
    ),
    # ---- 截图提问：框选屏幕的一块发给 AI。屏幕上可能有敏感信息，IT 可以统一关掉 ----
    Setting(
        key="screenshot_ask", kind="bool", default=True, locked=True,
        title="允许截图提问",
        risk="关闭后悬浮球菜单和快捷键里的「截图提问」不可用。员工仍然可以自己粘贴截图。",
    ),
    Setting(
        key="keep_screen_on", kind="bool", default=True, locked=True,
        title="允许保持屏幕常亮",
        risk="关闭后“保持屏幕常亮”按“熄屏后保持唤醒”处理，屏幕照常熄灭，比较省电。",
    ),
    # ---- 专家派遣：主助手自己判断、把子任务交给专家去做。默认关，IT 想好了再开 ----
    Setting(
        key="expert_delegation", kind="bool", default=False, locked=True,
        title="允许主助手派遣专家",
        risk="开启后主助手可以自行把子任务派给已发布、允许派遣的专家执行（每轮最多 3 次，有 token 和时间上限），"
             "专家会用自己的工具读写数据，员工不一定逐一看到每一步。",
    ),
    # ---- 选项提问：信息不够时 AI 给几个选项让员工点选，不用打字。默认开 ----
    Setting(
        key="ask_user", kind="bool", default=True, locked=True,
        title="AI 用选项向员工提问",
        risk="关闭后 AI 缺信息时只能在回答里用文字提问，员工要自己打字回复，任务也要等下一条消息才能继续。",
    ),
    # ---- 会话信息面板：员工能不能展开看上下文的详细拆分（系统提示各段、每个连接器的工具占多少）。默认能 ----
    Setting(
        key="context_details", kind="bool", default=True, locked=True,
        title="员工可以查看上下文用量的详细拆分",
        risk="关闭后员工在「会话信息」里只看到总用量和「整理对话」，看不到系统提示、记忆、技能、各连接器分别占多少。",
    ),
)

BY_KEY = {s.key: s for s in SETTINGS}


def defaults() -> dict[str, Any]:
    return {s.key: s.default for s in SETTINGS}


def sanitize(values: dict | None) -> dict[str, Any]:
    """只保留认识的键，并把值规整到合法范围。未知的键直接丢掉。"""
    clean: dict[str, Any] = {}
    for key, value in (values or {}).items():
        setting = BY_KEY.get(key)
        if setting is not None:
            clean[key] = setting.coerce(value)
    return clean


def sanitize_locks(values: dict | None) -> dict[str, bool]:
    clean: dict[str, bool] = {}
    for key, value in (values or {}).items():
        if key in BY_KEY:
            clean[key] = bool(value)
    return clean


def effective(global_values: dict | None = None,
              device_values: dict | None = None,
              global_locks: dict | None = None,
              device_locks: dict | None = None,
              department_values: dict | None = None,
              department_locks: dict | None = None) -> dict[str, dict[str, Any]]:
    """
    算出这台机器最终看到的每一项：值是多少、能不能自己改。

    优先级：这台机器的设置 > 所在部门的设置 > 全厂设置 > 代码里的默认值。锁也是同样的顺序，
    所以「全厂锁住、研发部放开」「研发部放开、这台再锁住」都能表达。
    """
    values = {**defaults(), **sanitize(global_values), **sanitize(department_values), **sanitize(device_values)}
    locks = {s.key: s.locked for s in SETTINGS}
    locks.update(sanitize_locks(global_locks))
    locks.update(sanitize_locks(department_locks))
    locks.update(sanitize_locks(device_locks))

    return {
        s.key: {
            "value": values[s.key],
            "locked": locks[s.key],
            "kind": s.kind,
            "title": s.title,
            "risk": s.risk,
            "default": s.default,
            **({"min": s.minimum, "max": s.maximum} if s.kind == "int" else {}),
        }
        for s in SETTINGS
    }


def describe() -> list[dict[str, Any]]:
    """给管理端用的条目清单，知道有哪些可配、默认锁不锁。"""
    return [
        {
            "key": s.key,
            "kind": s.kind,
            "default": s.default,
            "locked_by_default": s.locked,
            "title": s.title,
            "risk": s.risk,
        }
        for s in SETTINGS
    ]
