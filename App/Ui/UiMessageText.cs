using System.Globalization;
using System.Text.RegularExpressions;
using LMUPowerPack.Domain;
using LMUPowerPack.Persistence;
using LMUPowerPack.Settlement.Career;
using LMUPowerPack.Settlement.Content;
using LMUPowerPack.App.Ui;

namespace LMUPowerPack.Ui;

/// <summary>
/// Display-time Chinese rendering for player-visible messages that production code builds once and
/// caches (service reasons, operation errors, connection and recovery notices). English is the
/// source language. Only exactly known messages, known fixed prefixes plus an untouched dynamic
/// remainder, or known fixed templates are translated; every other message — including user text,
/// file paths and exception details — is returned unchanged. The result is presentation only: never
/// use it for a decision, service call, comparison or persisted document.
/// </summary>
public static class UiMessageText
{
    private static readonly Regex Placeholder = new(@"\{(\d+)\}", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> Exact = new(StringComparer.Ordinal)
    {
        ["The stored run is terminal; result observation cannot reopen it without a verified continuation."] = "此赛事记录已停止，普通结果检查无法重新开启；需要已核验的续跑记录。",
        ["Results are not complete yet. Collected sessions and saves are retained. Continue the weekend in LMU or check again later."] = "成绩尚未齐全，已记录的节次和存档会保留。可以继续赛事周末，或稍后再次检查。",
        ["Results are not complete yet. Continue the weekend in LMU or check again later."] = "成绩尚未齐全，可以在 LMU 继续赛事周末，或稍后再次检查。",
        ["Practice loaded. Click Drive yourself in LMU, then return to check the result."] = "练习已加载。请在 LMU 手动开始驾驶，结束后返回检查成绩。",
        ["Placement loaded. Click Drive yourself in LMU, then return to check the result."] = "定级赛已加载。请在 LMU 手动开始驾驶，结束后返回检查成绩。",
        ["Saved weekend loaded. Click Drive yourself in LMU; return to check results."] = "已加载保存的赛事周末。请在 LMU 手动开始驾驶，结束后返回检查成绩。",
        ["This weekend is loaded in LMU. Click Drive yourself; return to the app to check results."] = "此周末已在 LMU 加载。请手动开始驾驶，结束后返回 App 检查成绩。",
        ["Observation paused. You can start another weekend from LMU's main menu."] = "等待已停止，返回 LMU 主菜单后即可开始下一场比赛。",
        // Connection state.
        [LMUPowerPack.Lmu.LmuProcessProtection.ProtectedMessage] = "检测到 LMU 正在使用 Easy Anti-Cheat，此受保护实例无法使用自动赛事加载。请自行关闭 LMU，再通过 PowerPack 的“启动 LMU”进行离线生涯。联机游戏请从 Steam 启动。",
        [LMUPowerPack.Lmu.LmuProcessProtection.AccessDeniedMessage] = "PowerPack 无法访问 LMU 进程，可能与反作弊保护或权限级别不同有关。请自行关闭 LMU，再通过 PowerPack 的“启动 LMU”进行离线生涯。联机游戏请从 Steam 启动。",
        ["LMU is not connected."] = "LMU 未连接。",
        ["LMU is not connected. Car selection and session actions are disabled. Start LMU; PowerPack will check again."] =
            "LMU 未连接。赛车选择和节次操作已禁用。请启动 LMU；PowerPack 会再次检查。",
        ["LMU connected. Refreshing track and vehicle availability…"] = "LMU 已连接。正在刷新赛道和车辆可用性…",
        [LmuConnectionGate.CatalogRefreshedMessage] =
            "LMU 已连接 · 可用性已刷新。开始节次仍需即时资产检查。",
        ["Connection check canceled. Availability is not verified."] = "连接检查已取消。可用性未经验证。",
        ["LMU connection has not been checked. Start LMU to select a car or start a session."] =
            "尚未检查 LMU 连接。请启动 LMU 以选择赛车或开始节次。",
        ["Refreshing LMU catalog…"] = "正在刷新 LMU 目录…",
        ["LMU catalog refreshed"] = "LMU 目录已刷新",
        ["LMU availability not verified"] = "LMU 可用性未经验证",

        // Resume state and observation.
        ["Save availability has not been checked."] = "尚未检查存档可用性。",
        ["Saved progress is available. Continue this race from the event panel."] = "有可用的已保存进度。请从赛事面板继续此场比赛。",
        ["No saved race is available. Start a new weekend; previous recorded results are kept."] =
            "没有可用的比赛存档。请开始新的赛事周末；此前记录的成绩将保留。",
        ["No active execution with a frozen save baseline is available."] = "没有带冻结存档基准的活动执行。",
        ["This attempt has no persisted LMU uniqueSessionID; saves are not adopted by track and car alone."] =
            "此尝试没有已持久化的 LMU uniqueSessionID；不会仅凭赛道和赛车采用存档。",
        ["Synthetic fixture careers never enter the formal resume path."] = "集成测试生涯不会进入正式继续比赛流程。",
        ["No active formal pre-race binding exists."] = "不存在活动的正式赛前绑定。",
        ["No dispatch execution is linked to the active binding."] = "活动绑定未关联任何调度执行。",
        ["The execution is not bound to the active attempt/binding in the checked snapshot."] =
            "在检查的快照中，该执行未绑定到活动尝试/绑定。",
        ["The attempt already has a terminal audit, receipt, qualifying-end proof or finality; none is restored by observation."] =
            "此尝试已有最终审计、回执、排位结束证明或最终性；监听不会恢复其中任何内容。",
        ["The latest run matches the frozen execution exactly. Loading requires a separate guarded confirmation; observation restores no proof or award."] =
            "最新运行与冻结执行完全匹配。加载需要单独的受保护确认；监听不会恢复证明或奖励。",
        ["The latest run matches the frozen execution exactly but is interrupted. Loading requires a separate guarded confirmation; observation restores no proof or award."] =
            "最新运行与冻结执行完全匹配但已中断。加载需要单独的受保护确认；监听不会恢复证明或奖励。",
        ["The latest run is still executing in another operation/process; it is not adopted by observation."] =
            "最新运行仍在另一操作/进程中执行；监听不会采用它。",
        ["The latest run is terminal; observation does not recreate proof, finality or rewards."] =
            "最新运行已终止；监听不会重建证明、最终性或奖励。",
        ["The latest run does not match the frozen execution/binding identity."] = "最新运行与冻结执行/绑定身份不匹配。",
        ["A different latest run replaced the career's bound run; observed candidates are not adopted."] =
            "另一个最新运行替换了该生涯的绑定运行；不会采用观察到的候选。",
        ["The bound run is missing but prior candidates are retained; no reload or proof recovery is inferred."] =
            "绑定运行缺失，但先前候选已保留；不会推断重新加载或恢复证明。",

        // Official save/resume action reasons.
        ["Refresh saves in this app session before loading. After a submitted or uncertain load, inspect LMU before refreshing."] =
            "加载前请先在本应用会话中刷新存档。已提交或结果不确定的加载之后，请先检查 LMU 再刷新。",
        ["This session/attempt already has a terminal decision, or is not active."] = "此节次/尝试已有最终决定，或不再活动。",
        ["Record a resume baseline before loading or continuing manually."] = "加载或手动继续前，请先记录继续比赛基准。",
        ["Baseline recorded. Load the confirmed save, or load it manually in LMU; then capture new resumed XML."] =
            "基准已记录。请加载已确认的存档，或在 LMU 中手动加载；然后采集新的继续比赛 XML。",
        ["Resume evidence retained. Assess finality next; no reward is authorized here."] =
            "继续比赛证据已保留。接下来请评估最终性；此处不授权任何奖励。",
        ["Save in LMU first, then refresh and preserve the matching save. No result XML is needed to load it."] =
            "请先在 LMU 中保存，然后刷新并保留匹配的存档。加载该存档不需要成绩 XML。",
        ["Keep a unique matching save with Save progress first, or assess the normal finish evidence."] =
            "请先通过“保留存档进度”保留唯一匹配的存档，或评估正常完赛证据。",

        // Official operations.
        ["Wait for LMU setup/loading to finish before refreshing saves."] = "请等待 LMU 设置/加载完成后刷新存档。",
        ["Refresh the save list before recording a decision."] = "记录决定前请先刷新存档列表。",
        ["Begin resume observation before capturing resumed evidence."] = "采集继续比赛证据前，请先开始继续比赛监听。",
        ["The load confirmation is stale or the resume baseline/save is unavailable. Refresh first."] =
            "加载确认已过期，或继续比赛基准/存档不可用。请先刷新。",
        ["Saved-race loading is not configured."] = "未配置比赛存档加载。",
        ["No exactly linked, native-bound weekend is available to continue."] = "没有可继续的、精确关联且已绑定原生的赛事周末。",
        ["LMU live-state checking is unavailable. Nothing was changed."] = "LMU 实时状态检查不可用。未更改任何内容。",
        ["The active weekend changed while checking LMU. Click Continue again."] = "检查 LMU 时活动赛事周末已改变。请再次点击继续。",
        ["Result observation is not configured. Nothing was changed."] = "未配置成绩监听。未更改任何内容。",
        ["Another app operation is running. Wait before continuing this weekend."] = "另一项应用操作正在运行。请等待后再继续此赛事周末。",
        ["This weekend is ready in LMU. Result observation is active; click Drive in LMU to continue driving."] =
            "此赛事周末已在 LMU 中就绪。成绩监听已启用；请在 LMU 中点击驾驶以继续。",
        ["Saved-weekend loading is unavailable. No new weekend was started."] = "赛事周末存档加载不可用。未开始新的赛事周末。",
        ["The active weekend changed. No save was loaded."] = "活动赛事周末已改变。未加载任何存档。",
        ["No unique matching save is available. Save this weekend in LMU before exiting; no new race was created."] =
            "没有唯一匹配的存档可用。退出前请先在 LMU 中保存此赛事周末；未创建新比赛。",
        ["More than one session save matches this weekend. No save was chosen automatically."] =
            "有多个节次存档匹配此赛事周末。未自动选择存档。",
        ["Select or create a formal career first."] = "请先选择或创建正式生涯。",
        ["The formal career does not exist."] = "正式生涯不存在。",
        ["The formal career has no active pre-race binding."] = "正式生涯没有活动的赛前绑定。",
        ["Review service is not configured."] = "未配置审查服务。",
        ["Review evidence checked. No settlement, points or rewards were authorized."] = "审查证据已核验。未授权结算、积分或奖励。",
        ["Review decision recorded only. No settlement, points or rewards were authorized."] = "仅记录了审查决定。未授权结算、积分或奖励。",
        ["The operation was cancelled; no success was recorded."] = "操作已取消；未记录成功。",

        // Finality/service block reasons shown with the interruption panel.
        ["A non-empty RequestId is required."] = "需要非空 RequestId。",
        ["The RequestId was already used by a different finality operation."] = "该 RequestId 已被另一最终性操作使用。",
        ["The RequestId was already used with different save-refresh semantics."] = "该 RequestId 已用于不同的存档刷新语义。",
        ["The RequestId was already used for a different save decision."] = "该 RequestId 已用于不同的存档决定。",
        ["The RequestId was already used with different observation semantics."] = "该 RequestId 已用于不同的监听语义。",
        ["The RequestId was already used for a different resume capture."] = "该 RequestId 已用于不同的继续比赛采集。",
        ["The RequestId was already used with different finality semantics."] = "该 RequestId 已用于不同的最终性语义。",
        ["The formal career changed; reload before refreshing saves."] = "正式生涯已更改；请重新加载后再刷新存档。",
        ["The formal career changed; reload before deciding."] = "正式生涯已更改；请重新加载后再记录决定。",
        ["The formal career changed; reload before beginning observation."] = "正式生涯已更改；请重新加载后再开始监听。",
        ["The formal career changed; reload before capturing resume evidence."] = "正式生涯已更改；请重新加载后再采集继续比赛证据。",
        ["The formal career changed; reload before assessing finality."] = "正式生涯已更改；请重新加载后再评估最终性。",
        ["The execution eligibility changed; reload before refreshing saves."] = "执行资格已更改；请重新加载后再刷新存档。",
        ["The execution eligibility changed; reload before deciding."] = "执行资格已更改；请重新加载后再记录决定。",
        ["The execution eligibility changed; reload before observing."] = "执行资格已更改；请重新加载后再监听。",
        ["The execution eligibility changed; reload before capturing."] = "执行资格已更改；请重新加载后再采集。",
        ["The execution eligibility changed; reload before assessing."] = "执行资格已更改；请重新加载后再评估。",
        ["The SessionId does not belong to the active binding."] = "SessionId 不属于活动绑定。",
        ["The refresh is missing or not the latest for this session."] = "此节次的刷新缺失或不是最新。",
        ["Return to LMU's main menu before recording a save decision."] = "请返回 LMU 主菜单后再记录存档决定。",
        ["Return to LMU's main menu before recording a new resume baseline."] = "请返回 LMU 主菜单后再记录新的续档基准。",
        ["Check this weekend's resumed results before settling."] = "请先检查本赛事周末续档后的成绩，再进行结算。",
        ["Only older retained checkpoints are available."] = "目前只能找到较早保留的存档，最近的存档不可用。",
        ["A normal finality decision already exists for this session."] = "此节次已有正常最终性决定。",
        ["A user-confirmed FinalDnf already exists for this attempt."] = "此尝试已有用户确认的最终 DNF。",
        ["SaveProgress requires one unique structured mid-session save."] = "保留存档进度需要唯一的结构化中途存档。",
        ["FinalDnf requires a complete, successful save enumeration with no candidate."] = "最终 DNF 需要完整成功的存档枚举且没有候选。",
        ["The save enumeration is incomplete or corrupt; no decision is allowed."] = "存档枚举不完整或已损坏；不允许记录决定。",
        ["The save set changed since the refresh; refresh again before deciding."] = "存档集自刷新后已更改；请再次刷新后再记录决定。",
        ["The selected save no longer matches the refreshed content."] = "所选存档不再匹配刷新后的内容。",
        ["The selected save changed after the scan; refresh again."] = "所选存档在扫描后已更改；请再次刷新。",
        ["A save candidate appeared after the refresh; FinalDnf is no longer allowed."] = "刷新后出现了存档候选；不再允许最终 DNF。",
        ["The frozen results root is not available; collect evidence before resuming."] = "冻结的成绩根目录不可用；继续前请先采集证据。",
        ["The results enumeration is incomplete; no observation baseline was stored."] = "成绩枚举不完整；未存储继续比赛基准。",
        ["Multiple original XML files match this native load; resolve the ambiguity before loading."] = "多个原始 XML 文件匹配此次原生加载；请先解决歧义再加载。",
        ["An explicit RequestId and observation id are required."] = "需要显式 RequestId 和监听基准 ID。",
        ["The observation is missing or not the latest for this session."] = "此节次的监听缺失或不是最新。",
        ["A resume branch requires at least one SaveProgress decision."] = "继续比赛分支至少需要一个保留存档进度决定。",
        ["Confirm loading the exact native save before capturing resumed XML."] = "采集继续比赛 XML 前，请确认加载精确的原生存档。",
        ["A resume merge requires an explicit frozen layout mapping."] = "继续比赛合并需要显式冻结布局映射。",
        ["The frozen results root is missing."] = "缺少冻结的成绩根目录。",
        ["The results enumeration is incomplete; resume evidence was not captured."] = "成绩枚举不完整；未采集继续比赛证据。",
        ["No new or changed result XML appeared after the observation baseline."] = "监听基准之后没有出现新的或已更改的成绩 XML。",
        ["No changed result XML matches the frozen player, vehicle, track and session identity."] = "没有已更改的成绩 XML 匹配冻结的车手、车辆、赛道和节次身份。",
        ["A changed result precedes every SaveProgress checkpoint."] = "已更改的成绩早于所有保留存档进度检查点。",
        ["The observation is missing or not the latest; capture was not stored."] = "监听缺失或不是最新；未存储采集结果。",
        ["This observation already has a resume branch."] = "此监听已有继续比赛分支。",
        ["Normal finality requires the bound Race session."] = "正常最终性需要绑定的正赛节次。",
        ["An unresolved review conflict or rejection blocks normal finality."] = "未解决的审查冲突或拒绝会阻止正常最终性。",
        ["A SaveProgress decision requires a captured resume branch before normal finality."] = "保留存档进度决定需要先采集继续比赛分支，才能进行正常最终性。",
        ["Normal finality requires exactly one collected Race candidate."] = "正常最终性需要恰好一个已采集的正赛候选。",
        ["The resume branch head changed; capture finality cannot be stored."] = "继续比赛分支头已更改；无法存储采集最终性。",

        // App-level start/close/practice messages.
        ["Choose an owned GT3 from this event's season before starting."] = "开始前请选择本赛事赛季中已拥有的 GT3。",
        ["The series' locked GT3 is unavailable. Check its ownership in LMU."] = "系列赛锁定的 GT3 不可用。请在 LMU 中检查其拥有情况。",
        ["This series round has no frozen dispatch mapping. It cannot be started from a different content profile."] =
            "此系列赛轮次没有冻结的调度映射，无法从其他内容配置启动。",
        ["Return to LMU's main menu before starting a new weekend. Your current race has not been changed."] =
            "开始新赛事周末前，请返回 LMU 主菜单。当前比赛未被更改。",
        ["Start LMU and choose an owned GT3 car before starting a new weekend."] = "开始新赛事周末前，请启动 LMU 并选择已拥有的 GT3 赛车。",
        ["Checking LIVE LMU ownership…"] = "正在检查 LMU 实时拥有情况…",
        ["LMU settings are unavailable."] = "LMU 设置不可用。",
        ["The series' locked car is unavailable."] = "系列赛锁定的赛车不可用。",
        ["This series' content is unavailable. Practice cannot substitute a different event."] = "此系列赛的内容不可用。练习不能替换为其他赛事。",
        ["Practice loaded. Click Drive in LMU. Practice does not change safety rating or stars."] =
            "练习已加载。请在 LMU 中点击驾驶。练习不会改变安全评分或星数。",
        ["Preparing practice in LMU… Practice does not change safety rating or stars."] =
            "正在 LMU 中准备练习… 练习不会改变安全评分或星数。",
        ["Practice is disabled by the central dispatch capability; no profile, ownership read, bridge probe or mutation is allowed."] =
            "中央调度功能已禁用练习；不允许读取配置或拥有情况、探测桥接或执行变更。",
        ["The Practice service is disposed."] = "练习服务已释放。",
        ["A Practice start is already in progress; wait for it to finish or cancel it before starting another."] =
            "练习正在启动；请等待完成或取消后再启动另一个。",
        ["A Practice cancel control is still completing; retry after it finishes."] = "练习取消操作仍在完成中；请稍后重试。",
        ["Practice start was cancelled during preflight; no run was created."] = "练习启动在预检期间被取消；未创建运行。",
        ["Practice length must be a positive duration that encodes to at least one whole minute."] =
            "练习时长必须为正值，且至少编码为一整分钟。",
        ["The reviewed dispatch profile is missing."] = "缺少已审阅的调度配置。",
        ["The reviewed dispatch profile has no exact LMU mapping."] = "已审阅的调度配置没有精确的 LMU 映射。",
        ["The reviewed execution profile has no session conditions for a Practice run."] = "审阅的执行配置没有练习运行的节次条件。",
        ["Choose a car before starting practice."] = "开始练习前请选择赛车。",
        ["Practice finished. No progress, evidence archive, formal binding or settlement was saved."] =
            "练习已结束。未保存进度、证据归档、正式绑定或结算。",
        ["LMU's idle state could not be confirmed. Practice was not started."] = "无法确认 LMU 空闲状态。练习未开始。",
        ["LMU did not respond. Check the game before starting practice."] = "LMU 未响应。开始练习前请检查游戏。",
        ["Save the current formal weekend in LMU before starting practice. Its recorded results will be kept."] =
            "开始练习前，请在 LMU 中保存当前正式赛事周末。其已记录成绩将保留。",
        ["Return to LMU's main menu before starting practice. The current formal race will not be interrupted."] =
            "开始练习前请返回 LMU 主菜单。当前正式比赛不会被打断。",
        ["The formal weekend is still unresolved. Save it and return to LMU's main menu before starting practice."] =
            "正式赛事周末仍未解决。请先保存并返回 LMU 主菜单，再开始练习。",
        ["The LIVE ownership proof expired or no longer matches before the run could start; no run was persisted and the bridge was not contacted."] =
            "开始运行前，LIVE 拥有情况证明已过期或不再匹配；未持久化运行，也未联系桥接。",
        ["Observation paused; the attempt and saved progress are unchanged."] = "监听已暂停；尝试和已保存进度未改变。",
        ["This weekend has results awaiting settlement. You can settle them in Results or abandon the weekend."] =
            "本赛事周末有待结算的成绩。可前往成绩页面结算，或放弃本周末。",
        ["Career created at R 2.50 with 0 stars. Select it to complete placement or confirm manual AI."] =
            "生涯已创建，初始为 R 2.50 和 0 星。选择该生涯以完成定级或确认手动 AI。",
        ["Checking this weekend in LMU…"] = "正在 LMU 中检查此赛事周末…",
        ["Wait for the current app operation to finish, then click Continue weekend."] =
            "请等待当前应用操作完成，然后点击继续赛事周末。",
        ["Enter a name between 1 and 64 characters."] = "请输入 1 到 64 个字符的名称。",
        ["Enter a manual AI strength from 75 to 100."] = "请输入 75 到 100 的手动 AI 强度。",

        // Career projection block reasons (event panel / start dialog).
        ["Complete career details and placement, or confirm manual initial AI first."] = "请先完成生涯详情和定级，或确认手动初始 AI。",
        ["Race start requires the event's reviewed exact track, session scene and player identity, plus an owned GT3 from the event's season."] =
            "开始比赛需要该赛事审阅的精确赛道、节次场景和车手身份，以及本赛事赛季中已拥有的 GT3。",
        ["This weekend's results are recorded. Open Results and select Settle results."] =
            "本赛事周末的成绩已记录。打开成绩页面并点击「结算成绩」。",
        ["This weekend is in progress. After driving in LMU, check its results in PowerPack."] =
            "本赛事周末正在进行。完成 LMU 驾驶后，在 PowerPack 中检查成绩。",
        ["Race start is disabled by the production activation guard."] = "比赛开始已被生产启用保护禁用。",
        ["Ready to load this weekend."] = "已准备好加载本赛事周末。",
        ["Start qualifying and race with your selected GT3. Enrollment is handled automatically."] =
            "使用所选 GT3 开始排位赛和正赛。参赛会自动处理。",
        ["Enroll this formal career before starting."] = "开始前请先报名此正式生涯。",
        ["This attempt has no persisted LMU uniqueSessionID. Unrelated saves cannot supply its identity."] =
            "此尝试没有已持久化的 LMU uniqueSessionID。无关存档无法提供其身份。",
        ["Settlement requires results linked to this attempt's native weekend, a verified final race outcome and complete safety facts. Captured evidence alone does not award stars or safety points."] =
            "结算需要与本尝试原生的赛事周末关联的成绩、已核验的最终比赛结果和完整的安全事实。仅采集证据不会授予星数或安全评分。",
        ["This isolated test content cannot enroll a formal career."] = "此隔离测试内容无法报名正式生涯。",
        ["This isolated test record cannot enroll in the formal event. Select or create a formal career instead."] =
            "此隔离测试记录无法报名正式赛事。请选择或创建正式生涯。",
        ["Create or select a formal career before checking LMU availability."] = "检查 LMU 可用性前，请先创建或选择正式生涯。",
        ["Another formal career already has an active event. Finish or reconcile it before enrolling here."] =
            "另一个正式生涯已有活动赛事。请先完成或核对后再在此报名。",
        ["Another event attempt is active in this formal career. Finish or reconcile it before enrolling here."] =
            "此正式生涯中另一个赛事尝试仍在活动。请先完成或核对后再在此报名。",
        ["This event is already enrolled for the selected formal career."] = "所选正式生涯已报名此赛事。",
        ["Complete career details and initial AI before enrolling."] = "报名前请完成生涯详情和初始 AI。",
        ["Meet this event's license, claimed-star and prerequisite requirements before entering."] =
            "进入前请满足此赛事的执照、已获星数和前置条件。",

        // Session availability reasons cached before display (session dialog / event detail).
        ["Start LMU to begin a session."] = "启动 LMU 以开始节次。",
        ["The series' locked GT3 is not available in this season's LMU garage."] = "系列赛锁定的 GT3 不在本赛季的 LMU 车库中。",
        ["Choose an owned GT3 from this event's season using GT3 CAR above."] = "请在上方的 GT3 赛车菜单中选择本赛事赛季中已拥有的车型。",
        ["No formal career is selected."] = "未选择正式生涯。",

        // Content editor (source messages are cached; translation happens when shown).
        ["Unsaved changes"] = "有未保存修改",
        ["Node deleted from the draft; not yet saved"] = "节点已从草稿删除，尚未保存",
        ["New node is not saved yet"] = "新节点尚未保存",
        ["JSON saved. The career map and new races now use this configuration."] = "JSON 已保存，生涯地图和新比赛已使用此配置。",
        ["Reloaded from disk."] = "已从磁盘重载。",

        // Save-match reason text (displayed with the session).
        ["match input is required"] = "需要匹配输入",
        ["incomplete match identity"] = "匹配身份不完整",
        ["unknown session kind"] = "未知的节次类型",
        ["missing attempt start"] = "缺少尝试开始时间",
        ["explicit mapping is incomplete"] = "显式映射不完整",
        ["snapshot is missing"] = "缺少快照",
        ["snapshot is corrupt"] = "快照已损坏",
        ["snapshot is incomplete"] = "快照不完整",
        ["snapshot is not complete"] = "快照未完成",
        ["snapshot timestamp is missing"] = "缺少快照时间戳",
        ["snapshot completion timestamp is missing"] = "缺少快照完成时间戳",
        ["snapshot window is invalid"] = "快照时间窗口无效",
        ["snapshot digest is missing"] = "缺少快照摘要",
        ["snapshot has duplicate entries"] = "快照包含重复条目",
        ["pre-run baseline is missing"] = "缺少运行前基准",
        ["baseline is incomplete"] = "基准不完整",
        ["baseline is after attempt start"] = "基准晚于尝试开始时间",
        ["baseline root differs"] = "基准根目录不一致",
        ["baseline has duplicate entries"] = "基准包含重复条目",
        ["a potentially relevant save is corrupt"] = "可能相关的存档已损坏",
        ["a potentially relevant save is incomplete or conflicting"] = "可能相关的存档不完整或存在冲突",
        ["no eligible mid-session save; all entries safely classified"] = "没有符合条件的中途存档；所有条目均已安全分类",

        // Enum and status labels shown by the interruption panel.
        ["Practice"] = "练习",
        ["Qualifying"] = "排位赛",
        ["Race"] = "正赛",
        ["SaveProgress"] = "保留存档进度",
        ["FinalDnf"] = "最终 DNF",
        ["UniqueMatch"] = "唯一匹配",
        ["NoMatch"] = "无匹配",
        ["Ambiguous"] = "多个匹配",
        ["Incomplete"] = "不完整",
        ["Corrupt"] = "损坏",
        ["Unchecked"] = "未检查",
        ["None"] = "无",
        ["Finished Normally"] = "正常完赛",
        ["Unavailable"] = "不可用",
        ["NoBinding"] = "无绑定",
        ["NoExecution"] = "无执行",
        ["RunMissing"] = "运行缺失",
        ["LatestRunReplaced"] = "最新运行已替换",
        ["CandidateRetained"] = "候选已保留",
        ["IdentityConflict"] = "身份冲突",
        ["AwaitingResult"] = "等待成绩",
        ["Interrupted"] = "已中断",
        ["InProgress"] = "进行中",
        ["Terminal"] = "已终止"
    };

    // Longest first so a more specific sentence wins over a shorter prefix of it.
    private static readonly (string English, string Chinese)[] Prefixes = new (string English, string Chinese)[]
    {
        ("This series requires every round's track. Unavailable: ", "本系列需要拥有全部分站赛道。当前不可用："),
        ("Required track DLC is missing: ", "缺少所需的赛道 DLC："),
        ("LMU track unavailable: ", "LMU 赛道不可用："),
        ("Track not owned · ", "未拥有赛道 · "),
        // App-generated errors that append service/exception detail.
        ("The failed start was discarded. You can start again. ", "启动失败的尝试已丢弃，可以直接重新开始。"),
        ("Practice completed, but its result summary could not be saved. ", "练习已完成，但无法保存成绩摘要。"),
        ("Saved practice summaries could not be read. ", "无法读取已保存的练习摘要。"),
        ("Could not start a new weekend. Recorded results are kept. ", "无法开始新赛事周末，已记录的成绩将保留。"),
        ("The previous weekend could not be inspected. Nothing was changed. ", "无法检查上一次赛事周末。未更改任何内容。"),
        ("Formal career data could not be read. No formal career was changed. ", "无法读取正式生涯数据。未更改任何正式生涯。"),
        ("Formal career data could not be refreshed. No data was changed. ", "无法刷新正式生涯数据。未更改任何数据。"),
        ("That formal career could not be read. No data was changed. ", "无法读取该正式生涯。未更改任何数据。"),
        ("Practice failed; game state may have changed. ", "练习失败；游戏状态可能已改变。"),
        ("Session checks failed. Nothing was loaded. ", "赛事检查失败，未加载任何内容。"),
        ("Could not inspect the previous weekend: ", "无法检查上一次赛事周末："),
        ("LMU availability is not verified. Car selection and session actions are disabled. ",
            "LMU 可用性未经验证。赛车选择和节次操作已禁用。"),
        ("Save availability could not be confirmed. ", "无法确认存档可用性。"),
        ("Save scan failed. No new attempt is authorized. ", "存档扫描失败。未授权新的尝试。"),
        ("Resume identity could not be read: ", "无法读取继续比赛身份："),
        ("Read-only resume check failed: ", "只读继续检查失败："),
        ("Recovery check failed: ", "恢复检查失败："),
        ("Car preference could not be saved. ", "无法保存赛车偏好。"),
        ("Explicit reviewed execution mapping is not ready: ", "显式审阅的执行映射尚未就绪："),
        ("LIVE LMU did not verify the exact season/track/car ownership: ", "LIVE LMU 未验证精确的赛季/赛道/赛车拥有情况："),
        ("unique eligible mid-session save ", "唯一匹配的会话中存档 "),
        ("Changes were not applied: ", "修改未应用："),
        ("Not deleted: ", "未删除："),
        ("Not saved: ", "未保存："),
        ("Reload failed; current content was kept: ", "重载失败，保留当前内容："),

        // Controller operation failures; the operation name is a fixed constant per action.
        ("continue weekend failed: ", "继续赛事周末失败："),
        ("load saved race failed: ", "加载比赛存档失败："),
        ("verify reviews failed: ", "核验审查失败："),
        ("review decision failed: ", "审查决定失败："),
        ("capture failed: ", "采集证据失败："),
        ("finality failed: ", "评估最终性失败："),
        ("observe failed: ", "记录继续比赛基准失败："),
        ("refresh failed: ", "刷新失败："),
        ("decide failed: ", "记录决定失败："),
        ("select failed: ", "选择失败："),
        ("create failed: ", "创建失败："),
        ("start failed: ", "开始失败："),
        ("load failed: ", "加载失败：")
    }.OrderByDescending(rule => rule.English.Length).ToArray();

    private static readonly (string English, string Chinese)[] Templates = new (string English, string Chinese)[]
    {
        ("Round settled. {0} points recorded; start round {1} when ready.",
            "本轮已结算。已记录 {0} 分；准备好后开始第 {1} 轮。"),
        ("Could not save this draft ({0}). {1} No success was recorded. Check the local storage file: {2}",
            "无法保存此草稿（{0}）。{1} 未记录成功。请检查本地存储文件：{2}"),
        ("Could not switch the selected draft ({0}). {1}", "无法切换所选草稿（{0}）。{1}"),
        ("The reviewed profile version '{0}' is not the supported '{1}'.",
            "审阅的配置版本“{0}”不是受支持的“{1}”。"),
        ("Practice run {0} did not complete: {1}", "练习运行 {0} 未完成：{1}"),
        ("Formal career '{0}' has an active attempt; practice cannot start until it is resolved.",
            "正式生涯“{0}”有活动尝试；在解决前无法开始练习。"),
        ("{0} eligible mid-session saves", "{0} 个符合条件的中途存档")
    };

    /// <summary>
    /// Returns the Chinese display form of a known source message. Any message that is not a known
    /// exact value, prefix or template — user text, paths, arbitrary exception text — is returned
    /// unchanged, and English always returns the source verbatim.
    /// </summary>
    public static string Translate(string? message, UiLanguage language)
    {
        if (string.IsNullOrEmpty(message) || language != UiLanguage.Chinese) return message ?? string.Empty;
        if (Exact.TryGetValue(message, out var exact)) return exact;
        foreach (var (english, chinese) in Templates)
            if (TryApplyTemplate(english, chinese, message, out var formatted)) return formatted;
        foreach (var (english, chinese) in Prefixes)
            if (message.StartsWith(english, StringComparison.Ordinal)) return chinese + message[english.Length..];
        return message;
    }

    /// <summary>Convenience overload for components that already inject <see cref="UiText"/>.</summary>
    public static string Translate(string? message, UiText text) => Translate(message, text.Language);

    public static string SessionKindLabel(SessionKind kind, UiLanguage language) =>
        Translate(kind.ToString(), language);

    public static string SaveOutcomeLabel(string? outcome, UiLanguage language) =>
        Translate(string.IsNullOrWhiteSpace(outcome) ? "Unchecked" : outcome, language);

    public static string SaveDecisionLabel(OfficialSaveDecisionKind? decision, UiLanguage language) =>
        decision is null ? Translate("None", language) : Translate(decision.Value.ToString(), language);

    public static string FinishStatusLabel(string? finishStatus, UiLanguage language) =>
        Translate(string.IsNullOrWhiteSpace(finishStatus) ? "None" : finishStatus, language);

    public static string ResumeStatusLabel(CareerResumeObservationStatus status, UiLanguage language) =>
        Translate(status.ToString(), language);

    /// <summary>
    /// Explicit display label for a persisted career AI provenance value ("Manual"/"Placement").
    /// The stored string is never changed; unknown or custom provenance is shown verbatim, and the
    /// generic <see cref="Translate"/> path deliberately does not translate these words.
    /// </summary>
    public static string AiSourceLabel(string? source, UiLanguage language)
    {
        if (string.IsNullOrWhiteSpace(source)) return "";
        if (language != UiLanguage.Chinese) return source;
        return source switch
        {
            "Manual" => "手动",
            "Placement" => "定级",
            _ => source
        };
    }

    /// <summary>Typed overload for callers that hold the provenance enum instead of the stored string.</summary>
    public static string AiSourceLabel(AiSource source, UiLanguage language) =>
        AiSourceLabel(source.ToString(), language);

    private static bool TryApplyTemplate(string english, string chinese, string message, out string result)
    {
        result = "";
        var matches = Placeholder.Matches(english);
        if (matches.Count == 0) return false;
        var segments = new string[matches.Count + 1];
        var last = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            if (int.Parse(matches[i].Groups[1].Value, CultureInfo.InvariantCulture) != i) return false;
            segments[i] = english[last..matches[i].Index];
            last = matches[i].Index + matches[i].Length;
        }
        segments[^1] = english[last..];

        var prefix = segments[0];
        var suffix = segments[^1];
        if (message.Length < prefix.Length + suffix.Length) return false;
        if (!message.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (!message.EndsWith(suffix, StringComparison.Ordinal)) return false;

        var inner = message[prefix.Length..(message.Length - suffix.Length)];
        var args = new string[matches.Count];
        var cursor = 0;
        for (var i = 1; i < segments.Length - 1; i++)
        {
            var separator = segments[i];
            var at = inner.IndexOf(separator, cursor, StringComparison.Ordinal);
            if (at < 0) return false;
            args[i - 1] = inner[cursor..at];
            cursor = at + separator.Length;
        }
        args[^1] = inner[cursor..];
        result = string.Format(CultureInfo.InvariantCulture, chinese, args);
        return true;
    }
}
