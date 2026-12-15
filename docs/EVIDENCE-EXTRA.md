# EVIDENCE-EXTRA — 程序集级证据补齐（玩家/移动/视觉/世界/战斗/杂项 24 项 + 雷达专项）

> **文档状态：实现前的取证记录（历史快照）。** 本文的判定与"枚举入口"说法反映的是开工前的代码状态，不是 as-built 说明；
> 后续实现已改动多处（例如实体不再逐个 `FindObjectsOfType`，而是走 `Live/Modules/Render/EntityCache.cs` 的分层快照）。
> 需要"当前代码到底怎么做"时，以 `Live/docs/MODULES.md` 与源码为准；本文只用于追溯"为什么当初这么写"。


目标程序集：`D:\SteamLibrary\steamapps\common\Casualties Unknown\CasualtiesUnknown_Data\Managed\Assembly-CSharp.dll`（Unity 2022.3.62 Mono / net48）。
取证工具：`Tools/AsmScan`（`dotnet build -c Release`，CLI `dotnet bin/Release/net8.0/AsmScan.dll`）。
每条证据前缀 `[cmd]` 即复现命令（`il` 取 IL 全文、`fld` 区分 read/WRITE、`calls` 取调用方、`members` 取成员表、`find` 取全局命中、`str` 取字符串字面量）。

统计：**可行 22 / 需验证 2 / 不可行 0**（共 24）；雷达 5 类实体全部有枚举入口，性能需运行时验证。

---

## 一、玩家类（1–5）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 1 自动吃东西 | 可行 | `Body::Eat(Single hungerAmount, Single weightGain, Int32 foodType)`（public，另有 2 参重载转调 foodType=1）；`Body::hunger`(public Single)；`ItemInfo::useAction`(`ItemInfo/Use`) / `ItemInfo::useLimbAction`(`ItemInfo/UseLimb`) | [il "Body::Eat"] `call Body::DropItem(2)` → `stfld Body::eatTime` 0.5 → `ldfld Body::hunger` + hungerAmount → 与 `ldc.r4 125` 取 min；`hunger > 90` 时 10% 打嗝分支；`charType==1 && foodType==1` 时 `hungerAmount *= 0.5`；`charType==2 && foodType==2` → `Vomiter::Vomit()` 后 `ret`。食物数值不在 Item 上：42 个食物条目由 `Item/<>c::<SetupItems>b__43_79` … `b__43_219` 的 Use 委托写死（`[calls "Body::Eat"]` 命中的 b__43_* 共 42 个），全程序集 63 处调用 `Body::Eat`（含 `Body::Eat` 自身重载、`NonDescriptCan::Eat`、Liquids 委托） | 触发条件用 `Body::hunger`（`[fld "Body::hunger"]`：WRITE 于 Eat/Heal/HandleBody/HandleBodyTemperature/TryLastStand/Start/.ctor 与物品 lambda；下降在 `Body::HandleBody`/`HandlePeriodicChecks`）。`Item` **无 food 字段** → 喂食统一走 `Body::UseItem(Item)`（`public Void`，内部调用 `ItemInfo::useAction`）或 `Body::UseItemInHand()`（`public Void`）；`[fld "ItemInfo::useAction"]` 显示该委托只在 `Item::SetupItems` 赋值、只在 `Body::UseItem`/`Body::UseItemInHand` 读取（TOTAL=3）。哪些物品算食物：`[calls "Body::Eat"]` 命中 42 个 `Item/<>c::<SetupItems>b__43_*`（每个食物一个条目），需与 `Item::fullName` 白名单逐条比对（未逐条比对）；需运行时验证：直接 `Invoke(useAction)` 是否绕过动画/掉落（Eat 内部已 `DropItem(2)`） |
| 2 刷好感 | 可行 | `TraderScript::reputation`（public Single）；`TraderScript::actualReputation`（属性）；`TraderScript::minHugReputation` | [fld "TraderScript::reputation"] 9 个 WRITE：`AskToMove`/`MeetPlayer`/`TryHaggle`/`OnWillRenderObject`/`LightBroken`/`TryHug`/`Threaten`/`Start`/`TryPurchase`；[il "TraderScript::get_actualReputation"] `actualReputation = reputation - (100 - body.consciousness) * 0.5`；READ 于 `PlayerCamera::HandleTradeMenu`/`UpdateTradeTexts`/`ValueMultiplier`/`PromptResponse` | 界面读数走 `actualReputation`：商人昏迷/受伤时只写 `reputation` 读数仍会被扣（= reputation − (100−consciousness)×0.5），要显示满值需同时把 trader 的 `consciousness` 顶到 100；`TryHug` 受 `minHugReputation` 限制 |
| 3 有洁癖（清理污垢） | 可行 | `Body::dirtyness`（public Single，在 Body 上，**不在 Limb**）；`Body::dirtReduceTime`（public Single） | [fld "Body::dirtyness"] WRITE：`Body::Attack`、`Body::HandleBody`、`Body::Heal`、`Body::TryLastStand`、`Limb::ImpactDamage`、`LiquidAffect::FixedUpdate`、`LifepodShower::Update`、`PusSackScript::OnWillRenderObject`、`WorldGeneration::Update`、Liquids lambda；READ：`MoodleManager::AddAllMoodles`、`PlayerCamera::HandleScreenShaders`、`TraderScript::MeetPlayer`/`TryHug`、`WoundView` | public 字段可直接写（无需 setter）；**无 `Body::Clean()`**（`find "Clean"` 无命中），淋浴逻辑即 `LifepodShower::Update`；每帧被 `Body::HandleBody`/`Attack` 重写 → 必须 postfix `Body::HandleBody` 清零，否则同帧被写回 |
| 4 无昏迷 / 防昏迷 | 可行 | `Body::consciousness`（public Single）；`Body::conscious`（属性）；`Body::Ragdoll()`；`Body::TheCoroutineThatMakesYouShitYourselfWhenUnconscious()` | [fld "Body::consciousness"] 约 35 个 WRITE 点（BearTrap、Body::HandleBody/Heal/Disfigure/.ctor、NapCoroutine/AltNapCoroutine、CoilScript::Shock、CrystalElectric::Shock、CrystalTeleport::Touched、DamagingCrate、3 个物品 lambda、Liquids 兴奋剂、Limb::ImpactDamage、LiquidAffect、MindwipeScript、Observer、PlayerCamera::<SelfDestructSequence>、SoundCannon、SpikeStabber、TraderScript::DoRest、TurretScript::Shoot、course 脚本、Vomiter、WorldGeneration::CreateExplosion）；静态速率 `consciousnessRiseRate`/`consciousnessFallRate` 只在 `Body::.cctor` 写、`Body::HandleBody` 读 | 写入点太多不能逐个 patch → 正确做法是 postfix `Body::HandleBody`（每 FixedUpdate）写 100，并拦截 `Body::Ragdoll()`；协程已启动无法从外部停止，只能靠 `Body::Stand(true)` 抵消（见第 5 项） |
| 5 不倒地（反布娃娃） | 可行 | `Body::standing`（public Boolean）；`Body::Stand(Boolean force)`；`Body::Ragdoll()` | [fld "Body::standing"] WRITE 只有 `Body::Ragdoll`（写 false + rb.velocity）与 `Body::Stand`（写 true + bodyLerpFromRagdoll + MovePosition + transform.position + velocity）；`Body::FixedUpdate` 开头的分支读 `standing`；`Body::timeRagdolled`（WRITE `Body::HandlePhysics`）、`Body::bodyLerpFromRagdoll`（WRITE `Body::Stand`/`HandleVisuals`）；无 ragdoll 枚举字段 | 无独立状态位：倒地由 `standing=false` + velocity 驱动；只写 `standing=true` 而不清 `rb.velocity` 会被 `HandlePhysics` 重新摔；`Body::TryLastStand`/`lastStandTime`/`triedRollingLastStand`/`succesfullyRolledLastStand` 会在倒地后自动接管，需一并跳过 |

## 二、移动类（6–12）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 6 攀爬速度 | 可行 | `Body::climbVelocity`（public Single）；`Body::climbableProgress`（public Single）；`Body::HandleClimbing()`（private）；`Climbable::downwardsVelocity`/`totalLength`/`allClimbables` | [il "Body::HandleClimbing"] 脱离判定 `dist > 0.75` → 重抓（`climbableProgress = pathDistance`，`climbVelocity = Lerp(v,0,0.5)`）；核心 `climbVelocity = Lerp(climbVelocity, moveDir.y * 12 * legSpeedMult - currentClimbable.downwardsVelocity, fixedDeltaTime * 2)`，`climbVelocity <= -12` 时系数改用 `*7`；无抓握时 `climbVelocity += fixedDeltaTime * Physics2D.gravity.y * 0.7`；`climbableProgress += climbVelocity * fixedDeltaTime` 后 clamp 到 `totalLength` | **无 climbSpeed 倍率字段**：可行路径 = postfix `Body::HandleClimbing` 把 `climbVelocity *= mult`（或用 prefix 改 `legSpeedMult`）；需运行时验证倍率上限（>2 时易越过 Climbable 节点触发 TopOut/抖动） |
| 7 反重力 | 可行 | `Body::rb`（Rigidbody2D）的 `gravityScale` 属性；`Body::FixedUpdate()` | [fld "gravityScale"] **TOTAL=0**（程序集内无同名字段，只有 `Rigidbody2D::set_gravityScale` 调用）；[il "Body::FixedUpdate"] 每帧 `ldsfld`/`ldfld` 判定后 `callvirt Rigidbody2D::set_gravityScale`（1 或 2.5）；其它写点：`ConsoleScript::<RegisterAllCommands>b__51_5`、`CrystalEnemy::Awake`、`FreshItemDrop::Awake/FixedUpdate/OnDestroy`、`LaserDroneScript::Start`、`SpiderHandler::Update`、`StalactiteDropper::Drop` | 必须**每帧覆盖**：prefix/postfix `Body::FixedUpdate` 写 0，否则同帧被游戏写回 1/2.5；`Body::HandleGroundedState` 的落地判定可能仍成立（重力为 0 时 grounded 由碰撞决定），需运行时验证贴地/跳跃行为 |
| 8 不脚滑（冰面） | 可行 | `Body::slippery`（private Boolean）；`BlockInfo::slippery`（public Boolean）；`Body::get_actualMoveForce` | [fld "Body::slippery"] WRITE 只出现在 `Body::HandleGroundedState`；READ 在 `Body::get_actualMoveForce` 与 `Body::FixedUpdate`；`BlockInfo::slippery` 由 `WorldGeneration::GetBlockInfo` 写入、`Body::HandleGroundedState` 读出。`get_actualMoveForce` 已含打滑项：`moveForce * legSpeedMult * (forceWalk?0.5:1) * (movingAllowed?1:0) * (slippery?0.2:1) * Clamp01(totalHappiness*0.01+1.2) * Clamp01(1-liquidSlipTime)` | private 字段 → AccessTools/traverse 或 postfix `Body::HandleGroundedState` 写 false；另有一条**独立**打滑源 `Body::liquidSlipTime`（液体）也进同一公式，只清 `slippery` 在液体上仍滑 |
| 9 耶稣（水面/熔岩漂浮） | 需验证 | 无入口：程序集内无 buoyancy/swim 方法；只有 `FluidManager`（液体数据）+ `LiquidAffect::FixedUpdate`（液体效果） | [find "buoyancy|swim"] TOTAL=0；`FluidManager`: `LiquidColor`/`LiquidName`/`HasLiquid`/`GetLiquid`/`SetLiquid`/`DrinkLiquid(Vector2Int, Body)`/`WorldFluidToLiquidID`/`RenderFluids`；`LiquidAffect::FixedUpdate` 写 `Body::dirtyness`/`consciousness`/velocity，并维护 `Body::liquidSlipTime`/`liquidRagdollBar`/`liquidDrinkTime`/`lastLiquidColor`；`Liquids` 静态类给出液体种类与 Step 委托 | 水**不是浮力物理**（只有液体格子 + 效果），漂浮必须自实现：每帧 `FluidManager::GetLiquid(WorldGeneration::WorldToBlockPos(rb.position))` 判定 → `rb.velocity.y = 0` / `gravityScale = 0`。验证方法：运行时打印该 GetLiquid 返回值与 `WorldGeneration::GetBlock` |
| 10 背包行走 | 需验证 | `Body::hasCargo`（public Boolean）；`Body::cargo`（GameObject）；`Body::get_actualJumpSpeed`；`Body::overEncumberance` | [fld "Body::hasCargo"] WRITE 只有 `EmbedCargo`/`RemoveCargo`；READ：`get_actualJumpSpeed`、`Jump`、`HandlePeriodicChecks`、`PauseHandler`、`MoodleManager`、`PlayerCamera::HandleScreenShaders`、`Talker::Talk`、`WoundView`、`CargoDrillPod`、`EndLabScript`。移动力 `get_actualMoveForce` 公式**无 cargo 项**；负重只进 `Body::Attack` 的 `attackCooldown`（[il "Body::Attack"] IL_034x–037f：`AttackInfo::cooldown / (consciousness*0.01) * (1+overEncumberance) / (1+stimulantMultiplier*0.66)`） | 静态分析未见 cargo 对行走速度的影响点 → "背包行走=背货不减速"需要先验证行走是否真的变慢：运行时对比 `get_actualMoveForce` 在有/无 cargo 时的返回值，若确实无差异则该项无实现必要（判定改为"无需实现"） |
| 11 无摔落伤害 | 可行 | `Limb::OnCollisionEnter2D(Collision2D col)` → `Limb::ImpactDamage(Single force, Vector2 dir)` | [il "Limb::OnCollisionEnter2D"] `force = Mathf.Abs(col.relativeVelocity.magnitude * Vector3.Dot(col.relativeVelocity.normalized, col.GetContact(0).normal))`，然后 `call Limb::ImpactDamage(force, body.lastTimeStepVelocity.normalized)`；[calls "Limb::ImpactDamage"] 唯一 caller 就是 `Limb::OnCollisionEnter2D`；**无 FallDamage 方法**（`find "FallDamage"` 只命中 `SpiderHandler::doFallDamage` 布尔） | prefix `Limb::OnCollisionEnter2D` 返回 false 可屏蔽全部碰撞伤害（含落石/坠物），符合 NoFall 语义；若要只屏蔽摔落，需在 `ImpactDamage` 前缀按 `force` 阈值过滤（阈值需运行时采集：站立落地 vs 高空落地 vs 石头砸中） |
| 12 定点传送 | 可行 | `Body::transform.position` + `PlayerCamera::transform.position`（复刻 console `tp`） | [il "ConsoleScript::<RegisterAllCommands>b__51_6"] `Vector2 pos = Camera.main.ScreenToWorldPoint(Input.mousePosition)`；若带参数则 `ConsoleScript::ParsePosition(args[1])`；然后 `PlayerCamera.main.body.transform.position = pos` **且** `PlayerCamera.main.transform.position = pos`。程序集内**无 Teleport 方法**（`find "Teleport"` 仅命中 `CrystalTeleport`）；游戏自身的落点吸附是 `Body::PlaceBody()`（TUTORIALSPAWN/ENDLABSPAWN） | `set_position` 不清 `rb.velocity`/`Body::lastTimeStepVelocity` → 传送后会被惯性拉回或穿墙；需运行时验证：传送后是否要 `rb.velocity = zero` + 一次 `Body::PlaceBody()` 式落地检查；鼠标坐标是 `Camera.main`（非 `PlayerCamera` 自身相机） |

## 三、视觉类（13–15）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 13 血条 | 可行 | `Body::limbs`（`Limb[]`）+ `Limb::skinHealth`/`muscleHealth`；`Body::brainHealth`；`Body::bloodVolume` | [members "^Limb$"] `skinHealth`/`muscleHealth`/`furBloodAmount`/`starvationHealthLossMult` 均为 public Single；[members "^Body$"] `limbs`、`brainHealth`、`clawHealth`、`bloodVolume`/`bloodOxygen`；[find "HealthBar|BarScript"] **TOTAL=0**（无世界空间血条类型）；现有血量 UI 全在 Canvas：`WoundView`（`brainHealthText`/`foodFill`/`hungerText`）+ `PlayerCamera::HandleHealthPanelButtonSprite` | 血量是**逐 Limb** 的，没有单一 HP 聚合字段 → 血条需自行求和/取最低；世界空间条无现成组件可复用，要用 IMGUI 或自建 Canvas/LineRenderer；`Body::limbs` 是数组，未受伤 Limb 的 skinHealth 也不为 100（需运行时取初值做归一化） |
| 14 夜视 / Gamma | 可行 | `ConsoleScript::fullBright`（Boolean）；`WorldGeneration::ambientLight`（Light2D）；`WorldGeneration::UpdateAmbientLight()`（private） | [il "WorldGeneration::UpdateAmbientLight"] `local=0`；run setting `"ambientlight"`：1→0.12、2→0.4；`if (ConsoleScript.instance.fullBright || body.bothEyesGone) local = 0.7`；`ambientLight.set_intensity(local)`。[fld "WWMRLight::light"] 只在 `WWMRLight::Awake` 写，READ 于 `Start`/`Update`/`FinishWorldGeneration`；另有 `GlobalDark`（`SetDarkAmount`/`SetStayDark`/`SetSpeedMultiplier`/`forceDisable`）负责变暗 | 直接写 `ambientLight.intensity` 会被 `UpdateAmbientLight` 每帧覆盖 → postfix `UpdateAmbientLight` 覆写 intensity；`fullBright` 上限只有 0.7，要更亮必须自己写 intensity；`WWMRLight::light` 是玩家手电（Light2D），不是环境亮度，改它≠夜视 |
| 15 雷达 | 可行 | `Item::allItems`（物品）+ `FindObjectsOfType<Body>`（生物/玩家）+ 7 个陷阱 MonoBehaviour + `Container` | 见「雷达专项」 | 见「雷达专项」 |

## 四、世界类（16–19）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 16 超级矿工（挖掘速度） | 可行 | `WorldGeneration::DamageBlock(Vector2Int, Single dmg, Boolean hitSound, Boolean bonusMetal, Boolean ignoreLoot)` / `DamageBlock(Vector2, Single, Boolean, Boolean)`；状态 `WorldGeneration::blockDamages`(`List<BlockDamage>`)、`GetBlockInfo(UInt16)` | [calls "WorldGeneration::DamageBlock"] 8 个 caller：`Body::Attack`、`Body::HandleGroundedState`、`Limb::ImpactDamage`、`TurretScript::Shoot`、`FanTrap::OnWillRenderObject`、`LaserDroneScript::FireShot`、`SpiderHandler::CheckForBlockDamage`、`WorldGeneration::DamageBlock`（递归）；[il "Body::Attack"] 挖方块分支 `callvirt WorldGeneration::DamageBlock(Vector2 hitPoint, Single structuralDamage*?, Boolean 1, Boolean AttackInfo::metalMoreDamage)` 并 `CreateDamageNumber`；`BlockInfo` 含 `health`/`name`/`hitsound`/`stepsound`/`metallic`/`toxicity`/`slippery`/`hot`/`sleep`；**无 mining/dig/pickaxe 成员**（`find` TOTAL=0） | 没有挖掘速度字段 → 只能 (a) 提高每次 `DamageBlock` 的 dmg（prefix 改 arg2 乘倍率）或 (b) 循环调用；`BlockInfo.health` 决定单方块需要多少点伤害（运行时取 `GetBlockInfo(GetBlock(pos)).health`）；`ignoreLoot` 传 true 会吞掉落物 |
| 17 跳级（跳至第 N 层） | 可行 | `WorldGeneration::biomeDepth`（public Int32）+ `WorldGeneration::RegenerateWorld(Boolean twice)`（IEnumerator，public） | [il "ConsoleScript::<RegisterAllCommands>b__51_7"]（console `skiplayer` 的实现）`n = world.biomeDepth + 1`；`if (args.Length > 1) n = ConsoleScript::ParseInt(args[1])`；`world.biomeDepth = n - 1`；`world.StartCoroutine(world.RegenerateWorld(false))`（**1.3.1 更正**：这是游戏 console 自己的口径，`n` 是 0 基索引；`RegenerateWorld` 在 `WaitUntil` 之后还会把 `biomeDepth` 再 +1，而玩家看到的层号 = `biomeDepth + 1`。模组跳层按 1 基的「目标层」计算，启动前写的是 `WorldGenState.BiomeDepthForTarget(target) = target - 2`，上界取 `amountOfLayers`；把 console 的写法直接套到模组目标上会整高一层。）；日志 `"Going to layer " + n + " (" + world.biomeTitles[n] + ")."`。[fld "WorldGeneration::biomeDepth"] 其它 WRITE：`BlueHeart/<Cutscene>d__19`、`SaveSystem::TryLoadGame`、`WorldGeneration::Start`、`<InstantiateWorld>d__222`、`<RegenerateWorld>d__169`；`totalTraveled` WRITE 于 `IncreaseDepthByLayer`/`TryLoadGame`/`<RegenerateWorld>`。**无 SkipLayer 方法** | `RegenerateWorld` 重建整层并 `WorldGeneration/<Clear>d__171` 清空 `Item::allItems` → 模组缓存（雷达/ESP 列表）必须失效重建；`biomeDepth >= 9` 时存档命令直接 `throw "Cannot save the game at WHERE WE MUST REACH and beyond!"`；层切换期间 `PlayerCamera.main.body` 会被重建 |
| 18 查找（当前层查找指定物品） | 可行 | `Item::allItems`（`public static List<Item>`）+ `Item::id`/`Item::label`（public String）/ `ItemInfo::fullName`；`Item::GetItem(String id)` | [fld "Item::allItems"] 注册于 `Item::Start`、移除于 `Item::OnDestroy`、清空于 `WorldGeneration/<Clear>d__171`（`stsfld` 仅 `Item::.cctor`）；[il "Item::GetItem"] `GlobalItems[id]`（未知 id 抛 `KeyNotFoundException`）；`Item::GlobalItems` 由 `Item::SetupItems()` 填充（键是小写 id，如 `"bandage"`、`"rippeddressing"`）；`ItemLootPool::pool`（`Dictionary<String,List<String>>`）= 分类 → id 列表 | `allItems` 只含场景中已实例化的 Item（容器内物品是否仍被枚举需运行时对照 `Container::GetActualItemCount()`）；名称匹配二选一：`label`（本地化、随语言变）/ `fullName`（固定）；"在哪一层"没记录 → 只能按距离/筛选当前列表 |
| 19 刷物品（生成指定物品） | 可行 | `Utils::Create(String id, Vector2 pos, Single rot)`；`Item::SetCondition(Single)`；id 白名单来源 `ItemLootPool::pool` | [il "Utils::Create"] `Resources.Load(id)` → `Object.Instantiate(obj, pos, Quaternion.Euler(0,0,rot))` → `isinst GameObject`；[il "ConsoleScript::<RegisterAllCommands>b__51_4"]（console `spawn`）`id=args[1]`，`pos=鼠标世界坐标` 或 `ParsePosition(args[2])`，`condition=ParseFloat(args[3])`，`amount=ParseInt(args[4])`，循环内 `Utils::Create(id,pos,0)` → `TryGetComponent<Item>` → `Item::SetCondition(condition)` → `AmmoScript` 填 `maxRounds`；[il "ConsoleScript::<RegisterAllCommands>g__SpawnBodyItem|51_51"]（console `spawncategory`）`Utils::PickRandom(ItemLootPool::pool[cat])` → `Utils::Create` → `Body::AutoPickUpItem` | **id 是 Resources 路径，不是 `GlobalItems` 的 "bandage" 键**（两者语义不同）；未知 id → `Resources.Load` 返回 null → `Instantiate(null)` 空引用（lambda 里只有返回 null 时才抛 "Could not find entity"）；生成后需设 condition 否则物品耐久可能为 0（`Item::SetCondition`） |

## 五、战斗类（20–22）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 20 自瞄 | 可行 | `TurretScript::Shoot(FireInfo)` + `FireInfo::dir`/`FireInfo::pos`；射击方向来自 `GunScript::Fire` 里的 `transform.right` | [il "GunScript::Fire"] `facing = body.isRight ? 1 : -1`；`stfld GunScript::roundInChamber`=1；每次射击构造 `FireInfo`：`pos = suicide ? body.transform.position : barrel.position`，`dir = (transform.right + transform.up * Random.Range(-1,1) * verticalSpread) * facing`，`ignoreBody = !suicide`，`forceHead = suicide`，随后 `callvirt TurretScript::Shoot(FireInfo)`；[il "TurretScript::Shoot"] 开头即 `ldfld FireInfo::dir` → `Physics2D.RaycastAll(pos, dir, dist, LayerMask "Limb")`；`GunScript` **无瞄准目标字段**（`find "aimTarget"` TOTAL=0）；`Body::attackRot`(public Single)、`Body::targetLookPos`(public Vector3) 是表现层 | 必须 prefix `TurretScript::Shoot` 改写 `fi.dir = (target - fi.pos).normalized`（`FireInfo` 是 class，可改字段）→ 命中判定仍由 `RaycastAll` 沿新方向完成，无需自己算命中；目标枚举 = `FindObjectsOfType<Body>` 的 `Limb` 碰撞体（LayerMask "Limb"），需排除 `PlayerCamera.main.body`；`TurretScript::Shoot` 同时处理挖方块与打人（`WorldGeneration::DamageBlock`），改写方向会同时影响挖矿 |
| 21 无限子弹 | 可行 | `GunScript::roundsInMag`（public Int32）；`GunScript::roundInChamber`（public 枚举）；`GunScript::magCapacity`（public Int32） | [fld "GunScript::roundsInMag"] WRITE：`LoadMag`/`UnloadMag`/`Update`/`GuardScript::Die`；READ：`Update`、`PlayerCamera::HandleGunMenu`（`ldflda`，菜单直读）；[fld "GunScript::roundInChamber"] WRITE：`LoadMag`/`Update`/`Fire`/`GuardScript::Die`/`SelfHarmer::<Suicide>`；`AmmoScript::maxRounds`/`itemType`/`ammoType`；`GunScript::JamChance`（既有结论） | 只写 `roundsInMag` 不足：`Fire` 里是否可击发由 `roundInChamber` 状态机决定，写错值会走卡壳（`JamChance`）分支；`Update` 每帧改写这两个字段 → 需 postfix `GunScript::Update` 同时写 `roundsInMag = magCapacity` 与 `roundInChamber = Loaded`；换弹/`feedType` 分支需运行时验证 |
| 22 近战范围 / 近战速度 | 可行 | `AttackInfo::distance`、`AttackInfo::cooldown` → `Body::attackCooldown`；`Body::Attack(AttackInfo atk, Int32 slot)` | [fld "AttackInfo::distance"] 27 个 WRITE（`Item/<>c::<SetupItems>b__43_*` 每个近战武器 + `Body::DoUnarmedAttack`），唯一 READ 是 `Body::Attack`（IL_050b、IL_079b）；[il "Body::Attack"] `attackCooldown = AttackInfo::cooldown / (consciousness*0.01) * (1+overEncumberance) / (1+stimulantMultiplier*0.66)`（IL_034x–037f，另有分支直接 `attackCooldown = AttackInfo::cooldown`）；`unarmed` 时 `damage *= clawDamageCurve.Evaluate(clawHealth)`；挥击后对命中方块 `DamageBlock(hit.point, structuralDamage*?, 1, metalMoreDamage)` | `AttackInfo` 是每次攻击的实例（`Body::Attack` 参数）→ prefix `Body::Attack` 改 `atk.distance`/`atk.cooldown` 即可全局生效；但命中判定是否只受 `distance` 射线长度限制（还是另有 collider 半径判定）需运行时验证；`overEncumberance`/`stimulantMultiplier` 也会缩小 cooldown，倍率叠加要留余量 |

## 六、杂项（23–24）

| 功能 | 判定 | 入口 Type::Member | 关键 IL 或读写点摘要 | 待确认点 |
|---|---|---|---|---|
| 23 兽形音响（播放指定音效） | 可行 | `Sound::Play(String clip, Vector2 pos, Boolean twoDimensional, Boolean pitchShift, Transform follow, Single volume, Single pitch, Boolean noReverb, Boolean ignoreMixer)` | [il "Sound::Play"] string 重载 = `Resources.Load<AudioClip>("Sounds/" + clip)` 后转调 AudioClip 重载；AudioClip 重载 = `new GameObject("a", typeof(AudioSource))`、`transform.position = pos`、`pitch = Random.Range(pitch-0.15, pitch+0.15)`（`pitchShift` 时）或原值、`spatialBlend = 0/1`、`set_clip`/`PlayOneShot`；[str "Sounds/"] 20 条字面量：`Sounds/Splash/Big|Medium|Small`、`Sounds/biopod`、`Sounds/footstep/`、`Sounds/music/THETUTORIAL|endlabdrone|freedom|surfacebreachA|surfacebreachB|whathaveidone`、`Sounds/pant`、`Sounds/slide`、`Sounds/warningLoop`（其余音效名散落在各调用点的 `ldstr`，如 `"gunjam"`） | 音效参数 = Resources 相对路径（**不含** `Sounds/` 前缀、不含扩展名）；程序集内**没有完整音效清单** → 枚举只能运行时 `Resources.LoadAll<AudioClip>("Sounds")` 或逐个试 `Resources.Load`；`find`/`str` 只能抓硬编码项 |
| 24 切换游戏语言 | 可行 | `Locale::ChangeLanguage(String str)`；`Locale::GetAllLanguages()` | [il "Locale::ChangeLanguage"] `currentLangName = str` → `PlayerPrefs.SetString("locale", str)` → `currentLang = null` → `SceneManager.LoadScene(activeScene.name)`；[il "Locale::GetAllLanguages"] `Application.dataPath + "/Lang/*.json"` 逐文件 `JsonConvert.DeserializeObject<Language>`，`filename = Path.GetFileNameWithoutExtension`，`MiniLang` 显示名 = `Language.name + " (" + filename + ")"` + 版本不符提示；[calls "Locale::ChangeLanguage"] 唯一 caller `SettingsMenu/<>c__DisplayClass9_4::<SelectTab>b__5` | 传参是**语言文件名**（不含 `.json`，例如 `en`、`zh-CN`），不是显示名；调用会 `LoadScene` 重载当前场景 → 模组对象被销毁，需在调用前落盘状态并在加载后重建；`GetAllLanguages` 的返回元素带 `filename` 字段可直接用于调用 |

---

## 七、雷达专项（按 Wurst Radar 语义：96×96 方形 HUD 小地图，中心玩家箭头，实体 1×1 像素点）

### R1 五类实体的位置来源与显示名

| 类别 | 枚举来源（Type::Member） | 位置 | 显示名 | 证据 |
|---|---|---|---|---|
| 物品 Item | `Item::allItems`（`public static List<Item>`；`Item::Start` 注册、`Item::OnDestroy` 移除、`WorldGeneration/<Clear>d__171` 清空） | `transform.position`（Item 是 MonoBehaviour，挂在物品 prefab 上） | `Item::label`（public String，本地化）/ `Item::fullName`（属性） | [fld "Item::allItems"]、[members "^Item$"] |
| 生物 Body | 无全局表 → `Object.FindObjectsOfType<Body>()`；`Body` 是 MonoBehaviour（`[m163 f234]`），有 `public Rigidbody2D rb`、`public Limb[] limbs` | 优先 `Body::rb.position`（物理插值），退化 `transform.position` | **Body 无 name 字段**（[members "^Body$"] 只有 `charType`(Int32) 与 `LimbByName(String)`）→ 只能 `gameObject.name` 或 `charType` 映射 | [find "allBodies|bodies"] TOTAL=0 |
| 陷阱 Trap | 7 个独立类型无共同基类：`MineScript`、`BearTrap`、`FanTrap`、`SpikeStabberScript`、`CeilingTurret`、`GunmineScript`、`SawbladeScript`（+ 无人机 `LaserDroneScript`） | `transform.position` | 无名字字段 → `gameObject.name` 或类型名（中文映射表） | [types "Trap|Turret|Mine|Sawblade|Spike"] 8 个类型均为 `UnityEngine.MonoBehaviour` |
| 玩家 Player | `PlayerCamera::main`（public static）→ `PlayerCamera::body`（public Body）；**单机**，无远端玩家列表 | `PlayerCamera::body.rb.position` | 固定"玩家" | [find "isPlayer|localPlayer"] **TOTAL=0** → 没有 isPlayer 标志位 |
| 容器 Container | `Object.FindObjectsOfType<Container>()`；`Container` 是 MonoBehaviour，无静态列表（[members "^Container$"] 无 name 字段，只有 `maxWeight`/`itemsVisible`/`itemCount`/`GetActualItemCount`） | `transform.position` | `gameObject.name` + `Container::GetActualItemCount()`（可作为图标角标） | [members "^Container$"]、[fld "Container::itemCount"] |

### R2 全局列表与刷新成本

- 唯一真·全局注册表是 `Item::allItems`（`Item::Start`/`OnDestroy` 维护）→ 每帧遍历 O(n) 安全，无 FindObjectsOfType 成本。
- `Body` / `Container` / 7 个陷阱类型 **都没有注册表**：每帧 `FindObjectsOfType` = 每帧一次全场景对象表扫描 ×9 类，不可接受。
- 建议的替代方案（缓存 + 分层失效）：以 `WorldGeneration::world`（static 实例）与层切换为失效点 —— `WorldGeneration::RegenerateWorld` 内部 `WorldGeneration/<Clear>d__171` 会同时清空 `Item::allItems`，所以"层重建"是唯一必需的缓存失效事件；其余时间按 0.5–1s 间隔刷新一次目标列表，每帧只做位置插值与绘制。
- 更省的补充：陷阱与容器数量少且生命周期长，可在首次刷新后只对 `!= null` 的引用做位置更新，每 N 秒补一次新增对象扫描（`FindObjectsOfType` 结果里剔除已缓存的 instance id）。

### R3 玩家与生物的区分

- **没有 `isPlayer`/`localPlayer` 标志位**（`find "isPlayer|localPlayer|IsPlayer"` TOTAL=0）。
- 唯一可靠判据 = 引用相等：`body == PlayerCamera::main.body` → 本地玩家；其余 Body 全是 NPC/生物。
- `Body::charType`（Int32）是**角色类型**（1/2，对应 `Body::Eat` 里的食物偏好分支），不是"是否玩家"。
- 身份细分用组件：`GuardScript`（`P Body body { get; }` 私有 getter，另有 `isAiming`）、`TraderScript`（`reputation` 等 55 字段）、`SpiderHandler` 都是**独立 MonoBehaviour**（不是 Body 子类），因此 `body.GetComponent<GuardScript>()` 即可分类。

---

## 八、未找到入口清单（重要结论）

1. `Item` 上**没有** food/营养值字段 —— 食物数值藏在 `ItemInfo::useAction` / `useLimbAction` 的委托里（43 个食物 lambda 硬编码）。
2. **没有** `Body::Clean()` 或任何"清理污垢"方法 —— 只能写 `Body::dirtyness`（淋浴逻辑在 `LifepodShower::Update`）。
3. **没有**独立的 `FallDamage` 方法 —— 摔落伤害入口是 `Limb::OnCollisionEnter2D` → `Limb::ImpactDamage`。
4. **没有** `gravityScale` 字段 —— 只有 `Rigidbody2D::set_gravityScale` 调用点（`Body::FixedUpdate` 每帧写）。
5. **没有** climbSpeed/climbMultiplier 字段 —— 只有 `Body::climbVelocity` 一个可写状态。
6. **没有** buoyancy/swim/float 方法 —— 水只是液体格子 + `LiquidAffect` 效果，无浮力物理（第 9 项判定为"需验证"的原因）。
7. **没有** cargo 对 `get_actualMoveForce` 的任何项 —— `hasCargo` 只进 `get_actualJumpSpeed`（第 10 项判定为"需验证"的原因）。
8. **没有**世界空间血条类型（`HealthBar`/`BarScript` 均 0 命中）—— 现有血量 UI 全在 Canvas（`WoundView`）。
9. **没有** mining/dig/pickaxe 成员 —— 挖掘入口是 `WorldGeneration::DamageBlock`。
10. **没有** `SkipLayer` 方法 —— 入口是复刻 console lambda `ConsoleScript::<RegisterAllCommands>b__51_7`。
11. **没有** `SpawnItem` 方法 —— 入口是 `Utils::Create(String,Vector2,Single)`。
12. **没有** `GunScript` 瞄准目标字段 —— 入口是 prefix `TurretScript::Shoot(FireInfo)` 改写 `FireInfo::dir`。
13. **没有** `Body` 的 name 字段 —— 雷达生物显示名只能用 `gameObject.name`。
14. **没有** Body / Container / 陷阱的全局注册表 —— 必须 `FindObjectsOfType` + 缓存。
15. **没有**程序集内的音效清单 —— 只有 `Resources.Load<AudioClip>("Sounds/" + clip)` 与 20 条硬编码字面量。

---

## 九、实现风险 Top 5

1. **刷物品（19）—— id 语义错位。** `Utils::Create` 走 `Resources.Load(id)`，而 `Item::GlobalItems` 的键是小写物品名（`"bandage"`）；用 GlobalItems 的键去 Create 会拿到 null → `Instantiate(null)` 抛空引用。必须用 `ItemLootPool::pool`（分类→Resources 路径）作为 id 白名单，并在生成后 `Item::SetCondition`。
2. **跳级（17）—— 世界重建的连锁失效。** `RegenerateWorld` 会清空 `Item::allItems`（`WorldGeneration/<Clear>d__171`）、重建 `PlayerCamera.main.body`；任何持有 Body/Item 引用的模组状态（雷达缓存、ESP 列表、自动吃东西的目标、自瞄目标）都会变 null 引用。且 `biomeDepth >= 9` 时存档命令直接抛异常。
3. **自瞄（20）—— 改写时机与工具链耦合。** 方向必须在 `TurretScript::Shoot` 读 `FireInfo::dir` **之前**改写（prefix，不能 postfix）；`Shoot` 同时负责打人、挖方块与卡壳判定，改向后挖矿方向也会被拉向目标；`RaycastAll` 的 LayerMask 是字面量 `"Limb"`，目标必须是 Limb 碰撞体而不是 Body 根节点。
4. **无限子弹（21）—— 只改一个字段无效。** `roundsInMag` 与 `roundInChamber`（状态机枚举）在 `GunScript::Update` 每帧被重算；只写弹匣数会因为 chamber 状态不合法进入 `JamChance` 卡壳分支，表现为"子弹满但打不响"。必须同时维持 `roundsInMag = magCapacity` 与合法 chamber 状态。
5. **无昏迷 / 不倒地（4、5）—— 写入点过多 + 协程无法外部停止。** `consciousness` 有约 35 个 WRITE 点，逐点 patch 不现实；而 `Body::TheCoroutineThatMakesYouShitYourselfWhenUnconscious` / `BrainDamageRagdoll` 一旦启动就无法从外部停止，只能每帧 postfix `Body::HandleBody` 顶 consciousness 并在 `Update` 里 `Body::Stand(true)` 抵消，否则会被 `HandlePhysics` 重新摔（`timeRagdolled` 不归零）。
