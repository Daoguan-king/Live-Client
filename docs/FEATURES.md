# 《未知伤亡》作弊模组 · 功能可行性清单

> 目标程序集：`Assembly-CSharp.dll`（Unity 2022.3.62 / Mono / net48，无混淆迹象）
> 分析方式：**纯静态**（Mono.Cecil）。本环境无法启动游戏，所有判定均由程序集成员签名与 IL 推导，未做运行时验证。
> 每条「证据」可复现：`cd Tools/AsmScan && dotnet bin/Release/net8.0/AsmScan.dll members "^Type$"`，
> 或 `... il "Type::Method"` / `... fld "Type::Field"`（后者列出该字段的全部读写调用点）。

## 判定档位

| 判定 | 含义 |
| --- | --- |
| **可行** | 已定位明确可 hook 的公开方法/字段（或仅需前缀补丁改写其返回值），不改存档、不破坏物理 |
| **需验证** | 有候选点，但字段语义、完成条件或与状态机的交互需运行时确认才能落地 |
| **不建议** | 未找到入口，或需重写核心逻辑 / 与游戏物理状态机冲突风险过高 |

单机/联机说明：程序集内存在 `RPCManager.instance` 与 `ISimEntity`，但本清单涉及的状态字段均为本地 MonoBehaviour 字段，
未定位到服务端回写校验路径（静态不可证伪，属「需验证」的隐性前提，见文末第 2 条）。

## 统计

| 档位 | 数量 |
| --- | --- |
| 可行 | 36 |
| 需验证 | 10 |
| 不建议 | 1 |
| **合计** | **47**（视觉 12 / 移动 6 / 玩家 11 / 战斗 7 / 世界 5 / 杂项 6）——这是**本清单的候选条目数**，不是模组已实现的模块数（后者见下） |

代码里已实现的模块数（`Live/Modules/**/*.cs` 里每个模块类的 `Category` 属性计一次，共 87 个）：战斗 12 / 玩家 17 / **医疗 8** / 移动 12 / 视觉 13 / **世界 15** / 杂项 7 / **好玩 2** / **宏 1** = **87**。分类取自各模块的 `Category` 属性，不是文件所在目录（`Modules/Player/InjectionHud.cs` 声明的是 `ModuleCategory.Render`，`InjectionHud.cs:135`）；枚举顺序就是 GUI 分组顺序：Combat, Player, Medical, Movement, Render, World, Misc, Fun, Custom（`Live/Core/ModuleCategory.cs:20-33`）。**医疗**与**宏**（英文 Macro，内部标识仍是 `Custom`）是 1.3.0 新增的两个分类：医疗收纳小游戏与治疗类（6 个模块从「玩家」迁入，配置段名不变，旧配置不丢），宏是参数化规则引擎（1 个模块 + `BepInEx/config/Live/custom.json`）。1.4.0 新增世界模块 `Timer`（时间控制器）与 `Terraform`（创世神）；1.5.0 新增「好玩」分类（`Fun`，Order 7，宏 `Custom` 顺延为 8）与 7 个新模块：战斗 `FingerBlast`、玩家 `WaterBreath` / `CharacterSwap`、医疗 `DrugEffects`、世界 `WorldSeed`、好玩 `PlushRub` / `Mushroom`，并把 `Durability` 从「战斗」改为「世界」的一次性「耐久修补」，世界 13 → 15。复现：`grep -rhoE 'Category\s*=>\s*(Live\.Core\.)?ModuleCategory\.[A-Za-z]+' Live/Modules --include=*.cs | sed -E 's/.*ModuleCategory\.//' | sort | uniq -c` → Combat 12 / Player 17 / Medical 8 / Movement 12 / Render 13 / World 15 / Misc 6 / Fun 2 / Custom 1，加上属性体写法（`SoundPlayer`，Misc）1 个，合计 87。

---

## 一、视觉（12）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 物品 ESP | 可行 | 遍历 `Item::allItems`，把 `Item::label` 投影到屏幕绘制文字 | `Item::allItems`（public static List<Item>）、`Item::label`、`Item::id` | 低；纯读取 |
| 生物 ESP | 可行 | `FindObjectsOfType<Body>()` 取全部生物，用 `Body::rb` 定位绘制 | `Body : UnityEngine.MonoBehaviour`（含 `Body::rb`、`Body::slots`） | 低；全场景扫描需缓存 |
| 陷阱 ESP | 可行 | 对陷阱脚本类型分别枚举后标注名称 | `MineScript、BearTrap、FanTrap、SpikeStabberScript、CeilingTurret、GunmineScript、SawbladeScript、LaserDroneScript`（均为 MonoBehaviour） | 低 |
| 玩家 ESP | 可行 | 从静态入口取本地玩家躯干绘制标记 | `PlayerCamera::main`（public static）、`PlayerCamera::body`（public Body）、`PlayerCamera::mainView` | 低 |
| 光照范围 | 可行 | 改 `WWMRLight::inst.light` 的 Light2D 外半径 | `WWMRLight::inst`（public static）、`WWMRLight::light`（public Light2D）、`WWMRLight::Update` | 中；Update 每帧可能重置，需在其后写入 |
| 视距 / FOV | 需验证 | 程序集内无 FOV/orthoSize 写入点，只能运行时直接操作 `Camera.main` 组件 | 全程序集 `set_fieldOfView` / `orthographicSize` 调用点 **TOTAL=0**；相机经 `UnityEngine.Camera::get_main` 取（`PlayerCamera::HandleInput`、`TryPickupFromWorld`）；缩放相关仅 `PlayerCamera::zoomTime`、`PlayerCamera::speed` | 中；改正交尺寸会连累取物射线与 UI 命中判定，需实测 |
| 投掷抛物线 | 可行 | 复用游戏自带 LineRenderer，按下投掷键时模拟轨迹 | `PlayerCamera::throwRenderer`（public LineRenderer）、`PlayerCamera::HandleThrowLine()`、`PlayerCamera::timeHeldThrow` | 低 |
| 箱子指示 | 需验证 | 用 `FindObjectsOfType<Container>()` 标注容器，无专用「箱子」类型可枚举 | `Container`（MonoBehaviour；`Container::itemCount`、`GetActualItemCount()`、`itemsVisible`）；`Item::ParentContainer()`；箱子类仅有 `DamagingCrate`（可投掷伤害箱，非战利品箱） | 中；`itemsVisible` 暗示部分容器开盖前内容不可知 |
| 开锁指示 | 可行 | 直接读小游戏公开字段渲染正确角度与进度 | `LockpingMinigame::correctAngle`（public float）、`LockpingMinigame::lockProgress`、`anglePrecision`；密码锁 `KeypadMinigame::match`（public string，即正确码） | 低；纯读取 |
| 炸药倒计时 | 需验证 | 反射读 `MineScript` 私有计时状态后绘制 | `MineScript::timeSincePressed`（public float）、`MineScript::pressed` / `exploded`（**private**）、`MineScript::Update` | 中；倒计时基准是私有字段，语义待运行时确认 |
| 反屏幕特效 | 可行 | 置空后处理材质与遮罩图引用（模糊/失血/加成/致盲/黑暗） | `PlayerCamera::mainScreenPass` / `damagePass` / `bonusPass` / `blurPass`（public Material）、`PlayerCamera::blindingImage`、`consciousnessVignette`、`consciousnessFade`、`GlobalDark::main` / `GlobalDark::forceDisable` | 低；只影响渲染层，可随时还原 |
| 局部发光透视 | 不建议 | 未找到穿透发光材质入口，只有点对点可见性遮罩 | **未找到入口**。相关仅 `LookTarget`（distance/scaredFace + `OnWillRenderObject`）、`VisionMask::UpdateMask(Vector2, List<Vector2>)`、`PlayerCamera::hoverSquare` | 高；需自写 Shader 并与 URP 渲染管线交互，超出「hook 点」范畴 |

## 二、移动（6）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 移动速度 | 可行 | 补丁 `Body::get_actualMoveForce` 返回值乘倍率 | `Body::get_actualMoveForce()` IL：`moveForce` × `get_legSpeedMult()` × forceWalk/movingAllowed/slippery 修正；另有 `Body::maxSpeed`、`Body::bonusMovement` | 低；只改意图速度，不动物理参数 |
| 跳跃高度 | 可行 | 上调 `Body::jumpSpeed`，或补丁 `get_actualJumpSpeed` | `Body::get_actualJumpSpeed()` IL：`jumpSpeed` × `get_legSpeedMult()` × (1.45 − liquidSlipTime)；`hasCargo` 时直接返回 jumpSpeed | 低 |
| 空中跳跃 | 需验证 | 置 `Body::grounded=false` 后调 `Body::Jump()`，或借 `canWalljumpLeft/Right` | `Body::Jump()`（public）、`Body::grounded`、`endedJump`、`get_canWalljumpLeft/Right()`、`private jumpCooldown` | 中；`Jump()` 内部是否自检落地需运行时确认，`jumpCooldown` 为私有限速 |
| 飞行 | 可行 | 每帧写 `Body::rb.velocity` 并接管 `gravityScale` | `Body::rb`（public Rigidbody2D）；`Body::FixedUpdate` IL 每帧 `set_gravityScale(1 或 2.5)`（IL_008c 附近） | 中；FixedUpdate 每帧覆写 gravityScale，补丁顺序敏感 |
| 穿墙 / 无碰撞 | 需验证 | 关闭 `Body::col`（BoxCollider2D）实现穿墙 | `Body::col`（public BoxCollider2D）、`Body::rb`；全程序集无 `CharacterController`，移动完全由 Rigidbody2D 驱动 | 高；影响地面检测 `grounded` 与拾取射线，可能卡进几何体 |
| 反负重 | 可行 | 把 `Body::currentWeightMovementMult` 钉到 1 | `Body::get_currentWeightMovementMult()`（由 `weightMovementCurve` + `weightOffset` 计算）；容器侧 `Container::encumberanceMult` / `GetEncumberance()` / `AboveHoldingWeight()` | 低；只影响速度惩罚，不改承载判定 |

## 三、玩家（11）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 秒包扎 | 可行 | 调 `BandageMinigame::DoBandageAction()` 并置 `didWrap`；或调高 `Limb::bandageMinigameSpeedMult` | `BandageMinigame::DoBandageAction()`（private）、`BandageMinigame::didWrap` / `OnUse` / `holdingBandage`（public）、`Limb::bandageMinigameSpeedMult`（public float） | 低；状态仍走游戏原有结算 |
| 秒拔破片 | 需验证 | 置 `Limb::shrapnel=0` 并调 `ShrapnelMinigame::BreakGrasp()` | `Limb::shrapnel`（public int）、`ShrapnelMinigame::BreakGrasp()`（public）、`private List<RectTransform> objects`、`ShrapnelMinigame::Update(List<RaycastResult>)` | 中；碎片私有列表是否随计数归零清理需实测，否则可能卡在小游戏里 |
| 秒截肢 | 可行 | 直接把 `AmputationMinigame::cutProgress` 写满 | `AmputationMinigame::cutProgress`（public float）、`AmputationMinigame::maxHandPos`（private 属性）、`AmputationMinigame::PhysicsUpdate` | 低 |
| 正骨（脱臼） | 可行 | 直接置 `Limb::dislocated=false`，跳过小游戏 | `Limb::dislocated`（public Boolean）、`Limb::dislocationTimer`、`Limb::dislocationHealSpeed`（public static）；小游戏侧 `DislocationMinigame::CheckForHit(List<RaycastResult>)`（`FinishSpot` 为私有属性） | 低；跳过小游戏与音效，无状态副作用 |
| 自动推人 | 可行 | 循环调 `Body::UseItemInHand()` 并压 `Body::attackCooldown` | `Body::UseItemInHand()`（public）、`Body::Attack(AttackInfo, int)`、`Body::DoUnarmedAttack()`、`Body::attackCooldown`（public float） | 中；`PlayerCamera::HandleAttacks` 有 UI/小游戏前置门禁，绕过需自行复刻 |
| 强制背人（搬运） | 需验证 | 尝试置 `Body::hasCargo` 并挂 `Body::cargo` | `Body::hasCargo`（public bool）、`Body::cargo`（public GameObject）、`Body::RemoveCargo()`（public）、`CargoMinigame` | 高；未找到「背起另一个 Body」的现成入口，被背方跟随与碰撞需自建 |
| 长手 / 隔墙取物 | 可行 | 放大 `UsableObject::rangeMultiplier`（拾取与建筑悬浮共读） | `UsableObject::rangeMultiplier` 读取点仅两处：`PlayerCamera::TryPickupFromWorld`、`PlayerCamera::HandleBuildingHover`（`fld` 实测 TOTAL=3）。注意 `Body::interactionRange` 声明存在但全程序集 **无任何读写点** | 低；隔墙还受射线层级限制，非 range 值本身 |
| 相机传送 / 灵魂出窍 | 可行 | 置 `PlayerCamera::isFreecam=true`；传送写 `PlayerCamera::customLookPos` | `PlayerCamera::isFreecam`（public bool）、`PlayerCamera::customLookPos`（public Nullable<Vector2>）、`PlayerCamera::HandleCameraPosition()` | 中；剧情协程（`EndSequence` / `LastStandSequence`）可能覆写自由相机状态 |
| 无限体力 | 可行 | 每帧把 `Body::stamina` 写回上限，或补丁 `get_actualStaminaStrength` | `Body::stamina`（public float）、`Body::staminaGainMultiplier`、`Body::staminaStrength`（AnimationCurve）、`Body::get_actualStaminaStrength()` | 低 |
| 防昏迷 | 可行 | 钉住 `Body::consciousness`，或把 `Body::consciousnessFallRate`（public static）置 0 | `Body::consciousness`（public float）、`Body::get_conscious()`、`Body::consciousnessRiseRate` / `consciousnessFallRate`（public static float）、`PlayerCamera::OnBecameUnconscious` / `HandleUnconsciousScreen` | 中；为零可能让 ECG/心跳 UI 与死亡判定不同步 |
| 反布娃娃 | 需验证 | 拦截 `Body::BrainDamageRagdoll` 协程或复位 `Body::standing` | `Body::standing`（FixedUpdate 首条判定）、`Body::BrainDamageRagdoll()`（private IEnumerator）、`Body::<BrainDamageRagdoll>d__424` | 高；倒地/站立由协程驱动，强改会与动画状态机冲突 |

## 四、战斗（7）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 无后座 | 可行 | `GunScript::verticalSpread=0` + `PlayerCamera::screenShakeMult=0` | `GunScript::verticalSpread`（public float，`fld` 实测唯一读取点 `GunScript::Fire`）；`PlayerCamera::screenShakeMult`（public static，唯一读取点 `Shaker::get_multiplier`）；`PlayerCamera::shaker` | 低；均为纯数值入口 |
| 不卡壳 | 可行 | 补丁 `GunScript::JamChance()` 直接返回 0 | `GunScript::JamChance()`（public float）IL 实测：由 `Item::condition` 经 `Body::Remap` 两段映射（0.5..1 → 0..0.0025；0..0.5 → 0.0025..0.1） | 低；单方法、无副作用 |
| 自动装弹 | 可行 | 从 `Item::allItems` 找匹配弹药后调 `LoadMag` | `GunScript::LoadMag(AmmoScript)`、`UnloadMag()`、`ammoType`、`roundsInMag`、`magCapacity`、`hasMag`、`GunScript/AmmoType`；弹药源 `Item::allItems` | 中；需自行匹配 `AmmoScript::AmmoItemType`，换弹动作在游戏侧有耗时 |
| 自定义射速 | 可行 | 每帧压 `Body::attackCooldown`，或补丁 `HandleVariableUpdates` 的递减 | `Body::attackCooldown`（public float；`fld` 实测写入点：`Body::Attack`、`HandleVariableUpdates`、`HandlePeriodicChecks` 及多个 `Item/<SetupItems>` 委托）；`PlayerCamera::lastAttackCool` | 中；写点多，最佳落点是 `Body::Attack` 前缀 |
| 攻速 | 可行 | 同上：`attackCooldown` 同时管近战与使用物品 | `Body::UseItemInHand()` 的调用门禁在 `PlayerCamera::HandleAttacks`（读 `KeyBinds::GetBind("attack")` + `Input.GetKey`）；`AttackInfo::cooldown` / `attackCooldownMult` | 中；绕过门禁会与 UI 悬停判定冲突 |
| 近战范围 / 杀戮光环 | 可行 | 改写 `AttackInfo::distance` 后对范围内目标调 `Body::Attack` | `AttackInfo::distance` / `damage` / `knockBack` / `piercing` / `staminaUse`（全 public 字段）；`Body::Attack(AttackInfo, int)`（public，返回 bool）、`Body::GetAttackingLimb()` | 中；无全局 Body 注册表，需自建目标枚举 |
| 自动拉栓 | 可行 | 前置 `GunScript::Update` 或直接调 `TryRack()` | `GunScript::TryRack()`（public）；`GunScript::Update` IL 开火条件 = `triggerPressed && !firingPinStruck && roundInChamber && !racked && !safe → Fire(false)`；`racked` / `lastRacked` / `customRack` | 低 |

## 五、世界（5）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 秒开锁（撬锁 / 密码） | 可行 | 置 `Openable::instantOpen=true`（游戏自带即时开锁开关），或直接调 `Openable::OnUse()` | `Openable::instantOpen`（public bool）、`Openable::OnUse()`、`isKeypad`、`lockpickAnglePrecision`、private `code`；小游戏侧 `LockpingMinigame::lockProgress`、`KeypadMinigame::match` | 低；`instantOpen` 很可能本就是调试开关 |
| 自动拾取 | 可行 | 按距离遍历 `Item::allItems` 并调 `Body::PickUpItem` | `Body::AutoPickUpItem(Item)`（public）、`Body::PickUpItem(Item, int slot, bool force)`（public）、`Body::DoPickupCheck(Item, bool)`（public bool）、`InventorySlot::canPickUp` | 低；容量/手部位判定由游戏侧保留 |
| 远程拾取 | 可行 | 直接调 `PickUpItem(item, slot, true)`，绕开射线 | `PlayerCamera::TryPickupFromWorld` IL 实测：以 `Physics2D.OverlapPoint(Camera.main.ScreenToWorldPoint(mouse))` 逐层（Item / Body+Limb / Descriptor）取碰撞体，**本身无距离门禁**，之后才乘 `UsableObject::rangeMultiplier` | 低；远端拾取几乎「免费」，注意容器内物品的归属提示 |
| 自动发电机 | 需验证 | 驱动 `HandCrankMinigame` 摇柄进度 | `HandCrankMinigame::crank` / `handle`（public RectTransform）、`private bool held`、`PhysicsUpdate`；实例化点唯一：`Item/<>c::<SetupItems>b__43_213 → new HandCrankMinigame`（作为物品使用动作） | 中；`held` 私有且由鼠标位置驱动，进度写入点纯静态不可判定 |
| 一键引爆 | 需验证 | 反射写 `MineScript::pressed`，或直接施加 `ExplosionParams` | `MineScript::pressed` / `exploded`（**private bool**）、`MineScript::timeSincePressed`（public）、`MineScript::OnCollisionEnter2D`；爆炸数据 `ExplosionParams`（range/damage 全 public）；炮塔 `TurretScript::Shoot(FireInfo)`（public static） | 高；爆炸判定私有，写私有字段会跳过音效与成就判定，行为不完全等价 |

## 六、杂项（6）

| 功能 | 判定 | 实现思路（一句话） | 证据（Type::Member） | 风险 |
| --- | --- | --- | --- | --- |
| 聊天翻译 | 可行 | 在 `Talker` 出字后替换 `text` 为译文，或向 `Language` 字典注入词条 | `Talker::text`（public TextMeshPro）、`Talker::PromptTalk()`、`currentString`、`isSoundGlobal`；文本源 `Locale::GetCharacter(String)` / `Locale::GetString(String, int)`、`Language::main`（public Dictionary） | 中；打字机与唇形动画依赖 `fullMouthChars`，替换长文本会打断逐字效果 |
| 无视智力看物品说明 | 可行 | 置 `PlayerCamera::alwaysExpandDescriptions=true` 并跳过 `GlobalDark::DistortStr` 乱码化 | `PlayerCamera::alwaysExpandDescriptions`（public static bool；`fld` 实测唯一读取点 `PlayerCamera::ItemHoverDescription`）；`GlobalDark::DistortStr(String)`、`GlobalDark::distortionChars`；文案 `ItemInfo::description` | 低；该开关本就是无障碍设置 |
| 人形音响 | 可行 | 用 `Sound::Play(clip, playerPos, ...)` 在玩家位置播放任意音频 | `Sound::Play(String, Vector2, bool, bool, Transform, float, float, bool, bool)`（public static，另有 AudioClip 重载）；可复用 `MusicManager::main`、`SoundCannon::maxDistance` | 低；注意 `ignoreMixer` 参数影响音量设置 |
| 语言切换 | 可行 | 调 `Locale::ChangeLanguage(name)` | `Locale::ChangeLanguage(String)`（public static）、`Locale::GetAllLanguages()`、`Locale::currentLang` / `currentLangName`、`Locale::LoadLanguage()` | 低；会触发全 UI 重本地化，过场中切换有卡顿 |
| 菜单快捷键 | 可行 | 复用 `KeyBinds::GetBind(action)` 读玩家自定键位，GUI 层自行拦截 | `KeyBinds::GetBind(String)`、`KeyBinds::GetBindName(String)`、`KeyBinds::CacheBind(SettingKeybind)`、private `cachedBinds`；另见 `ConsoleScript::HandleBinds()` | 低；需自行让位给冲突键位 |
| 内置控制台（附加发现） | 可行 | 唤起 `ConsoleScript::instance` 执行命令；其作弊命令只作废成就 | `ConsoleScript::instance`（public static）、`ConsoleScript::TryExecuteCommand(String[], bool)`、`RegisterAllCommands()`、`ToggleActiveState()`、`CheckForCheats()`；`CheckForCheats` IL 实测仅做 `SteamManager::disableAchievements = true` + 红字警告 | 低；能力是游戏自带的，代价是成就作废 |

---

## 建议的落地顺序（风险 × 收益）

排序原则：能「单点 hook + 无状态残留 + 立刻可见收益」的先做；需要先理解状态机的（穿墙、背人、引爆、发电机）押后。

| # | 功能 | 为什么先做 |
| --- | --- | --- |
| 1 | **不卡壳**（`GunScript::JamChance`） | 收/支比最高：单方法补丁返回 0，唯一消费方就是开火流程，无字段写回、无状态残留；先做它是验证 Harmony 注入链路的最小闭环 |
| 2 | **秒开锁 + 开锁指示**（`Openable::instantOpen`、`LockpingMinigame::correctAngle`） | 全部是**公开字段**，不改逻辑；`correctAngle` / `match` 同时支撑「指示器」与「秒开」两个功能，一套读取代码两用 |
| 3 | **物品 / 生物 / 玩家 ESP 三件套**（`Item::allItems` + `FindObjectsOfType<Body>` + `PlayerCamera::main.body`） | 一次把「世界坐标 → 屏幕文字」渲染底座做好，后续陷阱 ESP、箱子指示、开锁指示、炸药倒计时全部复用；数据源已确定（唯一缺口是无全局 Body 表，用 FindObjectsOfType 补） |
| 4 | **无限体力 / 防昏迷**（`Body::stamina`、`consciousness` / `consciousnessFallRate`） | 字段 public 且消费路径集中，玩家体感收益极大（解开小游戏与战斗的时间压力），风险仅在 UI 同步，出问题可即时还原 |
| 5 | **秒医疗三件套**（`AmputationMinigame::cutProgress`、`Limb::dislocated`、`Limb::bandageMinigameSpeedMult`） | 三处都是公开字段/简单写入，作用域限于当前一次医疗动作；同时验证「小游戏框架」这条后续所有 minigame 作弊的公共路径 |

**次优候选**（想要更低风险可替换第 5 条）：**反屏幕特效**（`PlayerCamera::blurPass` / `damagePass` / `bonusPass` + `GlobalDark::main`）——纯渲染层、零状态风险，但收益偏「观感」而非「玩法」，故列于第 5 之后。

---

## 局限与待运行时确认（必须知悉）

1. **纯静态结论**：47 条全部由 Cecil 读取成员签名与 IL 推导，**没有一条经过运行时验证**。「可行」= 已找到可 hook 的公开入口，不等于行为已验证正确。
2. **未验证的隐性前提**：程序集内有 `RPCManager::instance` 与 `ISimEntity`，但未定位到任何对这些状态字段（`Body::stamina`、`Limb::dislocated`、`GunScript::roundsInMag` 等）的服务端校验路径——静态不可证伪，建议先在单人档跑通。
3. **`Body::interactionRange` 是死字段**：全程序集无任何 ldsfld/ldfld/stsfld 引用（`fld` 实测 TOTAL=0）。做「长手」不要用它，真正入口是 `UsableObject::rangeMultiplier`。
4. **视距 / FOV 无程序集入口**：`fieldOfView` / `orthographicSize` 调用点数量为 0，只能运行时直接操作 `Camera.main`，且会连累 `ScreenToWorldPoint` 拾取射线 → 归入「需验证」。
5. **私有字段未逐一反编译**：`MineScript::pressed/exploded`、`ShrapnelMinigame::objects`、`HandCrankMinigame::held` 只确认了存在性与访问级别，语义推断基于命名与周边方法，故列为「需验证」。
