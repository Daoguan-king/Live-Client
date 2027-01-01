# 架构（as-built）

本文只描述「现在代码怎么组织」，不写历史动机。历史取证见 AIM.md / EVIDENCE-EXTRA.md（那两篇是实现前快照），逐模块行为见 MODULES.md。

## 1. 启动与每帧管线

1. BepInEx 加载 Live.dll → LivePlugin.Awake()：
   - 先绑定 LiveGUI/Language 并 L.SetLanguage（语言必须在模块构造之前定，否则设置项标签是旧语言）；
   - new ModuleManager() → ModuleRegistry.RegisterAll()（反射扫描全部 ModuleBase 子类，无需登记）；
   - new ConfigStore(Config, Modules) → LoadAll()（含 schema 与改名迁移）；
   - new ClickGuiManager(Modules, Config) → LoadState()；
   - Modules.StateChanged += 弹 toast；
   - Harmony(Guid) 逐类型 PatchAll：单个补丁类签名不合法只失去它自己。
2. Update()：ApplyPendingLanguage() → SyncInputLock() → ClickGui.HandleInput() → 模块键位 → Modules.UpdateAll() → finally SyncInputLock()。
   - SyncInputLock 同时写 GameInputBlocker.Blocked 与 HudLayer.EditMode；行前/行后各一次，任一模快抛异常也不会让输入闩停在旧值。
3. OnGUI()：Modules.GuiAll() → HudLayer.Render() → ClickGui.Render() → Notifications.Draw()（顺序决定层级：HUD 在 GUI 之下）。
4. OnDestroy()：UnpatchSelf + SaveState + SaveAll。

## 2. 核心契约（Core/）

- ModuleBase：Name（配置段名，改名等于丢配置） / DisplayName / Description / Category / Bind / Settings / Enabled / OnEnable / OnDisable / OnUpdate / OnGui。
- Setting 七种：Bool / Slider / Enum / Text / Keybind / Color / Action（Action 不持久化，整行按钮）。
- ModuleManager：注册表、按类取模块（按 DisplayName 排序）、键位派发、UpdateAll/GuiAll 逐模块 try/catch、ClearAll（语言重建时卸载全部实例）。
- ConfigStore：段名 = Module. + EscapeKey(Name)；键 = EscapeKey(setting.Key)；值走 Serialize()/Deserialize()，需要时整体编码（~ 前缀 + \\ \n \r \t \s \~ 转义）。1s 去抖落盘，隐藏 GameObject 驱动，退出时 Flush。
- ConfigMigrations：LiveMeta/Schema 版本号；ModuleAliases.Renames 做旧段→新段迁移（只读旧段取原值、作为新段 Bind 默认值、不删旧段、幂等）；TryParseSection 用 EscapeKey/UnescapeKey 往返校验段归属。
- L：运行期双语表，Language 可切换；切换后由 Plugin.ReloadForLanguage 重建全部模块与 GUI（标签是构造期字符串，只能靠重建同步）。
- ModuleLog：日志唯一实现（前缀 + 按 key 去重）；各分类的 XxxLog 只是转发层。

## 3. 快照层（Modules/Render/Snapshots/）

EntityCache 是门面（约 85 行，只转发）。每层一个扫描器，各自持有 List<Entity>：

| 层 | 数据源 | 文件 |
|---|---|---|
| Items | Item.allItems（游戏自带全局表） | ItemSnapshot |
| Bodies | FindObjectsOfType<Body>，剔除玩家本体 | BodySnapshot |
| Traps | FindObjectsOfType<BuildingEntity> + 行为判据 | TrapSnapshot + TrapRules + HazardScan |
| Containers | FindObjectsOfType<Container> + 球舱补扫 | ContainerSnapshot |
| Crystals | FindObjectsOfType<CrystalBehaviour> | CrystalSnapshot |
| Hostiles | GuardScript + BuildingEntity.animal + SpiderHandler + CrystalEnemy | HostileSnapshot |

- 节拍集中在 SnapshotScheduler：整份 0.5s；敌对层/陷阱层各有一个独立时钟，Aim 只保鲜它关心的层；Ensure() 跑完整份会把另两个时钟一起推进。
- 引用计数：Acquire/Release，归零即 Clear（Esp/Radar/Aim/Search 共享）。
- 失效点：WorldGeneration::RegenerateWorld 的 HarmonyPostfix → Invalidate。
- 限定：不引用 Physics2DModule 的历史约束已解除（csproj 已加引用），但位置仍一律取 transform.position。

## 4. GUI（Live/GUI/）

- ClickGuiManager 是 5 个 partial 文件：核心（字段/构造/Visible/Toggle）、Input（HandleInput/HandleKeyboard/光标/文本编辑）、Windows（窗口构造/默认位置/外观设置对象/语言意图）、State（外观与窗口状态持久化）、Render（Render/BreakDown/ShutdownForReload/Footer）。
- 输入三分支：键位捕获时 ESC = 取消/解绑；文本编辑时 ESC = 丢弃缓冲；其余 ESC = 关界面。
- 渲染容错：连续 3 次异常 → BreakDown（关 GUI、提交编辑、释放拖拽、还光标、弹一次通知），否则会出现「界面不画但输入被封死」的假死态。
- WorldProject：世界→屏幕投影的唯一实现（TryProject/TryProjectPair/IsOnScreen/EdgePoint/ClampToScreen/ArrowAngle 类工具/ScreenAngle/HalfCellPixels）。不要再新写 WorldToScreenPoint。
- Theme：缩放/不透明度/强调色等外观；模块只读，不允许反向改全局外观。
- HUD 元素统一实现 `IHudElement`（Visible/Draw），由 `HudLayer.Register` 登记、`HudLayer.Render` 每帧调度：选择器 `PickerWindow`、人生修改器 `LifeEditorWindow`、规则编辑器 `CustomRulesWindow`、伴奏 `MusicWindow`、存档修改器 `SaveEditorPanel`（`Modules/World/SaveEditor.cs` 内）、性能监视 `PerfPanel`、药物效果窗口 `DrugEffectsWindow` 与右上角常驻 HUD `DrugEffectsHud`、世界种子弹窗 `WorldSeedPrompt`（模态，世界生成前弹出），加上先前的 `DebugPanel` 与快速导航 `PathNav`。开窗/关窗必须成对调用 `HudLayer.RequestInput(this)` / `ReleaseInput(this)`，见第 8 节的引用计数说明；性能监视 `PerfPanel` 与药物效果 HUD `DrugEffectsHud` 是纯 HUD 元素（只登记绘制、不申请输入闩，仅在 `HudLayer.EditMode` 时接受拖动/关闭输入）。
- 选择器统一：`PickerWindow` + `IPickerSource`。列表型数据源（查找 FollowSource / 矿透 BlockSource / 脆皮生物 TargetSource / 自动吃喝 ListSource）统一继承 `PickerListSource`，窗口只负责显示与按序号删除，已添加项与数量/耐久由数据源持有；滚动条可拖、点轨道空白翻页，「数量」行固定在耐久上方。大扫除这类「只给名单、没有生成动作」的来源直接实现 `IPickerSource`。旧 `IdPicker`（加入/移出/清空 + 只读回显）与 `ReadOnlySetting` 已随五处迁移一并删除，旧配置键仍在读、只是不再有对应控件。
- 音乐（`SoundPlayer` / `MusicWindow`）：FLAC 解码完全在后台线程，`AudioClip.Create` 与分块 `SetData` 回主线程按 4ms/帧 预算推进；下一首在当前曲目播放期间预载，切歌只做 clip 接管（预载没好就把请求转成当前请求接着跑）；native 格式走 `streamAudio` 流式解码，流式播放依赖 handler 存活，clip 的释放由播放器接管。
- 1.4.0 新增 GUI / 模块文件：`GUI/SeasonalTheme.cs`（节日配色与装饰、按 `DateTime.Now` 月日自动）、`GUI/WelcomeNotice.cs`（首启模态）、`GUI/ModuleDebugWindow.cs`（调试设置浮窗）、`GUI/ImeTextInput.cs`（IMGUI 原生文本框接入中文输入）、`GUI/TerraformWindow.cs`（创世神面板）；模块侧 `Modules/World/Timer.cs`、`Terraform.cs` / `TerraformBrush.cs` / `TerraformInputGate.cs`、`Modules/Misc/Music/GameBgmDucker.cs`（游戏 BGM 独立音量）、`Core/Setting.IsDebug` + 静态 `IncludeDebug`（ModuleManager 自动认 `debug_timing` / `diag`）。
- 拖动统一只认 `Input` 轮询：`MouseDown` 起拖，之后每趟 `OnGUI` 读 `Input.GetMouseButton(0)` / `Input.mousePosition` 续拖。本游戏 `MouseDrag` / `MouseUp` 投递不可靠，押在事件上会出现「按下跳一下就不再动」；设置弹层滑条与颜色三通道、标题栏、选择器、MusicWindow、LifeEditorWindow、ModuleDebugWindow、TerraformWindow 都走这一套。
- 滚动条统一：`Theme.ScrollBarWidth = max(4, OutlineWidth×5)`（Scale 1 → 5px）用于所有滚动条的轨道/滑块绘制与几何（Window / MusicWindow / LifeEditorWindow / ModuleDebugWindow / TerraformWindow / PickerWindow）；命中抓取带 = `max(ScrollBarWidth, 8×Scale)`（1x 时 8px），点轨道空白翻一页，按住拖动同样走 `Input` 轮询。
- 通知（`Utils/Notifications.cs`）：按像素折行（中文逐字、英文优先断词），每条高度动态，最多 6 行并以「…」收尾，宽度上限 320px；堆叠自右下角向上按各自高度累加。

## 5. 补丁（Patches/ 与各模块内嵌）

- Patches/：输入阻断（PlayerCamera.Update/LateUpdate、EventSystem、KeyBinds.GetBind、MinigameBase.Update、AdaptiveButton.Update）。
- 模块内嵌补丁类命名 = 模块名 + Patch，全部 internal static，靠反射挂载；每类第一个判断必须是 if (!Active) return;。
- 共享方法的归属判定：Body::Attack、Body::DoPickupCheck 这类玩家与 NPC 共用的方法，改数值前必须引用相等判 PlayerCamera.main.body，否则等于给敌人加成（MeleeSpeed / MeleeRange 已踩过）。
- 1.3.1 对 2026-12-15 更新做过全量补丁目标核对：98 个 HarmonyPatch 特性 → 65 个唯一目标（64 个游戏方法 + 自家 PathService.Tick），**65/65 存在**，缺失 0、签名不兼容 0、AccessTools/反射字段全部存在。

## 6. 新增一个模块

1. 在 Modules/<分类>/ 下新建 sealed class X : ModuleBase（或 Live.Core.ModuleBase）；
2. 覆写 Name（稳定不变）/ DisplayName（L.T 双语）/ Description / Category，在构造函数里 Add(new XxxSetting(...))；
3. 需要补丁就写同文件内的 [HarmonyPatch] static class，首行 if (!Active) return;；
4. 构建 cd Live && dotnet build -c Release；部署 cp bin/Release/Live.dll <游戏>/BepInEx/plugins/Live/Live.dll（游戏必须先退出，否则文件被锁）；
5. 配置段与开关自动出现在配置文件与 GUI，无需登记。

## 7. 已知陷阱（都是实机踩过的）

- 游戏 Assembly-CSharp 在全局命名空间声明了 Setting，会遮蔽 Live.Core.Setting；GUI 层必须写全限定名。
- namespace Live.GUI 内裸写 GUI 会解析成命名空间本身，必须 using UGUI = UnityEngine.GUI。
- 游戏设置项标签是构造期字符串：任何依赖语言的文案都必须走 L.T 且接受「换语言即重建」的机制。
- Body::alive 就是 brainHealth > 0；把脑健康写回 100 会把尸体重判成活人。
- WorldGeneration 的生成状态有四个闩（generatingWorld / doingRegen / instantiatingWorld / loadingObject），doingRegen 会在 InstantiateWorld 之前被清 false；判据统一走 WorldGenState.Phase（三态，Unknown 即保守不动）。
- 反屏幕特效的 GlobalDark 不能只写 darkProgress：darkening 不复位会让 RegenerateWorld 的 WaitUntil 永挂、ScrollableText 不销毁、timeScale 卡在 0.16。

## 8. 寻路（Baritone 移植，只算路不操控）

移植自 MeteorDevelopment/baritone 的 A*/Goal/Movement 契约，**没有**移植执行器（不替你按键）。

- PathTypes.cs：冻结契约 —— IPathWorld（网格/TryGetBounds/CellCenter/CellOf/KindOf/HasFooting/Fits/TryGetClimb/TryGetLiquid/JumpSpeed/Gravity）、PathGoal（GoalCell/GoalNear/GoalColumn/GoalRow）、MoveCosts。
- AStar.cs：二叉堆 open set（heapPos 做 decrease-key）、出堆即关闭（无独立 closed 集合）、best-so-far 部分路径、每帧节点预算 + 2ms 时间片 + 总节点上限。
- MoveSet.cs：走 / 跳上 1..N / 走下边缘坠落 / 攀爬 / 涉水 / 对角 / 挖（薄墙 AddBreak 直达真实落点 + 厚岩体逐格 AddDig，每格全价）。跳跃上限用能量法 v^2/(2g)*0.9 从 actualJumpSpeed 与 |Physics2D.gravity| 反推（不乘瞬时 gravityScale，避免 jump-cut 2.5x 污染），跨隙距 = 实测走速 EMA x 滞空 x 0.85，安全落高由 ragdoll 阈值 Max(2*actualJumpSpeed, 1.5*jumpSpeed) 反推，不信设置值。挖掘假设是节点本地足迹（入边 BreakRun），不共享；挖格预算在搜索层按节点累计 DugCount 硬剪枝。
- GamePathWorld.cs：IPathWorld 的游戏实现。物理采样 Physics2D.OverlapBox/BoxCast 打 Ground 层，按格缓存（键 = (x<<32)|y），换世界/RegenerateWorld/SetBlock 三个失效点；玩家自身 collider 用实例 id 集合排除。
- PathBox.cs：玩家碰撞箱的运行期取值（origColSize，蹲伏高 = 高 * 0.5；反射失败按 col.size 反解）。
- PathService.cs：门面（SetGoal/Tick/Stop/Invalidate），起点格 = 脚底格（位置下移 H/2 再换算），终态时写一条 [Path] 结束日志。
- Baritone.cs / PathNav.cs / PathRenderer.cs / PathCommands.cs：模块设置（含「允许穿越岩浆」「岩浆代价倍率」）、快速导航面板（默认 F9，K 与游戏部位轮盘冲突）、折线/节点/目标绘制、终端 # 命令。绘制走 Liang–Barsky 屏幕裁剪，可挖格单独画框。挖开（AllowBreak，默认关）有三种边：横穿厚墙（落点须能站住）、向下挖穿地板、以及从洞底继续下挖。12-05 重写（用户自改，已审计）：挖开足迹改为**每节点本地**（AStar 把入边的 BreakRun 作为 foot 传给 MoveSet.Collect），节点另带 DugCount 做挖格预算剪枝（与滑条同值），新增连续水下格上限（50 格）与落地安全高度闸门（超过 h_safe 会 Ragdoll 的坠落直接剪掉）；IPathWorld 新增 WalkSpeed/SafeFallSpeed 供跳跃距离与安全落高反推。已知取舍：跨两条挖边的隧道（挖→走→再挖）第二段起不视为连通（用户裁决保留）。12-05 修复（审计后）：贴墙下滑恢复「任一段贴墙即可下滑」；安全落高与「钻透地板坠落」超限改为加价（不再丢边），取不到 SafeFallSpeed 时关掉该闸；无走速样本时跨隙跳回退到设置滑条（不再一键禁用）；失败摘要的 best 回退到实时进展节点；Add 不变量守卫丢边会计数（guard=N）不再静默。（12-01 基线曾用全局 _dug 集合，现已被上面的本地足迹取代）：挖开后的格在展开时等价于空气，所以洞底节点能正常走/跳/落/攀爬，不会再出现「一挖就停不下来」的只挖不走链路（代价：跨分支共享这份假设，最多少报 1 格挖掘；飞到一半的中间格与斜走两侧格另走 TryPassRaw，不吃这份假设）。挖掘的代价 = Σ 每格单价 + BreakPenalty（固定惩罚），每格单价 = BreakCost × Lerp(1, health/HealthReference, HardnessWeight)（health 来自 IPathWorld.BlockHealth，按格缓存；夹 0.25–20 倍），启发式下界按最软的一档取，仍 admissible。挖穿地板时如果下面是空的，直接落到第一个能站住的格（以前这里会因为「洞底必须实心」被跳过，导致进了挖掘就再也回不到走路）；结果层还有一道挖掘总量闸门（PathService.MaxDigCells，默认 12，0 = 不限）：FillResult 之后若 BreakCells 超预算，整条路径作废、置 failed 并在 LimitNote 里说明原因（同一说明只打一次日志）。横向跳跃（MaxJumpGap）是第三种移动边：中间格必须放得下、落点必须站得住，代价 JumpCost + WalkCost×跨距，启发式按每种挖边形状分别折算取最小，保证 admissible。危险维度走 IPathWorld.DangerAt（0..1）：GamePathWorld 用 0.5s 快照把陷阱/敌对/尸体折成格，水 / 血 / redsludge 按危险加价，MoveSet 在唯一的发边漏斗 Add() 上按 WalkCost×(倍率−1)×危险分加价。**岩浆是硬闸门，不是加价项**：液体 id 6 与炽热方块（36 heatedrock / 39 mantle）由 GamePathWorld.IsLava 判定，默认禁止通行，只有模块开关 allowLava（默认关）才放行，并按 costLava（默认 20，1 = 与普通游泳同价）折算；跨隙跳允许飞越岩浆，但落点仍过同一闸门，挖开也排除炽热方块。顶部/底部是 GoalRow（整行目标）；起点解析（PathService.TryGetPlayerCell）在脚底格不合格时做 8 格菱形吸附并留日志。

输入闩：`HudLayer` 用**按持有者引用计数**代替过去的共享布尔——`RequestInput(owner)` / `ReleaseInput(owner)` 往 `InputOwners` 里加一个、删一个，`WantsInput` 只是 `InputOwners.Count > 0` 的只读投影；打开/关闭窗口必须成对调用，`ReleaseAllInput()` 提供整体清空的兜底（`HudLayer.cs:56`，目前无调用点，留给场景整体重载用）。这样调试面板 / 快速导航 / 选择器 / 规则编辑器 / 人生修改器 / 伴奏窗口同时打开时，先关的那个不会再替别人放开闩。`Plugin.SyncInputLock` 把 `WantsInput` 与 `ClickGUI.Visible` 一起 OR 进 `GameInputBlocker.Blocked` 与 `HudLayer.EditMode`。GameInputBlocker 的每帧自愈也必须认这个标志，否则会在「只有 HUD 要输入」的帧把它判成闩死、每帧阻断→放开抖动。

几何常量（实测，不是猜）：1 世界单位 = 1 格；玩家脚底比所在格底边界高 0.12（物理接触间隙），所以 Fits 的箱底要抬起 0.12 并把高度相应减掉，否则所有落脚点都会被判成放不下。

