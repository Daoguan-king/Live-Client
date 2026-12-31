# Live 模块总表

共 **80** 个模块，按 GUI 分类排列（战斗 / 玩家 / 医疗 / 移动 / 视觉 / 世界 / 杂项 / 宏，八个分类）。GUI 用 `R-SHIFT` 开关；模块行右侧方块点击即开关。

生成方式：从 Live/Modules/**/*.cs 的 Name/DisplayName/Description 反射元数据抽取。

## 战斗（12）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 自瞄 | `Aim` | 玩家开火瞬间把弹丸方向改向视野锥内最近/最贴近准星的敌人。门禁：`info.ignoreBody` 为真，且这一枪确实在玩家自己的 `GunScript::Fire` 调用栈里（`AimFireGunPatch` 登记、finalizer 清除）——旧版用「枪口距手 ≤3m」，而枪管长度本身就是 0.96/1.93/3.21 m（手枪/步枪/霰弹枪，UnityPy 读 prefab），霰弹枪几何上恒被拒，这就是「只有手枪能自瞄」的原因。炮塔/天花板炮塔/枪雷/守卫的 `Shoot` 不在这段区间，恒被挡掉。候选来自 `EntityCache.Hostiles`（含非 `Body` 的 `BuildingEntity` 生物、`CrystalEnemy` 显现体、守卫）与 `EntityCache.Traps`；「瞄准陷阱」默认**开**（配置键换成 `aimTraps`，避免旧 INI 里的 `traps=0` 把默认盖回去）。瞄点优先 `Collider2D.bounds.center`，不在 collider 形状内时用 `ClosestPoint(枪口)` 校正；`TurretScript::Shoot` 的射线层是 Ground/Body/Limb/Descriptor，陷阱在 L6、显现体在 L10，均在层内。视线判定还会跳过属于目标自身层级（自身/子/父链）的命中——暗影爬行者整只在 Ground 层，旧代码第一下就命中它自己的近侧表面（侧向约 0.375m > 0.35m 容差）而被误判「被墙挡」。（实体名与自瞄/雷达共用同一套官方本地化名，见「透视 ESP」的命名说明） |
| 自动拉栓 | `AutoRack` | 泵动枪开火后自动完成「拉栓—推回」两段动作；半自动/全自动由游戏本身循环，无需干预。 |
| 自动装弹 | `AutoReload` | 手持枪械缺弹时自动从背包取弹药装填：弹匣枪插弹匣（`!hasMag || roundsInMag <= 0`，空弹匣先用游戏自己的 `UnloadMag` 卸下再装），管式枪逐发喂弹。 |
| 自定义射速 | `CustomFireRate` | 开火时把 desiredGasTime（枪机复进间隔）按倍率缩短，适用于半自动/全自动枪械；泵动枪节奏由拉栓决定。缩短后的复进间隔有 1.25 帧下限（约 30 发/秒封顶）：低于一帧会把 `gasTime` 打成负值、枪机冻在开位，这正是旧版「有概率卡壳」的真因。 |
| 不掉耐久 | `Durability` | 玩家侧三条耐久写点全部跳过：开枪磨损（`GunScript::Fire` 的 `condition -= conditionLossPerShot*0.01`）、护具受损（`Limb::DamageWearables`）、物品自然老化（`Item::HandleDecay`，含电池掉电）；开关「保护背包」默认开。另外两条边界：耐久回补只放行 `rotSpeed < 0` 的（icepack −0.9/s、chestdrain、spacedrain），正常腐坏照旧拦；开枪后的耐久回填只补回本枪扣掉的那部分，不再顺手把枪补满。 |
| 无限子弹 | `InfiniteAmmo` | 弹匣未满即补满（含打空的那一发——旧版只补非空弹匣，导致全自动枪打空后击针不复位、扣扳机无反应）。弹匣枪不走 `roundsInMag` 而是弹匣物品：模块在 `LoadMag` 之后把插上的弹匣回满，并每 0.5s 回满背包里的空弹匣（`magCapacity` 全程序集只有 LoadMag 读、无写入点，所以直接补字段对弹匣枪无效）。不造弹药、不改耐久、不改卡壳概率。**没插弹匣时同样生效**：游戏的开火门禁与 `Fire` 都不读 `hasMag`（它只用于选贴图），缺的是容量与上膛两环——容量兜底为 1、上膛交给 `GunCycle`；刻意不写 `hasMag`，否则「退弹匣」会凭空搓出一只弹匣。不再把背包里的空弹匣无条件回满；关闭模块时清掉幽灵弹量。 |
| 近战范围 | `MeleeRange` | 攻击瞬间把 AttackInfo.distance（挥击盒 / 刺击射线的长度）乘以倍率；空手与所有近战武器一并生效，不影响枪械。 |
| 近战攻速 | `MeleeSpeed` | 近战命中/挥出后把角色攻击冷却按倍率缩短，并同步 UI 冷却圈；空手与所有近战武器一并生效。 |
| 不卡壳 | `NoJam` | JamChance() 归零，并在开火后撤销卡壳分支留下的 `gasTime` / `racked` / 枪膛弹壳残留——否则会出现「卡一次就永久哑火」。 |
| 无后坐力 | `NoRecoil` | 开火瞬间把 knockBack（物理反冲 + 抬枪角度）置 0，可选同时把 verticalSpread（弹道散布）置 0；开火结束立即还原原值。 |
| 自动破坏 | `AutoBreak` | 自动对准并打掉角色周围的可破坏地面物件（陷阱、尖刺/尖刺藤、铅灌丛、物资箱这类 `BuildingEntity` 装饰物），默认**关**。候选先取 `EntityCache.Traps` 与 `Containers`（同一张 0.5s 快照），尖刺藤/地菱树/铅灌丛这类两边都不收的装饰物另补一次 1s 节流的 `FindObjectsOfType<BuildingEntity>` 兜底。可破坏判据全读组件字段：`health > 0`、`!indestructible`、`!cantHit`、`!animal`、物体上没有激活的 `Body`，玩家自用的固定装置（加热器/维生舱泵/淋浴/按钮/灯具）不打；判据作用在**瞄点碰撞体自己的** `BuildingEntity` 上（扣血只认命中体自己的组件），所以「父物体有壳、碰撞体在子物体」的物件不会再漏排除。出手复用玩家当前的枪（`GunScript::Fire`，方向由本模块的 `TurretScript::Shoot` prefix 改写）或近战（`Body::UseItemInHand` → `Body::Attack`，先写 `targetLookPos`），带攻击间隔。 |
| 杀戮光环 | `KillAura` | 自动瞄准并攻击实体（敌对 / 幸存者 / 商人 / 动物 / 全部可筛），默认**关**。选靶直接复用 `EntityCache.Bodies` 与 `Hostiles`（与 ESP/雷达/自瞄同一张 0.5s 快照，不另扫场景），瞄点与视线公式与「自瞄」同源（抽到 `CombatUtil`）。攻击入口是玩家自己的枪（`GunScript::Fire(false)`，方向由本模块的 `TurretScript::Shoot` prefix 改写）或近战（`Body::UseItemInHand`）。与「自瞄」共存：方向改写只在本模块自己调 `Fire` 的那段同步调用里生效（补丁 `Priority.Last` 且只认自己的 pending），玩家手动开的枪仍归自瞄。 |

## 玩家（15）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 我有洁癖 | `AutoClean` | 污垢值恒为 0：血迹与脏污不会显示，也不会影响情绪与商人互动。 |
| 自动吃喝 | `AutoEat` | 饥饿低于阈值吃食物、口渴低于阈值喝背包里的液体容器（走 `WaterContainerItem.Drink`），两个阈值独立可调。食物与液体各有一份黑白名单，界面是矿透那套「分类 → 条目 → 加入/移出/清空」选择器（分类取自 `ItemDatabase`，液体取自 `Liquids.Registry`），配置里仍存 id 逗号串、旧 INI 原样兼容；白名单为空时退回旧的自动判定，黑名单永远优先排除；目标选择走统一的 `PickerWindow` 面板（与刷物品/刷生物同一个：滚动条可拖、点轨道空白翻页，「数量」在耐久上方，窗口可拖拽/拉尺寸/记位置） |
| 保持心情 | `Mood` | 每帧写玩家 `Body.happiness` 底数，并额外 postfix `Body::get_totalHappiness` 直接钉住界面读到的推导值——旧版只写底数，疼痛/失血/饥饿/惊恐/洗脑各自还会打折，于是「设 100 显示 96」。关闭时还原进入前的底数。 |
| 刷好感 | `MerchantFavor` | 把场景内商人好感度写成滑条值（每秒刷新）。量纲就是游戏自己的 `TraderScript.reputation`：**0–200**，200 是交易界面的满条与满读数（`UpdateTradeTexts` 按 `reputation / 200` 画条、文本 Clamp 0..200），默认 200。关闭时只回滚「当前值仍等于我们写入值」的商人，已失活或被游戏改过的商人保留基线。 |
| 无昏迷 | `NoBlackout` | consciousness 恒定 100，疼痛与休克再也不会让你昏迷（死亡判定不看该值，死亡流程不受影响）。 |
| 不倒地 | `NoRagdoll` | 玩家永不进入布娃娃状态：陷阱、爆炸冲击、休克击倒都会被忽略（死亡时仍然正常倒地）。 |
| 隔空取物 | `Reach` | 放大交互距离（10 * 倍率，默认 3 倍）；「穿墙取物」开关额外接管 `Body::DoPickupCheck`——拖进背包走的是这条硬编码 `Distance < 10f` + Ground 层 Linecast 的路径，不接管则过不了墙。 |
| 无限体力 | `Stamina` | 每帧把玩家体力回填到设定值，跑跳、攻击、手摇都不再消耗。 |
| 保持温度 | `Temperature` | 每帧把玩家 `Body.temperature` 钳在滑条值（32–41 ℃，默认 37）。体温是摄氏 Single，游戏自己按 `MoveTowards(37, 0.05)` 回归；本模块只覆盖玩家。关闭时还原进入前的温度。 |
| 脆皮生物 | `FragileCreatures` | 把指定生物的血量钳到 1（摸一下就死）。血量载体是 `BuildingEntity.health`（`_health < 0.5` 才判死，所以写 1 不会自杀，之后任何伤害必死）；每 0.5s 只往下钳、绝不抬高，`indestructible` 跳过。选择器按「动物 / 其他实体」分组，候选取自当前场景真实存在的实体；**名单为空 = 没有目标**（清空即停止钳制）。所有被钳实体都会按 `InstanceID` 记录钳制前原值，并在「清空名单 / 移出名单 / 实体销毁 / 关闭模块」四条路径上立即写回、写回后从字典移除（幂等）。商人带 `TraderScript` 时下限取 200.01：它的脚本以 `health >= 200` 判存活（`TraderScript::OnWillRenderObject` IL_0869-0879），钳到 1 会直接进尸体分支；目标选择走统一的 `PickerWindow` 面板（与刷物品/刷生物同一个：滚动条可拖、点轨道空白翻页，「数量」在耐久上方，窗口可拖拽/拉尺寸/记位置）还原血量加存活门禁（已死的不复活）、ID 复用校验，OnDisable 的还原顺序也已理顺。 |
| 永不耳鸣 | `NoTinnitus` | 三处一起压：每帧把 `Body.hearingLoss` 清零（它经 `HandleAmbientSound` 换算成 `SoundCutoff` 低通，是「闷响」的来源）、把 `PlayerCamera.globalMuteTime`（爆炸致聋计时，按 -15 dB/s 压全局音量）清零、吞掉 `Sound.Play("tinnitus")` 这一个音效字符串（全程序集只有 3 个播放点）。 |
| 小狗抖水 | `Wet` | 每帧把玩家 `Body.wetness` 归零：湿透会让体温按 `wetness * 0.001` 每帧掉、材质 `_Wetness` 变湿、滴水粒子变多，归零后一并消失。关闭时还原进入前的值。 |
| 无中生有 | `Conjure` | 默认**关**：手持配方的材料不足时仍按游戏自己的 `Recipe.GetItemsForRecipeThorough` 产出成品——缺料只补空位，空槽不扣任何东西，产物只生成一次（连点不会刷出多份）。 |
| 人生修改器 | `LifeEditor` | 默认**关**：躯干 21 个字段（源自 `BodyFields.Rows`）+ 每个肢体 9 个字段 + 负面状态 + 技能经验，滑条/数值写回前按游戏自己的 `Clamp` 值域钳制；工具条有「全部治疗」「满血」「清空负面」「重置为默认」。窗口是 `LifeEditorWindow`，只在游戏内生效。两处实机修复：按钮的命中判定坐标错配（矩形在内容组、鼠标是屏幕坐标）导致过去点「写回」毫无反应，已统一坐标系；写回的值在窗口打开期间**持续保持**（躯干字段每帧被游戏重算，不保持就被立刻覆盖），关窗即停止保持。1.4.1：新增可点击人体图（`LifeEditorWindow` 的「器官（按肢体）」分组内，15 个热点 = 头/胸/腹/右上臂/右前臂/右手/左上臂/左前臂/左手/右大腿/右小腿/右脚/左大腿/左小腿/左脚；按 `LimbState` 着色：正常绿 / 受伤琥珀 / 严重红，悬停或选中在下方一行显示部位名 + 皮肤% / 肌肉%；点击热点 → 选中高亮、展开该肢体子分组并把滚动条定位到该分组标题）。肢体名改用插件自己的语言键 `le_limb_0..14`（带左右，不依赖游戏 `Locale` 的 limb.shortName）。新增 `window_key`「人生修改器窗口快捷键」（默认无）：仅在模块启用时轮询，改键捕获 / 文本编辑期间不触发，与模块 Bind 同键时不触发窗口开关、只记一次日志。 | 1.4.2：补上「双眼失明」`bothEyesGone`（此前躯干表只列了 `eyeGone`）——游戏 `Body::HandleVariableUpdates` 每帧把「bothEyesGone && !eyeGone」清回 false，所以 `LifeEditorWindow.EnsureEyesPair` 在写回/保持 `bothEyesGone=true` 时自动把 `eyeGone` 一并置真；标签改为「单眼失明 / 双眼失明」。
| 忍者 | `Ninja` | 默认**关**。**生效的**：地面炮塔与枪雷（扫描前压掉 `beepTime`/`didBeep`，直接走「已发现」分支）、接触式陷阱（地雷 / 电圈 / 捕兽夹 / 尖刺踩踏，在触发入口判定碰撞体属于玩家才吞）、掉落式陷阱（钟乳石 / 冰锥 / 碎颅者 / 落盖菇，开始倒数前就被拦下）、音波炮（整台停摆：它只结算玩家本体）、顶置炮塔（每帧归零 `timeSawMovement`，不开火也不播枪声，瞄准与警示灯照旧）、射线型陷阱（尖刺 `SpikeStabberScript::CheckStab` 的向上 6 单位、风扇 `FanTrap` 两片扇叶 6.5 单位的射线结算，判据都是「射线里第一个命中是玩家」）。**冷冻无人机也管**（`drone` / `follow` 默认开）：`drone`（默认开）拦三条路径——开壳发现（`Open` 只被玩家距离触发：Update 玩家<64 / OnWillRenderObject hidden 且玩家<10，整段吞掉，伪装态不现形、闭合态不开壳）、开壳射击（复刻 `FireShot` 命中顺序，第一命中是玩家才跳过，生物挡前照常打生物）、伪装态砸头扑倒；`follow`（默认开）跳过追随推力并清零速度；不再有 `safe` 保守模式设置（1.4.0 最终版移除）。`Open()` 的开壳发现由 `NinjaDroneOpenPatch` 整段吞掉：忍者生效时伪装态不现形、闭合态不开壳。启用忍者前已开壳的无人机不再伤你/追你，计时到点后自然 Close。schema 1→2 会把老配置的 drone/follow 一次性抬到新默认开。**仍会伤到你**：电锯、铁丝网、地刺玻璃、仙人掌、落石与箱子、辐射区——都是纯物理接触或 Body 上的辐射累加，没有「是不是玩家」的入口。排查用 `diag` 开关（默认关）：玩家字段变化时记一行上下文，并附 40 单位内的无人机 / 陷阱 / 补丁状态。所有判定只对玩家生效，同一批陷阱对其它生物照常生效。 |

## 医疗（7）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 截肢大师 | `AmputateMaster` | 截肢小游戏瞬间完成：切到第一刀就判定断肢，后续清理流程仍由游戏执行。 |
| 抗干扰 | `AntiDisturb` | 掐掉 `Body::BrainControlReverse` 协程（返回空协程），脑外伤引发的画面镜像与操作反向一起消失；默认**关**。 |
| 包扎大师 | `BandageMaster` | 包扎小游戏自动推进，但**按出血量缠**：`bandageSlowAmount >= bleedAmount`（两者衰减/止血都按 1.25/s，量纲一致）即视为已覆盖，立即收手，剩下的绷带留给人手；每缠一次复判，绷带 `condition` 见底也停。「智能包扎」开关（默认开）关掉即回到旧的无脑缠。进会话时若本来就被覆盖，则一个动作都不做（不吃绷带、不叠阿片）。 |
| 正骨大师 | `BoneMaster` | 正骨小游戏瞬间完成：打开即复位脱臼关节并关闭小游戏。 |
| 万灵药 | `Immortal` | 一次性全身治疗，成功后自动关闭。**默认只治伤**：单肢走游戏自己的 `Limb::Heal()`（肌肉/皮肤回满、骨折与脱臼计时器归零、感染/出血/疼痛/碎片清零），另补 `bandageSlowAmount = 0`，再写 21 个躯干字段（脑/血容量/血氧/血压/心率/血管/呼吸/中风/栓塞/气胸/脓毒/感染/**辐射病**/内出血/创伤/听力/爪/毁容/失明等）；**不碰**饥饿、口渴、体温、体重、精力、心情、意识、体力这些常规数值，也不拆掉药物组件。勾选「包括体重、饱食度等」才改走完整 `Body::Heal(false)`（等价旧版）。内部 Name 仍是 `Immortal`，改名会丢旧配置。 |
| 抗辐射 | `Radiation` | 把玩家辐射钳到滑条值，单位就是界面上的 **gy**（0–30，默认 0）。内部 `Body.radiationSickness` 是 0–100，`WoundView::UpdateView` 里乘 0.3 再格式化成 `{0:0.0}gy`，所以写入是 `gy / 0.3`；游戏拿**原字段**判闪红——`radiationSickness` > 25（界面约 7.5gy）就闪红（`WoundView::UpdateView` IL_0c78-0c84：ldfld radiationSickness / ldc.r4 25 / cgt），30gy（= 100）才是满格。关闭时还原进入前的值。 |
| 拔片大师 | `ShardMaster` | 拔弹片小游戏打开即完成：碎片一次性清空，小游戏自动关闭。 |

## 移动（12）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 空中跳跃 | `AirJump` | 滞空时按跳跃键再跳一次（用玩家自身起跳速度）。不消耗体力、不改游戏跳跃状态；GUI 打开时自动不响应。 |
| 反重力 | `AntiGravity` | 关闭玩家重力（不影响其它角色）。不写速度，因此仍可用原有键位水平移动、也还能正常起跳。 |
| 定点传送 | `Blink` | 传送到鼠标所指的世界位置，传送后自动关闭。默认快捷键 F。 |
| 负重行走 | `CargoWalk` | 不再因为负重/超重而减速（临时清除 overEncumberance 与负重速度系数，逐帧计算不写存档）。 |
| 攀爬速度 | `ClimbSpeed` | 按倍率缩放攀爬时的垂直输入（上下都受影响），攀爬进度与位移同步缩放。仅玩家生效。 |
| 飞行 | `Flight` | 用移动键（默认 WASD）直接控制飞行：水平/垂直速度分别可调，松手悬停不落。关闭后立刻恢复重力与原有移动。轨迹线已并入本模块（`trail` / `trailColor` / `trailLife` / `trailWidth`，240 点），不再单独占一行。 |
| 耶稣 | `Jesus` | 自动漂浮在水/熔岩等液体的液面上（近似实现：游戏没有浮力系统，靠每帧给垂直速度并关重力）。飞行开启时由飞行接管。 |
| 跳跃高度 | `JumpHeight` | 按倍率放大玩家的起跳初速度。仅玩家生效；负重(hasCargo)分支仍按游戏原逻辑跳过乘算。 |
| 穿墙 | `NoClip` | 关闭玩家所有碰撞体，可穿过地形与墙面。关闭时若发现角色卡在地形里或已掉出地图，会回到开启时的安全位置。 |
| 无摔落伤害 | `NoFall` | 落地时不再结算肢体冲击伤害。默认只对玩家生效；关掉“仅玩家”后对所有角色生效。 |
| 不脚滑 | `NoSlippery` | 站在冰面等 slippery 方块上不再打滑（清除游戏每帧算出的 slippery 状态）。液体造成的打滑不受影响。 |
| 移动速度 | `Speed` | 按倍率同时放大水平加速度与游戏限速（只放大加速度会被限速夹回）。仅玩家生效。 |

## 视觉（13）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 反屏幕特效 | `AntiEffects` | 逐项关闭游戏真实存在的屏幕特效（屏幕材质参数 / 晕屏暗角 / 致盲 / 全局变暗）。已覆盖 mainScreenPass 的 `_Pain/_LowOxyAmt/_Dirtyness/_FrostAmount/_OverheatAmount/_InsanityFX/_BadFocusAmount/_Stamina/_Consciousness/_SaturationMult/_Brightness/_BrightMult/_PosterizeSteps/_NightVisAmount`、blurPass 五项、damagePass 的 `_EyeDamage/_BrainDamage/_Bloodloss/_DirectionMult`、bonusPass 三项。「血迹」只清 `damagePass._Bloodloss` 叠层——**绝不写 `_BloodAmount`**，那是血量着色值，清零等于每帧强制失血灰视（这就是旧版关血迹变黑白的原因）。 |
| 透视 ESP | `Esp` | 方框标注物品、生物、陷阱与容器；物品名走 `ItemInfo.fullName`（游戏内本地化名，不再是 prefab 英文名），「显示身上/背包物品」开关默认关，携带判据三条取并（`Body::GetAllItemsThorough()` 清单、`slots[i]` 直接子物体、祖先里有 `Body`/`InventorySlot`），身上的容器也一起跳过。**水晶**（第七层那些带随机效果的水晶）有独立开关与颜色，标签按多行显示（第一行水晶名、之后每种效果一行，超过 8 行折叠成「… +N 种」），不会再被单行截断，效果名用游戏自己的 `Locale.GetBuilding(效果类型名)`，可关「穿透墙体」；**球舱**（`techball`）没有 `Container` 组件，已单独并入容器层，所以 ESP 与查找都能命中。**陷阱层不再按类型白名单**：一次 `FindObjectsOfType<BuildingEntity>()` 后由两道判据筛（结构判据 + 读组件 IL 判断「能不能直接伤到玩家」），碎颅者（`skullcrusher` = `StalactiteDropper` + `DamagingCrate`）与尖刺（`spikestabber`）都在内；IL 扫描不可用时退回旧 8 类兜底。**有血量但不是 `Body` 的敌对实体统一走 `EntityCache.Hostiles` 层**：守卫（`GuardScript`）、`BuildingEntity.animal` 为真的生物（如暗影爬行者 `shadecrawler`）、以及挂 `SpiderHandler` 的兜底，名字取 `BuildingEntity.fullName`（= `Locale.GetBuilding(id)`），血条按 `BuildingEntity.health`。**实体命名统一用官方本地化名**：冷冻无人机（Cryo-drone / 官方译名）的 id `laserdrone` 在伪装态下的官方本地化名就是「物资箱」，开壳才是 `laserdrone2` = 冷冻无人机，所以身份按组件 `LaserDroneScript` 判、不按名字或 id —— 伪装成箱子的它也会显示真实身份；旧名「激光无人机」仍能作为查找/搜索输入（别名表里与「冷冻无人机」「Cryo-drone」同组）。 |
| 全知之眼 | `Eye` | 解除「未植入芯片」下的视野遮罩限制：接管 `PlayerCamera::HandleLineOfSight`，用整圆顶点喂 `VisionMask::UpdateMask`，于是墙后也能看见（但**不能隔墙看见物质/方块**，那是地形渲染）。不改 `unchippedMode` / `lineOfSight` 这类存档相关状态。 |
| 爆炸物倒计时 | `ExplosiveTimer` | 画出地雷引信（0.8s）、枪雷冷却（6s），以及**已点燃的炸药棒引信（5.0s，含刚扔出去还在飞的）**。炸药棒没有引信字段，靠 `CustomItemBehaviour.data[0]` 的 false→true 跳变记时刻。 |
| 视野 | `Fov` | 60–140°，默认 90°（正交相机约 1.73 倍）。按 `tan(θ/2)/tan(30°)` 换算 orthographicSize，写入在 `PlayerCamera::LateUpdate` 之后；读数显示实际倍率与实际 size。视野外叠加层固定「隐藏」（`renderer.enabled = false`），不再提供同步缩放选项——缩放会把雾幕/遮罩拉成整屏灰块；「遮罩视野同步」（按倍率放大 `VisionMask.farDistance`）保留。 |
| 灵魂出窍 | `Freecam` | 接管游戏自己的自由相机（`PlayerCamera.isFreecam` + `ConsoleScript.freecamPos`），WASD 按滑条速度移动，带渐隐轨迹，并可画一条从画面中心指向角色本体的连线（避免找不到自己）。出窍期间**无条件冻结本体**（`forceNoMovement` + 清 `moveDir`，压在 `PlayerCamera::HandleInput` 之后），关闭时全部还原。 |
| 开锁高亮 | `LockHighlight` | 高亮场景里的 Openable（撬锁点 / 密码锁 / 可直接开启），可选显示开锁小游戏进度与密码；「有效角度扇形」开关在撬锁小游戏里把 `correctAngle ± anglePrecision` 叠画成环带，即界面文案「有效开锁范围」的两倍角。 |
| 夜视全亮 | `NightVision` | 改写游戏自己的 _Brightness / _NightVisAmount 屏幕材质参数，并抬高 Light2D 环境光强度。不使用全屏叠加色。 |
| 雷达 | `Radar` | 小地图式实体雷达，可拖动，框体尺寸 96–520 可调（点数缩放按 `sqrt(尺寸/96)` 跟随）；携带中的物品已从物品层过滤掉，敌对实体走 `EntityCache.Hostiles`（含暗影爬行者这类非 `Body` 生物）。默认在非游戏界面不画（`worldExists && !generatingWorld` + `!PauseHandler.paused` + 玩家身体存在）；「界面设置 → 非游戏界面隐藏 HUD」统一控制状态栏与注射 HUD 的同类行为。（实体名与自瞄/雷达共用同一套官方本地化名，见「透视 ESP」的命名说明）与 ClickGUI 窗口重叠时不穿透拖动（起拖前过 `HudLayer.PointerOverClickGui` 门禁）。 |
| 状态栏 HUD | `StatusHud` | 常驻小面板，**24 行**且每行一个独立开关（默认全开）：脑组织 / 意识 / 疼痛 / 血量 / 出血速度 / 免疫力 / 体温 / 饥饿 / 口渴 / 反胃 / 体重 / 心情 / 精力 / 呼吸频率 / 辐射 / 心率 / 血压 / 血氧 / 力量 STR / 韧性 RES / 智力 INT / 剩余时间 / 体力 / 层数。三个写定的取舍：反胃读 `Vomiter.vomitTime`（游戏没有 nausea 字段，显示到呕吐阈值的进度）；体重固定 kg、不跟随游戏的 lb/brg 单位设置；心情可能为负，只显示带符号数值不画 0–100 条。血量与游戏血条同公式（脑与各肢体取最小），出血速度换算成升/分、`totalBleedSpeed` > 0.06 闪红，辐射 > 25 即约 7.5gy 闪红，血压高压 = `bloodPressure`、低压 = ×0.66。0.5s 节流刷新，缩放 0.6–2.5，位置可拖动（仅 GUI 可见时），鼠标靠近 0.12s 内淡到 0.25、GUI 打开期间保持不透明；剩余时间在 `maxTimePerLayer == 0` 的层不显示。「层数」按游戏口径显示 `biomeDepth + 1`（1 基，不再直接显示 biomeDepth 而少 1）。与 ClickGUI 窗口重叠时不穿透拖动（`HudLayer.PointerOverClickGui` 起拖前门禁）。 |
| 注射剂量 HUD | `InjectionHud` | 第一行「{剩余}/{总量}mL」（总量 = 这支注射器注射前的液体总量，剩余 = 总量 − 本次已注入），第二行「已注射：」，之后每种药剂一行「药剂名：XXmL」。注射小游戏一打开就显示（`MinigameBase.main.currentMinigame is SyringeMinigame`），没注射时是 `0.0/总量mL`；鼠标靠近时整体淡出到 0.25。观察点是 `WaterContainerItem::Inject` 的 Prefix（Postfix 太晚——`Drain` 已清空栈），用游戏自己的 `CalculateDrain(amount)` 读分摊结果：满速小游戏是 `mult * 80`（80 ml/s），`Liquids.Registry[liquidId].injectable` 为真才计入。药剂名走 `Locale` 本地化，取不到才退回 liquidId。与 ClickGUI 窗口重叠时不穿透拖动（`HudLayer.PointerOverClickGui` 起拖前门禁）。 |
| 轨迹预测 | `Trajectories` | 拿枪时与真实弹道同源：起点 = `GunScript.barrel.transform.position`（游戏 `Fire` 里的 `pos`），方向 = `(transform.right + transform.up * Random.Range(-1,1) * verticalSpread) * sign`，终点 = 沿该方向第一处 Ground 命中；霰弹枪按 `atan(verticalSpread)` 画半圆散射扇形（两条边线就是 rand=∓1 的那两颗弹丸），颜色可配。手持可投掷物时用游戏自己的 `Body.ThrowVelocity` + `Physics2D.gravity` 做欧拉积分（步长取 `Time.fixedDeltaTime`，限制 0.0001–0.05s）——弧线随按住时间变远、落点画圈，可继续 1–4 段反弹（每段衰减）。起点用手持物品自身的 `transform.position`（槽锚点在身体中心偏下，用它会让整条弧线看起来偏上），碰撞层含 Ground/Wall/BlockGround/BuildingHit；枪械与空手仍是直线射线。 |
| 杀意感知 | `KillSense` | 默认**关**：把陷阱真实的攻击判定范围画出来，而不是凭感觉画个圈。钟乳石/冰锥/碎颅者 = 向下 40m 射线（`StalactiteDropper`，`DropReach`）；尖刺 `SpikeStabberScript` = 向上 6m；炮塔 = 200m 且被 Ground 层截断；顶置炮塔沿 `-lowerGun.up` 实时跟着炮管转；枪雷 = 1m 扳机 + 200m 弹道；地雷 = 12m 爆炸圆；音波炮 = 径向 + 视线（不是扇形）；辐射 = 按 `radAtZero` 反解出剂量 0.1 的等剂量半径（`R = sqrt(max(1, radAtZero/0.1))/0.3`；辐射桶约 21.7m、废燃料约 25.8m），画**真实圆环 + 圆心十字 + 半径读数**——正交相机 size 5 只有 10m 视口高，20m 以上的圈整圈常在屏外，十字保证源头可见、数字给出尺度；发现路径除陷阱层与水晶层外还直接扫场景里的 `RadioactiveObject`（水晶的辐射是运行时挂的组件，按组件类型扫才不会漏）。不画的：BearTrap/FanTrap/Sawblade/LaserDrone/Coil/活塞/弹跳板/BarbedFence/GroundGlass/Geyser/GrabberPlant（脚本内没有距离字段）。1.4.1：红线按 Ground 层截断（与 Esp/Aim 同一掩码）——射线起点沿方向前移 2 cm（`RayStartShift`）离开自身安装面，并跳过属于陷阱自身层级（本体 / 子树 / 父链）的碰撞体；不再跳过 `distance < 0` 的命中，因此盖住炮口的方块（起点在方块内时 chunk 的唯一命中是 distance 0）会把红线截到 0.02 m，不再穿墙 200 m，与游戏 `Shoot` 遇 layer 6 即 break 一致；贴地/贴顶安装的尖刺、钟乳石、顶置炮塔、枪雷等不会被自身安装面误截成 0 长度。 |

## 世界（13）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 自动拾取 | `AutoPickup` | 每 0.2 秒把范围内地上的物品收进背包（走游戏的 DoPickupCheck + AutoPickUpItem；被地面遮挡或超过 10m 的不捡）。 |
| 一键引爆 | `Detonate` | 按引爆键引爆场景里的炸药与地雷；「背包炸药」开关（默认开）额外在玩家位置复刻 `DynamiteExplode` 参数（range 18 / structuralDamage 2000）并销毁该物品——携带中的炸药 transform 停在装入那一刻的容器坐标，按位置永远找不到。 |
| 秒撬锁 | `QuickLockpick` | 对上锁的门/箱/密码门使用即开：跳过撬锁小游戏，直接执行游戏的 instantOpen 分支（建筑血量清零，照常破坏掉落）。 |
| 跳层 | `SkipLayer` | 用游戏自己的 `RegenerateWorld` 直接把世界重生成到指定层（两次确认，上限同游戏）。启动前按游戏自己入口 `ContinueRun` 的判据做 preflight，并补上它下潜前的清理（`body.forceWalk = false`、关掉存档面板）；启动放在 `OnUpdate` 而不是 IMGUI 回调里。**完成判据是 `generatingWorld` + `doingRegen` + `instantiatingWorld` + `loadingObject` 四者**——只看 `doingRegen` 会在 `InstantiateWorld` 之前的空档误报。90 秒硬超时：世界仍在生成时只提示退主菜单（绝不动 `generatingWorld`，此时 chunks 可能为 null），世界没在生成只是 `doingRegen` 卡住时才反射释放该闩。协程启动异常会回滚 `biomeDepth`。另有开关「跳层后清理世界物品」（默认关）：游戏 `Clear()` 只销毁 parent 为空或名为 DOSPAWN 的 `Item`，挂在角色/容器下的旧物品会留到新世界；开启后按跳层前捕获的实例引用精确清掉（引用相等且不在玩家层级下才销毁，取不到玩家身体就跳过）。**层号口径（1.3.1 修正）**：玩家看到的层号 = `biomeDepth + 1`，而 `RegenerateWorld` 在 `WaitUntil(darkening)` 之后还会再把 `biomeDepth` 加 1，所以启动前写的是 `biomeDepth = target - 2`（`WorldGenState.BiomeDepthForTarget`）——+1 后 = target−1 → 显示 target；旧代码写 `target - 1` 会整高一层。上界取 `amountOfLayers`（与游戏一致）。「跳层后清理世界物品」的 `CleanLeftovers` 改为遍历 `CaptureItems` 保存的直接引用，不再读完成时的 `Item.allItems`。**沙盒模式（教程沙盒 SandboxCourse）下拒绝跳层**并提示「沙盒模式只有固定的一层，不支持跳层」——沙盒里 `RegenerateWorld` 会把沙盒地图换成正常生成的世界（尸体/柠檬水罐/间歇泉/食物箱等）；`amountOfLayers <= 1` 的单层世界同样拒绝（「本局只有一层，没有可跳的目标层」）。 |
| 强制保存 | `ForceSave` | 点一次「保存并返回主菜单」（二次确认 3 秒内有效）：按游戏自己的存档流程 `SaveGame()`（新版写出一个 GUID 名的 `*.sv` 新槽）并在保存前把 `biomeDepth` 临时减 1 复刻 `ConsoleScript` 的存盘口径，然后 `PlayerCamera::ToMainMenu()` 回主菜单。刻意不用 `WorldGeneration::SaveAndExit()`（它改掉落/陷阱稀有度、写 `PlayerPrefs` 最深层、还发技能经验）。第 9 层及以后拒绝保存（与游戏一致）。 | 1.4.2：新增「存档档位」下拉（第 0 项「新建存档（默认）」= 原行为；其余按 `SaveFile.EnumerateSlots()` 列出目录下每个 `*.sv`）。选了已有槽时：先让 `SaveGame()` 照常写出新的 GUID 文件，再用它的字节 `tmp + File.Replace(tmp, 目标槽, 目标槽 + ".bak", true)` 原子覆盖所选槽，最后删掉新 GUID 文件（主菜单不会多出重复存档，旧内容留在 `.bak`）；目标槽用文件名认，存在隐藏设置 `slot_file` 里（下拉标签带层数/时间，覆盖后会变）；所选槽不存在 → 退回新建并提示；覆盖失败 → 新写出的那份保留并提示；下拉每 1.5 秒用带缓存的 `EnumerateSlots` 刷新。
| 讲价高手 | `Bargain` | 交易界面打开时自动逐次讲价，讲价次数停在惩罚阈值之前（`TraderScript::TryHaggle` 里 `haggleAmount >= 8` 开始扣好感，界面按钮硬门槛是 `< 10`，模块取 7）。每一步都用游戏自己的 `ValueMultiplier()` 实测价格倍率，倍率没变好就回滚并停手；遇到食人族商人（character == 2 会转为「咬人」分支）直接拒绝。每 0.25s 推一步。 |
| 超级矿工 | `SuperMiner` | 近战挖方块时放大结构伤害（只对玩家自己出手生效；最低结构伤害 >0 时徒手也能破方块）。 |
| 大扫除 | `BigCleanup` | 按半径（1–100m，默认 20）清理指定 id 的物品（默认 `casing` 弹壳），目标用分类/条目选择器挑（分类走 wiki 物品库）；两步确认（解锁 → 立即清理），点击时只做一次 `Item::allItems` 快照 + 距离判定，跳过玩家携带物（parent 上溯命中玩家即跳过），销毁走 `Object.Destroy` 而不是容器破裂（后者会把内容撒到地上）；目标选择走统一的 `PickerWindow` 面板（与刷物品/刷生物同一个：滚动条可拖、点轨道空白翻页，「数量」在耐久上方，窗口可拖拽/拉尺寸/记位置） |
| 寻路 | Baritone | 2D 网格 A*：中键呼出快速导航（底部 / 顶部 / 物品 / 生物 / XY / 停止），终端也接受 #goto x y、#top、#bottom、#item 名字、#entity 名字、#stop、#help。只算路与绘制，不替你移动。世界侧用物理采样（Physics2D.OverlapBox 打 Ground 层，按格缓存）判断放得下 / 站得住 / 有藤蔓 / 有水；玩家碰撞箱取运行期 col.size（蹲伏高 = 高 × 0.5），起点格是脚底所在格。跳跃上限用能量法 v²/(2g)×0.9 从 actualJumpSpeed 与 rb.gravityScale 反推，不信设置里的格数。搜索按每帧节点预算 2500 + 总节点 300000 + 2ms 时间片分帧推进，找不到完整路径时给 best-so-far 的部分路径（虚线）。玩家离开已规划路径后会自动按同一目标重算（默认开：普通 0.4s 冷却，上次无解则 3s），搜索进入终态时弹一条「找到 / 部分 / 无路径」提示；中键热键默认 F9：K 会同时呼出游戏自带的「部位选择轮盘」并把面板挤掉（实机确认），所以默认避开 K；热键被绑成 None 时退化成 Mouse2。三轮补充：顶部/底部改成「整行」目标（GoalRow，行内任意一格站得住就算到达，行是往里扫出来的可站行），不再锁玩家所在列的一个点；起点格放不下或站不住时自动吸附到 8 格内最近的可站格并记日志（站在空投箱这类非 Ground 物体上不再「展开 1 节点就失败」）；挖掘带固定惩罚（3 格挖边 80 代价 vs 绕行 15 格 15.3）并且可以整体调倍率，每格单价还按方块耐久（BlockInfo.health / 基准 60，夹 0.25–20 倍）折算，硬岩更贵、软土更便宜（权重滑条 0 = 回到每格同价）；水里新增「出水」边：水面那格是空气且站得住时，可以直接游上去爬上岸（以前水里 canJump 为假、游泳边只连液体，玩家会被困在水池里）；站在已挖开的洞里不再要求落脚才允许继续下挖（修「离空气还差一格就停」）；挖穿地板后如果下面是空洞，会直接落进去并接回走路（修掉「一挖就停不下来」）；挖开总量只提示不吞路径，超出上限时仍画虚线路径；一条路径最多挖开 12 格（设置可调，0 = 不限），超了整条作废并提示「需要挖开 N 格，超过上限」——防的是「盾构机式」一路挖到底；新增「最大横向跳跃距离」（1–8 格，默认 3）允许路径跨过空隙，起跳与落点都要站得住、空中不穿墙，跳不跳得过另说；危险源按半径 2 格标注（本格满额、邻圈半额，炮塔/地雷/辐射的实际影响范围大于一格），倍率滑条上限 40；新增「避开危险区域」（默认开，陷阱/敌对/尸体/岩浆按 4 倍系数加价，玩家脚下恒 0）；断崖处画淡色 ▲/▼ 提示爬升/落下（不保证安全）。二轮补充：物品/生物目标默认跟随同类（到达后自动改寻最近的未到过同类，半径 1–3 格，无候选则停止并提示）；路径按屏幕矩形裁剪后绘制（不再出现只画一小段），可挖方块额外画橙色框（默认关；开启后除水平掘进，还允许从地板往下挖、以及在已挖出的洞里继续向左右/向下掘进，落点按"挖开后的几何"算，因此是乐观边）；移动集新增贴墙下滑与蹬墙跳；面板自身的滚轮受「界面设置 · 滚轮反转」控制；面板底部有一行可直接输入 # 命令（游戏自带终端里输入 # 会被它自己的解析吃掉）。四轮补充：**岩浆与炽热方块默认禁行（硬闸门，不是加价）**——液体 id 6（magma）以及方块 36 heatedrock / 39 mantle 都被判成岩浆，只有打开「允许穿越岩浆」（默认关）才可通行，并按「岩浆代价倍率」（默认 20，1 = 与普通游泳同价）折算；水 / 血 / redsludge 仍是危险加价；跨隙跳可以飞越岩浆，但落点仍要过同一闸门；「挖开」不再把炽热方块当普通方块挖穿 |
| 无视距离放置 | `NoPlaceLimit` | 废料 / 脚手架 / 攀爬绳这类 placeable 物品不再被硬编码的 5 单位落点卡住：接管 `Body::UseItemInHand`（只对玩家 + 手中 placeable），落点改用 `targetLookPos`，预览方块用 Postfix 跟到同一落点；不改 `WorldGeneration::SetBlock`，也不放行地形合法性（`GetBlock > 0` 仍然拒绝）。「含攀爬绳」开关默认开。 |
| 存档修改器 | `SaveEditor` | 默认**关**，且**只在主菜单可用**：新版是**多存档槽**——`persistentDataPath` 下每个 `*.sv` 一个槽（GUID 文件名，无索引文件，按 `LastWriteTime` 倒序枚举；读档成功即删除该槽文件），文件格式仍是 gzip + JSON + ASCII，压缩/解压走游戏自己的 `SaveSystem.Zip/Unzip`。**七个页签**：**存档槽**（第一步选槽 → 身体 36 项含技能 15 / 肢体 12×15 / 物品 4×N / 世界 2 项（`biome`、`totalTraveled`）/ 运行设置（`runSettings` **52 项**，含 `unchipped` 这类难度开关，外加 12 条局级标量）/ 配方（按 `Recipes.recipes` 下标与存档里的 `saved` 一一对应，实测 137 条，可勾选、可按「只看未制作」筛选）。写回前两道硬校验：`runSettings` 的**每项 `Item2` JSON 类型必须不变**（新版按名字查类型，条数会随版本增减——51 → 52，不再因条数变化误报），`saved` 的条数按读入时记下、改动不许越界；`items`/`itemComponents`、`limbs`/`limbComponents` 必须等长按序。`lastHappiness` 有意不开放（只校验它还在）。越界数值一律钳到游戏自己的范围并提示这次钳了几项，类型不符则整批拒绝。**每个槽各有一份自己的 `<槽>.bak`**：写回前自动备份，写完回读校验，不一致自动回滚；没有存档时给一句人话并把「写回」置灰，只有该槽有 `.bak` 时「还原备份」仍可用。游戏内禁用（判据：`HudLayer.InGame` 为假、world 不存在、没有玩家身体，排除暂停菜单）。非 ASCII 名字写成 üXXXX 转义。面板 `SaveEditorPanel` 挂在 HUD 层。 |
| 时间控制器 | `Timer` | 默认**关**：「天堂制造」——改变时间流速。`speed` 滑条 0.1–25.0x（默认 1.0；上限 25x 就是游戏自己的 `UnconsciousFast` 档位，超过 5x 游戏自身会降载：刚体改静态/停模拟、流体音效静音、禁投掷与布娃娃等）；`freeze` 时间静止开关 + `freezeKey` 快捷键。后置补丁挂在游戏唯一的速度入口 `PlayerCamera.SetTimeScale`（以及地震时直接写 1 的 `WorldGeneration.Update`）；暂停 / 过场 / 死亡 / 世界生成中 / 没有世界时一概不动手；关闭模块或离开世界还原进入前的基准值。1.4.0：冻结状态遇跳层时，生成期间先写回基准值、用 unscaled 计时做看门狗，避免把冻结带进新世界；`WorldGenState`/`SkipLayer` 也改用 unscaledTime。另加 `exclude_natural`「排除游戏自然加速场景」（**默认开**，新键 `timer_exclude_natural`）：昏迷 25x / 濒死 3.5x 这类游戏自然加速不压回（期间不接管、不动基准值），醒来或游戏切到任何非自然档位后清掉覆盖标志再重新接管。 |
| 创世神 | `Terraform` | 默认**关**：「更高级的小木斧」——自由编辑地形。左键绘制、右键擦除；笔刷 1–16 格（圆/方）；模式：自由笔刷 / 直线 / 矩形填充；中键吸管取方块；Ctrl+Z 撤销、Ctrl+Y（或 Ctrl+Shift+Z）重做，最多 16 笔；每帧预算 `max_cells` 16–2048（默认 128），超出的排队逐帧排空不丢笔画。批量写盘（内点合并、脏 chunk 一次刷新），每格（含撤销/重做）写后让寻路缓存失效；坐标每帧现读 `Camera.main.ScreenToWorldPoint`，所以 Fov 放大/缩小后鼠标落点与预览仍准；绘制期间只抑制游戏鼠标攻击/用物品与拖拽，不拦键盘移动；**只在当前层有效、不随存档保存**（读档/换层按种子重生成）。**绘制对象**可选「方块 / 液体」：液体 7 种（1 水、2 荧光藻、3 原油、4 树汁、5 污水、6 岩浆、7 猩红垢泥），走 `FluidManager.SetLiquid`，右键擦除写 0；`freeze_fluid` 开关用 Harmony Prefix 短路 `FluidManager.SimulationStep`（凝固液体模拟；默认关）；液体只改液体格、不动方块也不刷 chunk，且只有玩家 ±64 窗口内的液体会渲染。笔刷预览已修（连续段合并，不再断成一格一格）。1.4.1：方块名、分组名与液体名改按界面语言（`L.Language`）从插件内置语言表即时取（液体名对齐游戏 `Locale.GetOther` 的 zh-CN / EN 译文），切换界面语言后立即跟随，不再等游戏语言或场景重载（游戏 `Locale.GetOther` 只跟游戏语言、要重载场景才变）。新增 `window_key`「创世神窗口快捷键」（默认无）：改键捕获 / 文本编辑期间不触发，与模块 Bind 同键时不触发窗口开关。 |

## 杂项（7）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 切换语言 | `LanguageSwitch` | 列出磁盘 `Lang` 目录里的语言文件，点「切换」让游戏自己重载场景并应用该语言。 |
| 刷物品 | `SpawnItem` | 全部操作在「选择器」面板里：左栏搜索 + 分类、右栏明细、数量行、耐久滑条、已添加列表逐行删除，点「生成」用 `Utils.Create` 在玩家脚下生成并补满状态与弹药（注册由 `Item::Start` 自动完成）。**设置弹层里只剩「打开面板」**：分类 / 条目 / 数量三项已隐藏，数量在面板里改、点「添加」时写回 `count`（旧键与默认值一个没动，仍作为面板的初始选中与默认数量）。分类与顺序按 wiki「物品分类清单」（医疗/药品/食物/液体/容器/工具/实用物品/废料/其他/不可获取），**302 个物品 302/302 命中**（2026-12-15 版新增：`flare` 应急信号弹 → 实用物品；`cookedanimalflesh` 烤熟的动物肉块 → 食物），游戏内部 category 只在漏项时兜底。 |
| 刷生物 | `SpawnCreature` | 万物皆可刷：左栏搜索 + 列表、右栏明细（可滚动）、耐久滑条 + 「添加」、已添加列表逐行 ✕ 删除，底部「到指针」/「确认」，窗口可拖拽、可拉尺寸、记位置。生成走 `Utils.Create(String)`，生物 id 就是预制体名（与游戏 `spawn` 命令同一约定），名单来自 `Resources.LoadAll("")` 按 `Body` / `BuildingEntity.animal` 过滤（当前实测 12 个预制体）——所以新版本多出来的生物不用改代码也会出现。刷物品复用同一个窗口（`PickerWindow`）。**设置弹层里同样只剩「打开面板」**：数量在面板里改、点「添加」时写回 `count`（旧键与默认值保留，作为面板的默认数量）。 |
| 无视智力 | `IgnoreIntelligence` | 把玩家 `Skills.INT` 抬到设定值，绕过配方可见性/识别/阅读/撬锁等级等智力门槛；关闭时若游戏未自行改动则还原原值。开启期间**吞掉玩家本体的 INT 经验**（`Skills::AddExp` prefix）：钉住的等级再升级没有意义，而升级链在 41 级以上会溢出成死循环（见限制表）。另用 `UpdateExpBoundaries` postfix 修补已溢出的负阈值。 |
| 查找 | `Search` | 按关键词在屏幕上高亮匹配的物品与生物（匹配合成标签、prefab 名、`ItemInfo.fullName`、`Item.id`、`Item.label`，并借 `LocaleAliases` 用 Lang 目录的双语对照做跨语言匹配，于是中文安装下输入 Ripped dressing / Bruise kit 也能命中；敌对实体走 `EntityCache.Hostiles`，所以搜「暗影爬行者」也能命中）；另有关注列表（分类 → 条目 → 加入/移出/清空，与矿透同一套选择器；类目含物品各分类 + 生物/实体 + 陷阱 + 容器 + 水晶），关注项不依赖关键词恒显示，也可以用「物品分类 → 物品」两级下拉直接选出目标；屏幕外目标画屏幕边缘三角箭头 + 距离（上限默认 8）。结果直接画在 HUD 上；目标选择走统一的 `PickerWindow` 面板（与刷物品/刷生物同一个：滚动条可拖、点轨道空白翻页，「数量」在耐久上方，窗口可拖拽/拉尺寸/记位置）**命中上限 300 条**并显示「已显示最近 300 / 共 N」，避免满屏都是高亮。 |
| 音响 | `SoundPlayer` | 本地音乐播放器（不再是「枚举游戏内置音效」）：支持 **wav / ogg / mp3 / FLAC**，曲库**递归**扫描 `%USERPROFILE%\Music\LiveMusic`（可改；实测 48 个顶层 + 39 个嵌套），播放器窗口 `MusicWindow` 可拖拽并记忆位置。**切歌预载**：下一首在当前曲目播放期间就备好（FLAC 在后台线程解码，`AudioClip.Create` 与分帧 `SetData` 回主线程按 4ms/帧预算推进），到点只做 clip 接管，不会切歌时卡一下。FLAC 用自带的纯 C# 解码器（Unity 原生 `AudioType` 没有 FLAC）：16/24-bit、44.1–192kHz、mono / stereo / 多声道，边解码边算 STREAMINFO 里的 PCM MD5 自校验，实测 202/202 个文件全部通过。歌词来源按优先级：同名 `.zh.lrc`/`.en.lrc` / `stem.json` → 通用 `.lrc` → **音频内嵌标签**（ID3v2.2/2.3/2.4 的 USLT、FLAC 的 LYRICS / UNSYNCEDLYRICS）——实测 849 首里 843 首靠内嵌标签出词，带时间轴的 587 首有 585 首能逐句。**「让角色说歌词」默认开**：每句只在当前行号变化时送进游戏自己的 `Body.talker.Talk(...)`，暂停 / 停止时 `Talker.Skip()` 收声；关掉后只画 HUD 字幕，不驱动说话音效与嘴型。角色昏迷 / 脑损伤 / 过场时通道不可用，降级为自绘字幕条并写明原因。「循环」是**单曲循环**，切歌只在播放位置到结尾时发生（失焦不跳歌）；`debug_timing` 开关（默认关）可输出一次切歌的耗时构成。LRC 支持一行多时间标签、`[offset:±ms]`、增强型逐字标签（剥样式保留整行），双语缺失时回退并标记。native 格式走 `DownloadHandlerAudioClip.streamAudio` 流式解码（边下边解，实测切歌 568ms → 26–46ms）；预载命中时切歌 0–2ms。FLAC 有内存闸门（默认开、300MB，可调 100–1000，0 = 不限），超过就跳过该文件并提示「文件过大」。**随机播放** `shuffle`（模块设置与 MusicWindow 按钮都有；Fisher-Yates 每轮打乱、不立刻重复）；**游戏 BGM 独立音量** `game_bgm_volume` 0–100%（每帧缩放 `MusicManager` 的 `origVolume/droneVolume`，暂停 / 停止 / 禁用即还原）；**进度条**显示「当前 / 总时长」，可点击拖动 seek（native 流式在起播 2 帧内校验，不可 seek 就禁用并提示 `music_seek_unavailable`；FLAC 从目标帧重解尾段；歌词随 seek 同步）。**快捷键** `window_key`（语言键 `music_window_key`）打开/关闭音乐窗口；改键中 / 文本编辑态 / 首启弹窗捕获时不触发；与模块开关键同键时跳过并记一次日志；开窗同一帧吞掉 Space/Esc，避免开窗即播放或立刻关窗。另：单曲播放失败会自动跳下一首（上限 10 次），跳转状态由 `ResetSeekState` 收口。1.4.0：音量滑条改为 **0–100 百分数（默认 80%）**，与「游戏 BGM 音量」（也是 %）统一；旧的小数配置经 ConfigMigrations schema 2→3 与 SoundPlayer 的 `IConfigMigration` 自动 ×100 迁移。 |
| 矿透 | `Xray` | 按方块 id 列表（默认 `34,35`）在半径内高亮方块并画屏幕边缘箭头（箭头与「查找」共用 `HudArrow`）。数据源是游戏自己的 `WorldGeneration::GetBlock` + `BlockInfo`，0.5s 刷新，换图自动失效重扫；目标选择走统一的 `PickerWindow` 面板（与刷物品/刷生物同一个：滚动条可拖、点轨道空白翻页，「数量」在耐久上方，窗口可拖拽/拉尺寸/记位置） |

## 宏（1）

| 显示名 | 类 | 说明 |
| --- | --- | --- |
| 宏 | `CustomRules` | 默认**开**：不写代码的宏——触发条件 15 种 + 动作 10 种，外加冷却、剂量、部位参数；规则存在 `BepInEx/config/Live/custom.json`，编辑器叫「宏编辑器」（`CustomRulesWindow`），带「立即测试」且改完即时生效。英文显示名 Macro；内部标识仍是 `Custom` / `CustomRules` / `custom.json`，所以旧配置与会话记录原样可用。动作「启动/禁用模块」的下拉显示模块的本地化 `DisplayName`（与主界面模块行一致），按显示名 `CurrentCultureIgnoreCase` 升序、同名用内部 `Name` 兜底；保存的值仍是内部 `Name`，旧规则照常兼容。**删除可撤销**：删掉的规则先标为「已删除（尚未写入文件，可撤销）」，点「撤销删除」即恢复（`customrules_undo_remove` / `customrules_removed_pending` / `customrules_undo_done`）；`custom.json` 改为原子写、延迟加载、失败 5 秒重试；模块下拉标签做缓存；窗口只在位置变化 > 0.5px 时才写盘。 |

## 界面设置与全局交互（1.4.0）

| 项 | 说明 |
| --- | --- |
| 模块调试 | 界面设置新增「模块调试」按钮，打开 `ModuleDebugWindow`（按模块显示名列调试项，可拖、可滚动、可关）。调试项由 `Setting.IsDebug` + 静态 `IncludeDebug` 标记（`ModuleManager.Register` 自动认键 `debug_timing`(SoundPlayer) / `diag`(Ninja)），普通模块设置弹层里自动隐藏。 |
| 中文输入 | 中文输入已通过 IMGUI 原生文本框接入（`ImeTextInput.cs`：`GUI.SetNextControlName` / `GUI.TextField` / `GUI.FocusControl`），覆盖设置弹层的文本与数值输入、选择器搜索与耐久输入、宏编辑器的文本参数、存档修改器的文本框；寻路命令行（`PathNav`）仍是旧通道。早期并排对比 8 个方案的「输入法测试」调试窗已移除（`ImeTestWindow.cs` 与对应按钮、`ime_*` 键均已删除）。 |
| 版号与彩虹 | 界面设置右下角小字 `v{Version}`（现 `v1.4.1`）；1.5 秒内连点 5 次切换彩虹界面——彩虹只改显示叠加层，不改写用户 Accent（`Theme.UserAccent`），关闭或语言重建即恢复。**彩虹已开启时再点一次版号即静默关闭**（不弹提示、计数清零）；未开启时第 1–4 次各弹一条逐次提示，第 5 次开彩虹并弹第 5 条（节日日期弹节日问候）。 |
| 节日彩蛋 | 按 `DateTime.Now` 月日自动切换，不写配置：12/24–26 圣诞（红绿 + 雪花 + 飘雪）、12/31–1/1 新年（金 + 烟花 + 彩带）、10/31 万圣节（橙紫 + 火星）。彩虹优先于节日配色，装饰照常显示；`Freecam.linkColor` 默认取 `Theme.UserAccent`，节日色不会写进默认值。 |
| 首启弹窗 | 配置 `[LiveGUI] FirstRunNotice` 默认 `false`；缺失或为 false 时首帧自动打开界面并显示「温馨提示」模态（四行：完全开源免费声明 / 作者 Daoguan-king / Nexus 模组地址 / GitHub 地址），点「我知道了」写 `true` 并 `Config.Save()`。模态期间其它窗口照常绘制但不接收输入。 |
| 通知（toast） | 右下角通知自动换行：中文逐字断行、英文优先在空格/标点处断词，每条高度按实际行数动态计算，最多 6 行、超出以「…」收尾；宽度上限 320px（屏幕更窄时钳到屏宽 − 2×边距）。 |
| 滑条与拖动 | 只把 `MouseDown` 当「开始拖」，之后每个 OnGUI 趟用 `Input.GetMouseButton(0)` / `Input.mousePosition` 轮询续拖——本游戏的 `MouseDrag` / `MouseUp` 事件投递不可靠（旧实现按下跳一下就不再跟手）。覆盖设置弹层全部滑条与颜色 R/G/B 三通道、标题栏拖动、选择器数量/耐久滑条与滚动条、窗口拖动/缩放、MusicWindow 音量/seek/拖动、LifeEditorWindow 滑条/拖动、ModuleDebugWindow 与 TerraformWindow 标题栏及画笔滑条。滚动条统一用 `Theme.ScrollBarWidth = max(4, OutlineWidth×5)`（Scale 1 → 5px），轨道/滑块绘制与几何都走它；命中的抓取带更宽容：`max(ScrollBarWidth, 8×Scale)`（1x 时 8px）；点轨道空白翻一页、可拖（同样 `Input` 轮询）；覆盖 Window / MusicWindow / LifeEditorWindow / ModuleDebugWindow / TerraformWindow / PickerWindow。 |

## 1.4.0 审计修复要点（第二版审计，不随包发布的 SHIT-MOUNTAIN-AUDIT-2.md）

| 方面 | 要点 |
| --- | --- |
| 数据安全 | `SaveFile` 写入改为 tmp + `File.Replace` 原子替换并回读校验，`RestoreBackup` 同样；回滚失败记日志；`InMainMenu` 增加读档过渡判据；槽缓存按 path + mtime + size。`FragileCreatures` 还原加存活门禁 / ID 复用校验 / OnDisable 顺序。`CustomRules` 的 `custom.json` 原子写、延迟加载、5 秒重试；宏窗口软删除可撤销、模块标签缓存、仅位置变化 > 0.5px 落盘。 |
| 核心 | `Plugin.Awake` 的 `GetTypes` 捕获 `ReflectionTypeLoadException` 并逐条输出 LoaderExceptions；模块故障态 `Faulted` 与用户意图分离（`Running = Enabled && !Faulted`，Fail 不再写 enabled=0，OnDisable 异常记日志，Immortal/Blink 自关走 Manager，模块行与调试面板计数显示 Running）；`ConfigStore.WithBatchSave` 批量只写一次；`ModuleLog` 去重表加计数 + ResetAll（语言重建 / 场景卸载 / 世界重载时）；`HudLayer.ReleaseAllInput` / `PruneDead` / `SyncEditMode`；`EnumSetting` 存「文本 + 序号」兼容旧序号与切语言；`SettingAliases` 空迁移表 + `ConfigMigrations` 读磁盘 schema 判定；`ReloadForLanguage` try/finally 保底重建；`GameInputBlocker` 松手不再把 GUI 期间拖拽回放到世界（只清引用）。另：一次性模块（Blink / Immortal / Baritone）自关走 Manager —— `ModuleBase.SetEnabled(true)` 先置 `Enabled = true` 再调 `OnEnable`，OnEnable 抛异常时回滚；`Plugin` 启动顺序改为 `PatchAll` 全部挂完之后才 `_store.LoadAll()`（修 Baritone 启动时健康检查误判拒绝启用）；schema 3 迁移只在 `fromSchema < 2` 时才跑 Ninja 1→2 的硬编码兜底。 |
| 反射 / 静默失效 | `HazardScan` 异常不缓存并穿透到 `TrapRules` 的 LegacyHazard 兜底；`AntiEffects` 先解析 darkening 成功才压暗（fail-open）；`GunCycle` 暴露 `TryGetGasTime`/`SetGasTime`、失败 60s 重试，`NoJam` 删第二份反射；失败闩家族（ItemDatabase / SpawnCatalog / LanguageSwitch / LocaleAliases / CustomRules / NightVision / BandageMaster / CargoWalk / NoSlippery）改带时间戳重试；Ninja / PathBox / PathCommands / EntityNames / Esp 反射缺失有日志；Ninja OnEnable 补补丁健康行；`PathHealth` 用 `Harmony.GetPatchInfo` 校验寻路补丁，Baritone 健康检查失败拒绝启用；`BoneMaster` limb==null 放行；Ninja 炮塔状态还原改 HarmonyFinalizer。 |
| 性能 | `PathRenderer` 仅 Repaint + 预览折线每 2 格取点 + 虚线节上限 32；7 个渲染模块 OnGUI 加 Repaint 门控（Esp / Trajectories / Freecam / LockHighlight / ExplosiveTimer / Radar / StatusHud，Freecam 另加输入阻断感知）；`SnapshotScheduler` 每拍一次 `BuildingEntity` 扫描并传两层、ExplosiveTimer 开关早退、6 个 `RegenerateWorld` Postfix 合并为 1；A* 时间片检查间隔 64→8；`DangerById` 按 id 缓存；Terraform 撤销重做进每帧预算、UI 命中/投影每帧缓存一次；FLAC 解码 scratch 复用 + 64 位 `ReadBits` + 上传块缓冲复用；`Draw.Measure` 复用 GUIContent、FitCache 结构体键、GuiStyles 整数键；`ModuleTooltips` 折行缓存；Search 命中上限 300 并显示「已显示最近 300 / 共 N」；Radar「显示自己」染色修好；NightVision 优先级仲裁与 AntiEffects 同步。 |
| 行为 / 正确性 | Timer 冻结 + 跳层（生成期写回基准 + unscaled 看门狗）；`WorldGenState`/`SkipLayer` 改 unscaledTime；玩家携带判据统一 `PlayerCarry`；跨隙跳无走速样本不再放行、WalkSpeed EMA 跨世界重置；`PathService` 失败清 Result + LastError、`RegenerateWorld` 失效走 Invalidate、Climbable 失效戳；`InfiniteAmmo` 不再把背包空弹匣无条件回满、关闭清幽灵弹量；`GravityArbiter`（Flight > Jesus > AntiGravity）；Mood / Radiation / Temperature / Wet 加 alive 门禁；`Immortal` 失败退避 1/2/3s；`Fov` 相机丢失基线不再累积、叠加层可重新捕获；Eye / Fov 的 VisionMask 统一解析；Freecam 输入阻断感知；`SoundPlayer` 单曲失败自动跳下一首（上限 10）；跳转状态 `ResetSeekState` 收口。 |

## 已知限制与待实机验证

下面每一条都是实现时就知道的边界，不是猜测：

| 项 | 限制 |
| --- | --- |
| 自动发电机 | **不可行，未实现**。程序集里没有电网/发电机/燃料系统（`types Generator\|Crank\|Power\|Fuel\|Reactor` 只命中 `HandCrankMinigame`；`str "fuel"` 只命中 `"spentfuel"`）；`BatteryRecharger::Update` 本就每帧自充。 |
| 耶稣（水上行走） | 近似实现：向上扫 `FluidManager.main.fluid` 找液面后抬高，不是游戏的浮力系统。 |
| 定点传送 | 无落点安全检测，可能传进墙里；传送后自动关闭自身，避免连续触发。 |
| 灵魂出窍 | 用 `PlayerCamera.isFreecam` + 写 `ConsoleScript.freecamPos`；关闭时把相机还给角色，若期间角色死亡需要重开一次。出窍期间本体会被无条件冻结（原本的「冻结角色」开关已移除）。 |
| 视野 | 正交相机靠换算 `orthographicSize`：**它同时是地图边界钳制依据**，拉大后能平移到的地图边缘反而收窄、也可能看到地图外。若主相机挂着 `PixelPerfectCamera`（会在自己 LateUpdate 重写 size），模块按类型名反射禁用它。 |
| 刷好感 | 只写 `TraderScript::reputation`，界面读数还要减去 `(100 - consciousness) * 0.5`，所以商人昏迷时显示偏低。注意：`TraderScript::Start` 本就把 reputation 写成 100，**从未见面的商人天生 100%**，那不是模块写的。 |
| 自动吃喝 | 吃靠分类字符串 `category == "food"`（游戏改版即失效）；喝不走分类（水壶 category 是 "custom"），改按 `AmountOf("water") > 0` 找。`Body::Eat` 内部会 `DropItem(2)`（游戏原有行为）。 |
| 血条 | 血量 = `min(brainHealth, 各 Limb 的 skinHealth/muscleHealth)/100`，不是 `bloodVolumePercentage`（后者 IL 是 `0.5 + bloodVolume/200`）。 |
| 雷达 | 数据源是 `Live/Modules/Render/EntityCache.cs` 的分层快照（Items / Bodies / Hostiles / Traps / Containers / Crystals），统一 0.5s 节拍（`EntityCache.RefreshInterval`，`EntityCache.cs:41`）：物品层读游戏自带的 `Item.allItems`，其余层由 `FindObjectsOfType` 只在 `Ensure()` / `EnsureHostiles()` / `EnsureTraps()` 里按该节拍扫一次，绝不每帧扫场景；陷阱层是 `FindObjectsOfType<BuildingEntity>` + 两道行为判据（`EntityCache.cs:230-234`），不再是 8 类类型白名单。携带中的物品仍留在 `Item.allItems` 里（拾取只是 SetParent），已单独过滤。 |
| 超级矿工 | 只放大**玩家自己** `Body::Attack` 的 `structuralDamage`；不补 `WorldGeneration::DamageBlock`，否则炮塔与 AI 的破坏也一起变大。 |
| 跳级 | 直接改 `WorldGeneration.biomeDepth` 再重生成世界，会清空 `Item.allItems`；带两次确认。层号是 1 基（显示 = `biomeDepth + 1`），启动前写 `target - 2`（`WorldGenState.BiomeDepthForTarget`，`RegenerateWorld` 之后还会 +1）；旧版按「目标−1」写入会落高一层，已修。 |
| 自瞄 | 只对玩家开的枪生效，判据两条：`FireInfo.ignoreBody` 为真，且这一枪确实在玩家自己的 `GunScript::Fire` 调用栈里（`AimFireGunPatch` 登记、finalizer 清除，`Aim.cs:645-649`）。旧版「枪口距持枪手 ≤3m」已从判据里删除，只留常量 `LegacyMuzzleRange`（`Aim.cs:156`）在每弹种首次开火时打一条对照取证（`NoteMuzzle`）。候选 = `Hostiles` + `Traps`；「瞄准陷阱」默认开。瞄点取 `Collider2D.bounds.center`（员工的视觉在子物体、可命中盒在根上，旧代码朝头顶 +1.2m 会从头上掠过），视线判定只被 Ground 挡且有两处豁免：命中点距瞄准点 0.35m 内（`LineTolerance`，`Aim.cs:293`，天花板炮塔贴着的安装面），命中物属于目标自己的层级（`Owned`：本体/子物体/父链，`Aim.cs:333-337`，暗影爬行者整只在 Ground 层）。 |
| 雷达/ESP 拖动 | 只在 GUI 可见时可以拖动，避免把左键漏给游戏。 |
| 切换语言 | `Locale.ChangeLanguage` 会 `SceneManager.LoadScene(当前场景)` 整场景重载；重载期间屏幕会黑一下，属游戏自身行为。 |
| 音响 | 游戏本体只认 wav / ogg / mp3，FLAC 靠模块自带的纯 C# 解码器补上（16/24-bit、44.1–192kHz、mono/stereo/多声道）；歌词是「文件优先、内嵌标签兜底」，两者都没有就标「无歌词」。逐字标签只剥离、不做卡拉 OK 高亮；角色昏迷 / 脑损伤 / 过场时对话通道不可用，改画自绘字幕条并写明原因；FLAC 受内存闸门约束（默认 300MB），超限会跳过并提示。 |
| 无视智力与卡死 | 真正会卡死主线程的是**升级循环**，不是配方：`Skills::CheckForLevelUp` 是 `while (expINT >= maxINT) { INT++; UpdateExpBoundaries(); }`，而 `maxINT = GetExperienceForLevel(INT+1)` 在 41 级以上溢出 int（42 级入场经验 5.6e9），Mono 的 float→int 越界得 `int.MinValue` ⇒ 条件恒真、主线程同步死循环（`OnUpdate` 停摆，看门狗也不会打印）。触发入口都是 `Skills::AddExp(2, …)`：跳层 +80、蓝图 +25、纳米机 +200、合成 +10、PDA +35、讲价 +2.5。 |
| 刷物品 | 依赖 `Item::GlobalItems` 的 Key 作 `Resources` 路径；新版 **302 个 Key**（base ItemInfo 245 + 液体 54 + 电池 3）、建库 302 条（含重名与别名），wiki 302/302 命中。分类显示名与顺序取 wiki（内部 key 仍是游戏 category）；生成的物品不在自动拾取白名单里。 |
| 查找 | 生物没有名字字段（`types 'Character|Animal'` TOTAL=0），所以生物用合成标签显示。屏幕外目标改画屏幕边缘三角箭头 + 距离，箭头数量上限可调（默认 8）。 |
| 炸药棒（携带） | 背包里的炸药棒被 `Container::LoadItem` 只改了 transform 位置（停在装入那一刻的容器坐标），按位置筛查永远找不到；「一键引爆」改为在玩家位置复刻 `DynamiteExplode`（range 18 / structuralDamage 2000）并销毁物品。 |
| 炸药棒（引信） | 引信不是字段而是 `Invoke("DynamiteExplode", 5f)` 定时器，只能靠 `data[0]` 跳变推剩余时间；每 0.1s 重扫一次 `CustomItemBehaviour`。 |
| 假死防护 | GUI 连续渲染异常会走 `ClickGuiManager.BreakDown()`：强制 `Visible=false` 并释放输入阻断，避免「画面在动但键鼠全哑」。若真遇到画面全部停摆，那是游戏主线程阻塞，与本模块无关。 |
| 全局变暗与卡死 | 跳层/纸条卡死的根因是「反屏幕特效」的全局变暗项：旧实现每帧 `SetDarkAmount(0)`，而 `GlobalDark::IsDarkening()` 只读 `darkening` 字段（只有 darkProgress 爬到 1 才会被置 false），于是 `RegenerateWorld` 的 `WaitUntil(!IsDarkening())` 永挂、`ScrollableText` 见「变暗中」就不销毁、纸条一直挂着把 `Time.timeScale` 按在 0.16。现改为：世界生成中一律不碰 GlobalDark，其余时刻 `SetDarkAmount(0)` 后把 `darkening` 收敛成 false。 |
| 输入自愈 | `ModuleManager` 现在逐模块 try/catch（异常模块自动关闭并记一条日志），`Plugin.Update` 在 try/finally 两侧都重算输入阻断，`GameInputBlocker` 自身也会在 GUI 隐藏时撤销闩住的 Blocked。 |
| 中文输入 | IMGUI 没有输入法支持，所以 GUI 里的文本框仍打不出中文：先在别处复制（Ctrl+C），在框上按 Ctrl+V 粘贴（支持 Ctrl+A 全选、方向键/Home/End/Delete 移动光标与删除）。凡是能选的地方（刷物品、查找、矿透、自动吃喝、音响）都已改成分类/条目下拉，不必手打中文。 |
| 长文本 | 放不下的行不再被硬裁成省略号：鼠标悬停时文字开始来回滚动（42 逻辑像素/秒，两端各停 0.8s）。 |
| 全知之眼 | 用整圆遮罩覆盖整屏，因此能穿墙看到生物与物品，但**看不到墙后的方块/物质**（那是地形渲染，不是遮罩问题）。不改 `unchippedMode` / `lineOfSight`，关闭后游戏下一帧自己重画受限视野。 |
| 矿透 | 直接读 `WorldGeneration::GetBlock` 与 `BlockInfo`，目标方块靠 id 列表（默认 `34,35`，即铜/铁一类），换图/重生成后 0.5s 内自动失效重扫；只标同层与半径内，跨层方块不显示。 |
| 保持温度 / 保持心情 | 只写玩家的 `Body.temperature` / `Body.happiness`，游戏自身的回复逻辑照常跑（每帧覆盖）；关闭时还原进入前的值，期间若游戏自己改过则以当前值为新基线。 |
| 保持心情的连带 | 接管 `get_totalHappiness` 会影响所有读它的地方（全程序集 25 处）：移速加成、免疫抑郁相关判定（`allowUseItem` / `aboveMedicalCutoff`）、表情与音乐状态都会跟着变；洗脑与惊恐期的折扣也被绕过。 |
| 包扎大师的智能判据 | 判据是「`bandageSlowAmount` 覆盖 `bleedAmount`」，两者都按 1.25/s 衰减/止血，所以是 1:1 当量；但游戏界面把出血分四档（>3.75 / 8 / 20），缠到刚好覆盖时界面档位可能仍显示上一档。 |
| 陷阱判据 | 行为判据靠读组件方法的 IL 找「会写玩家伤害字段 / 触发爆炸 / 调 `TurretScript::Shoot`」的组件；纯物理挤压（`PistonScript` 只调 `Ragdoll`）与 `geyser` 不纳入，否则香蕉草、跳板会被误判。坠落物、仙人掌、辐射桶会算作陷阱（它们确实能伤到玩家）。 |
| 状态栏 HUD | 显示的是玩家 `Body` 的字段快照（0.5s 一次），不是游戏 UI 的派生值；出血速度按 `WoundView` 的同一公式换算成升/分。拖动只在 GUI 可见时生效。 |
| 强制保存 | `SaveGame()` 现在写出一份新的 GUID 名 `*.sv` 槽（不再覆盖单个 `save.sv`）；保存前临时把 `biomeDepth` 减 1 是为了复刻游戏自己的存盘口径（`SaveInfo.biome = biomeDepth + 1`），异常时 `finally` 还原。返回主菜单单独 try/catch：可能「已保存但没退回主菜单」。 |
| 讲价高手 | 好感的随机步长是 `Range(-25, 25)/haggleAmount`，所以「只讲到吃惩罚前」仍有随机损失风险；模块用实测 `ValueMultiplier()` 兜底（倍率没变好就回滚并停手），但无法保证每次都降价。 |
| 永不耳鸣 | 吞的是 `Sound.Play("tinnitus")` 这一个字符串；若耳鸣还由别的 clip 名或常驻 `AudioSource` 表现则漏网（程序集里只有这 3 个播放点，暂判覆盖）。 |
| 注射剂量 HUD | 显示的是「这一支注射器本次注射的消耗」；量纲是 ml（满速小游戏 80 ml/s，单次注射另有两处 50 / 33.334）；多种药剂按栈内比例分摊，所以「合计」等于本次实际消耗，各行相加可能有浮点误差。只在注射界面打开且 `WaterContainerItem::Inject` 被调用时记录。 |
| 脆皮生物 | 只钳 `BuildingEntity.health` 且只往下钳；未激活/远处的实体最迟 0.5s 才被钳，之前那一小段是正常血量。名单里的 id 是 prefab 键（`BuildingEntity.id`），显示名是 `Locale.GetBuilding(id)`。 |
| 寻路 | ① 不自动移动，只画路径（用户明确要求）。② 顶部 / 底部不是世界边界那一行——边界通常是实心岩石，取 maxY-1 会永远无路径；实现改为沿玩家所在列找第一个放得下且有落脚面的格。③ 游戏没有浮力/游泳物理（buoyancy/swim/density 全程序集 0 处），涉水只是按液体格加价。④ 没有梯子（str ladder 零命中），可攀爬物只有藤蔓/绳索（Climbable 组件）。⑤ 未移植 Baritone 的 Parkour/斜跳组合与执行器；对角走默认关。⑥ 物理接触间隙实测 0.12（脚底比格底高 0.12），Fits 必须抬起这个间隙，否则所有落脚点都会被判成放不下。⑦ 挖方块只是标记：算法会把「挖开这 1–3 格」算进路径并画橙色框，但不会替你挖（默认关）。⑧ 搜索失败/部分成功时日志有摘要（nodes / cells / best / dist / 四方向 solid-fits-foot 计数），判据过严或地形无路都靠它区分。⑨ 岩浆与炽热方块是硬闸门：默认禁行，只有「允许穿越岩浆」打开才按倍率放行；跨隙跳可飞越岩浆，落点仍把关；挖开也排除炽热方块。 |
| 跳层 | 90 秒超时只在「世界没在生成」时释放 `doingRegen`；若 `generatingWorld` 仍为真说明游戏侧真卡住，模块只能提示退主菜单，强行放行会让物理拿空世界跑。 |
| 自瞄门禁 | 现在的判据是「这一枪在玩家自己的 `GunScript::Fire` 调用栈里」，不再看枪口到手心的距离；每弹种首次开火会打一条 `[Combat]` 日志（枪口→瞄准枢轴的距离、弹丸数、散布），实机一次即可核对。射线只终止于 Ground 层（`TurretScript::Shoot` IL_0302-0317），Body/Limb/Descriptor 命中只扣血不挡弹。 |
| 暗影爬行者 | 它整只在 Ground 层（6），身体就是自己的遮挡物：视线检查会跳过属于目标自身层级的命中，并保留 0.35m 安装面豁免。同一判定对其它「Ground 层生物」通用。 |
| 水晶透视 | 效果名取 `CrystalBehaviour.effects`（私有 `List<CrystalEffect>`）+ 游戏自己的 `Locale.GetBuilding(类型名)`；反射读不到时只显示「水晶」，不会隐藏整类。水晶密度与距离沿用 ESP 的「范围」滑块。 |
| 陷阱看得见 / 瞄得到 | ESP 与自瞄读同一次取样、ESP 侧没有额外过滤；两边「一个有、一个没有」通常是**范围设置不同**（ESP 的「范围」与自瞄的「范围」是两个滑条，实测 ESP 30m / 自瞄 40m 就会出现 30–40m 段只有自瞄能锁）。另外 `EntityCache` 的物品层会因 `Item.Stats` 抛 `KeyNotFoundException` 而整轮中断，旧实现会连坐陷阱/容器/水晶层，现已逐层各自兜异常；陷阱层新增一次性日志 `[Render] 陷阱层 N 条: <id 名单>`，可直接对照。 |
| 商人 / 掉落物名字 | 商人名走游戏自己的 `PlayerCamera::TraderIndexToLocaleName`（character 0/1/2 → experiment/milky/dune）+ `Locale.GetOther`，不再拼 prefab 名；玩家自己已从实体列表剔除。掉落物名四档：`label` → `ItemInfo.fullName` → `Locale.GetItem(id)` → prefab 名——电池（smallbattery/mediumbattery/largebattery）与 reinforcedrope 不在 `GlobalItems` 里，`Item::get_Stats` 会抛异常，旧代码因此掉到英文 prefab 名。 |
| 陷阱判据副作用 | 抓缠草/抓握蘑菇因调 `Body::Ragdoll` 进入陷阱层；落盖菇会显示本体与菌盖两个框（标签已区分）；间歇泉靠「写液体网格」这一条判据进入（它没有任何伤害字段）。打不动的装置（如吸血巢 `indestructible`）已从自瞄候选剔除。 |
| 球舱 | `techball` 没有 `Container` 组件、也不在陷阱层（`TechballScript` 被当交互物排除），现在单独并入容器层；它的位置取 `transform.position`，不受 Rigidbody 乱飞影响。 |
| 大扫除 | 只处理 `Item::allItems` 里的地面物品；玩家携带/容器内的一律跳过；目标是 id 精确匹配（选择器写入的是物品 id）。 |
| 抗辐射 / 小狗抖水 | 分别只写 `Body.radiationSickness`（写入 = gy / 0.3）与 `Body.wetness`（写 0）；两者都是每帧覆盖，关闭时还原进入前的值（期间游戏自己改过则以当前值为新基线）。 |
| 颜色选择器 | 一次只允许一个展开（点别处/点另一个色块都会收起），这是为「界面太乱」做的取舍；`Draw.Fit` 的截断缓存仍在（键含宽度，余量变化不会命中旧条目），属已知潜在坑。 |
| 跨语言匹配 | `LocaleAliases` 手写扫描 `Lang/*.json` 的 main 段（不引 Newtonsoft），只收深度 1 的键值；生物/陷阱的英文名是文件内硬编码对照表，与 `EntityCache` 的合成标签必须同步维护。 |

## 尚未实现的功能（用户清单剩余项）

- 杂项已全部落地（切换语言 / 刷物品 / 无视智力 / 查找 / 音响 / 矿透），侦察记录见 `Live/docs/MISC.md`，矿透的坐标/id 取证写在 `Live/Modules/Misc/Xray.cs` 头部注释。
- 视觉新增「全知之眼」（解除未植芯片的视野遮罩），实现说明见 `Live/Modules/Render/Eye.cs` 头部注释。
- 寻路：用户已明确「暂时不做」。
