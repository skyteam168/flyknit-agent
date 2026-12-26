"""安全中心每一项的默认值、锁状态与合并规则。

最要紧的一条：员工不能自己关掉降低安全线的开关。
"""

from app.services import security_settings as ss


def test_only_harmless_items_are_unlocked_by_default():
    """默认放开的必须只有「改了也不降低安全线」的那几项。"""
    unlocked = {s.key for s in ss.SETTINGS if not s.locked}

    assert unlocked == {"auto_backup", "backup_quota_mb", "notifications", "notification_sound"}
    # 这几项要是默认放开，员工就能自己把管控关掉
    for key in ("sandbox", "delete_protection", "network_allowlist", "system_tools"):
        assert ss.BY_KEY[key].locked, key


def test_every_risky_item_explains_what_turning_it_off_costs():
    for s in ss.SETTINGS:
        if s.key == "notification_sound":
            continue  # 提示音开不开没有安全后果
        assert s.risk, f"{s.key} 没有写关掉的后果"


def test_unknown_keys_are_dropped():
    assert ss.sanitize({"sandbox": False, "made_up": 1}) == {"sandbox": False}
    assert ss.sanitize_locks({"sandbox": True, "made_up": True}) == {"sandbox": True}
    assert ss.sanitize(None) == {}


def test_numbers_are_clamped_to_their_range():
    assert ss.sanitize({"backup_quota_mb": 10})["backup_quota_mb"] == 64        # 下限
    assert ss.sanitize({"backup_quota_mb": 999999})["backup_quota_mb"] == 20480  # 上限
    assert ss.sanitize({"backup_quota_mb": "abc"})["backup_quota_mb"] == 512     # 垃圾值退回默认


def test_booleans_accept_the_shapes_json_arrives_in():
    assert ss.sanitize({"sandbox": "false"})["sandbox"] is False
    assert ss.sanitize({"sandbox": "on"})["sandbox"] is True
    assert ss.sanitize({"sandbox": 0})["sandbox"] is False


def test_a_machine_can_be_unlocked_without_unlocking_everyone():
    """这是「按机器单独授权」的核心用法：全厂锁住，单台放开。"""
    everyone = ss.effective(global_locks={"system_tools": True})
    assert everyone["system_tools"]["locked"] is True

    just_this_one = ss.effective(
        global_locks={"system_tools": True},
        device_locks={"system_tools": False},
    )
    assert just_this_one["system_tools"]["locked"] is False


def test_device_values_win_over_global_which_win_over_defaults():
    assert ss.effective()["backup_quota_mb"]["value"] == 512
    assert ss.effective(global_values={"backup_quota_mb": 1024})["backup_quota_mb"]["value"] == 1024
    assert ss.effective(
        global_values={"backup_quota_mb": 1024},
        device_values={"backup_quota_mb": 2048},
    )["backup_quota_mb"]["value"] == 2048


def test_effective_carries_what_the_ui_needs():
    item = ss.effective()["backup_quota_mb"]

    assert item["kind"] == "int"
    assert item["min"] == 64 and item["max"] == 20480
    assert item["title"] and item["risk"]
    assert ss.effective()["sandbox"]["kind"] == "bool"
    assert "min" not in ss.effective()["sandbox"]


def test_a_setting_only_exists_if_something_enforces_it():
    """
    每一项都要有客户端代码真的去读它。

    曾经有三项（system_tools / sandbox / command_policy）下发了、画出来了、
    常量也定义了，但没有任何代码读过——后台显示「系统级工具：已禁用」，而
    wmic 和 schtasks /create 照跑。显示为关、实际是开的开关比没有这个开关更糟。

    客户端那边 SecuritySwitchTests 有对应的一条；这里守住服务端这一侧的清单，
    加项时两边都会提醒你。
    """
    assert {s.key for s in ss.SETTINGS} == {
        "sandbox",
        "delete_protection",
        "network_allowlist",
        "system_tools",
        "auto_backup",
        "backup_quota_mb",
        "batch_delete_threshold",
        "notifications",
        "notification_sound",
        # 客户端 LearningPolicy 读这几项：复盘和 memory_write 按类别跳过
        "learn_preferences",
        "learn_facts",
        "learn_experience",
        "learn_episodes",
        "learn_skills",
        # 客户端读这两项决定 Agent 循环里的规划提醒、产出检查
        "plan_guidance",
        "verify_outputs",
        # 客户端 AgentHost.LongModeOn 读它：关掉后长任务模式打不开、已开的按普通任务跑
        "long_tasks",
        # 客户端 AgentHost.RunTokenLimit 读它：单次任务的 token 上限（万），长任务按 5 倍
        "run_token_budget",
        # 客户端 AgentHost.RefreshTaskBudget 读它：任务账本里每个新任务的 token 预算（同一串运行合计）
        "task_token_budget",
        # 客户端 AgentHost.ContextOptionsNow / HeadlessSession 读这两项：自动压缩线的「自动」档和员工能选到的上限（万）
        "context_compact_at",
        "context_compact_max",
        # 客户端 AgentHost.Watchdog 读这三项：看门狗开不开、提醒后自动停不停、多久没进展算可疑
        "watchdog",
        "watchdog_auto_stop",
        "watchdog_minutes",
        # 客户端 AgentHost.Router 读这三项：调度（钉钉追问归档、问进度、事件合并）、拆分建议、同时做几件
        "router",
        "router_split",
        "router_parallel",
        # 客户端 AgentHost.IsolationForAsync 读它：拆开的几件在独立的沙箱 / worktree 里各自改代码（C4）
        "isolated_writes",
        # 客户端 AgentHost.Teams 读前三项：团队模式开关、员工能否自建、成员上限；
        # 后两项由团队调度（TeamScheduler）读：同时干活的成员数、单次团队任务的 token 上限。服务端团队接口也按前三项拒收
        "teams",
        "team_create",
        "team_max_members",
        "team_parallel",
        "team_token_budget",
        # 客户端 AgentHost.SubtaskTokenCap 读它：派专家、开子代理时最多占多少；服务端子任务预算的取值范围跟着放宽
        "subtask_token_budget",
        # 服务端网关自己读（routers/gateway.py → services/dlp.py）：发给外部模型前脱敏，员工端绕不过去
        "dlp_enabled",
        "dlp_contacts",
        # 客户端 AgentHost 读它决定这一轮有没有浏览器工具
        "browser_tools",
        # 客户端 McpTool.Assess 读它：后台勾了「本任务内同意一次」的连接器，会删改数据的操作在本任务内同意一次即可
        "mcp_task_approval",
        # 服务端 user_connector_service 按它放行员工自己添加连接器；客户端 McpUserConnectorFeature 读它决定显不显示「添加连接器」
        "user_connectors",
        # 服务端 roaming_service 按它决定同一个人的电脑互不互相同步；客户端 RoamingSync 读它决定同不同步（docs/roaming.md）
        "roaming",
        # 服务端 roaming_service.memory_enabled 按它决定收不收、给不给长期记忆；客户端 RoamingFeature 读它决定显不显示「同步长期记忆」
        "roaming_memory",
        # 服务端 roaming_chat_service 按它决定收不收、给不给对话记录；客户端 RoamingFeature 读它决定显不显示「同步对话记录」
        "roaming_chats", "roaming_templates",
        # 客户端 ToolContext.TrustedWorkspace 读它：员工标的 AI 专用文件夹里普通操作不再逐个确认（Security/TrustedFolders.cs）
        "trusted_folders",
        # 客户端 AgentHost.Migration 读它：换电脑的迁移包（导出 / 导入对话、项目、定时任务）
        "data_migration",
        # 客户端 AgentHost.CreateDemonstrations 读它：演示一遍，AI 学会（录制只在员工电脑上，关着时没有入口）
        "demonstrations",
        # 客户端 AgentHost.Vault 读它：密码保管箱（账号存在员工电脑上，AI 登录时代填，见 docs/password-vault.md）
        "password_vault",
        # 自动审核：员工端 AgentHost 读它决定给不给任务配 AI 审核员；网关按它放行 guard 场景（test_auto_review.py）
        "auto_review",
        # 客户端 AgentHost.Desktop 读这两项：电脑操作开关、每一步都先确认（docs/computer-use.md）
        "computer_use",
        "computer_use_confirm_all",
        # 客户端 AgentHost.Desktop 读它：「指给我看」（只读 + 指，AI 不点，docs/computer-use.md 2.2）
        "computer_guide",
        # 客户端 AgentHost.Desktop 读它：看图识别界面（视觉兜底，docs/computer-use.md 2.3）
        "computer_vision",
        # 客户端读它决定能不能在后台启动命令（run_shell background=true、shell_output、shell_stop）
        "background_commands",
        # 客户端 AgentHost.DeveloperToolsFor 读它：grep、multi_edit、git_* 和 code 场景
        "developer_tools",
        # 客户端 SubAgentRunner.Enabled 读它：主助手有没有 spawn_agent
        "subagents",
        # 客户端 WorkspaceSnapshotRunExtension 读它：开发者工具的任务每轮开始前拍工作区快照（审计 S-04）
        "workspace_snapshots",
        # 客户端 ProjectRunExtension 读它：项目记忆（project_remember、项目里记下的给不给 AI）
        "project_memory",
        # 命令行 flyknit.exe（HeadlessAccess.Problem）读它：关着时 flyknit -p 和 flyknit acp 都不执行任务
        "cli_access",
        # 服务端 runner_service.may_dispatch 读它：派题、节点领题时按发起设备核对（执行池，docs/server-runner-design.md）
        "server_runner",
        # 客户端 AgentHost.Sandbox 读这几项：能不能开沙箱、容器能不能上网、出口能不能带 CI 配置、资源上限
        "sandbox_tasks",
        "sandbox_network",
        "sandbox_allow_ci_changes",
        "sandbox_cpus",
        "sandbox_memory_gb",
        # 客户端读这几项决定能选哪些语气、能不能锁屏运行
        "persona_playful",
        "persona_custom",
        "keep_awake",
        "keep_screen_on",
        # 客户端读这一项决定悬浮球菜单和快捷键里有没有「截图提问」
        "screenshot_ask",
        # 客户端读这一项决定主助手有没有 ask_expert（派遣专家）
        "expert_delegation",
        # 客户端读这一项决定 AI 有没有 ask_user（用选项向员工提问）
        "ask_user",
        # 客户端读这一项决定「会话信息」面板里员工能不能展开详细拆分
        "context_details",
        # 服务端分享接口读这两项（routers/shares.py → services/share_service.py）：能不能分享对话、能不能分享到部门外。
        # 员工端不读，按 /shares/status 的回应显示按钮
        "conversation_share",
        "share_outside_department",
        # 同上：分享时能不能带附件、单个附件多大（按分享人的电脑算）
        "share_attachments",
        "share_attachment_mb",
        # 服务端生图接口读这两项（routers/images.py）：能不能生图、每台电脑每天最多几张。
        # 员工端不读，按 /images/status 的回应决定有没有 generate_image 工具
        "image_generation",
        "image_daily_limit",
        # 服务端录音纪要接口读这两项（routers/speech.py 的 /speech/realtime、/speech/meeting-status）：能不能录、每天转写多少分钟。
        # 员工端不读，按 /speech/meeting-status 的回应决定有没有「录音纪要」入口
        "meeting_minutes",
        "meeting_daily_minutes",
        # 同上：语音对话（/speech/realtime?purpose=voice、/speech/voice-status），转写时长和录音纪要共用
        "voice_chat",
        # 客户端 AgentHost 读这两项（Core/Voice/VoiceFeature 的 VoiceExtras）：浮层关着时听不听唤醒词、能不能说「确认」代替点按钮
        "voice_wake_word",
        "voice_confirm",
        # 服务端 /agent/poll 读它（按这台电脑的部门 / 单台设置），回应里的 self_update 决定运维代理
        # 能不能把自己换成新版本（Flyknit.Agent Worker）。员工端不读，只在安全中心里显示
        "agent_self_update",
    }
