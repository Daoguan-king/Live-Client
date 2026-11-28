# AIM — 玩家命中链路取证 + 自瞄 / 无限子弹 / 近战攻速 / 近战范围 补丁方案

> **文档状态：实现前的取证记录（历史快照）。** 本文的判定与"枚举入口"说法反映的是开工前的代码状态，不是 as-built 说明；
> 后续实现已改动多处（例如实体不再逐个 `FindObjectsOfType`，而是走 `Live/Modules/Render/EntityCache.cs` 的分层快照）。
> 需要"当前代码到底怎么做"时，以 `Live/docs/MODULES.md` 与源码为准；本文只用于追溯"为什么当初这么写"。


目标程序集：`D:\SteamLibrary\steamapps\common\Casualties Unknown\CasualtiesUnknown_Data\Managed\Assembly-CSharp.dll`（Unity 2022.3.62 Mono / net48）。
取证工具：`Tools/AsmScan`（已构建：`dotnet bin/Release/net8.0/AsmScan.dll`），所有命令的工作目录为 `Tools/AsmScan`。
本文每条结论都带 `[cmd]` 复现命令 + IL 原文；**`il` 模式的第 3 个参数是"最大指令条数"（默认 60）**，EVIDENCE-EXTRA §20 以前误判"Fire 不生成弹道"就是被默认 60 条截断所致（本文件全部用 2000/1200 取全文）。

## 结论总览

| # | 问题 | 结论（一句话） | 首选补丁点 |
|---|---|---|---|
| 1 | AttackInfo 是什么 | 16 个 public 字段的纯数据类；**没有 dir/angle/hitMask**，方向由 `Body::Attack` 在调用时用 `targetLookPos` 现算，"range" 就是 `AttackInfo::distance` | — |
| 2 | 玩家开枪链路 | `PlayerCamera::HandleInput` → `PlayerCamera::HandleAttacks` → `Body::UseItemInHand` → `ItemInfo::useAction` 委托 → 枪：`GunScript::triggerPressed=true` → `GunScript::Update` → `GunScript::Fire(false)` → `TurretScript::Shoot(FireInfo)` → `Physics2D::RaycastAll`；近战：委托里 `new AttackInfo` → `Body::Attack` → `Physics2D::BoxCastAll/RaycastAll` | — |
| 3 | 瞄准方向来源 | `PlayerCamera::HandleInput` IL_001f–002e：`Camera.main.ScreenToWorldPoint(Input.mousePosition)` → `Body::targetLookPos`（全程序集唯一 WRITE）。枪：`Body::HandleVisuals` 用 `Vector2.SignedAngle` 把**手持物品 transform** 转到该点，`GunScript::Fire` 再取 `transform.right`；近战：`Body::Attack` 内 `dir=(targetLookPos-limbs[1].pos).normalized`（局部变量，无字段） | — |
| 4 | 自瞄 | prefix `TurretScript::Shoot` 改写 `FireInfo::dir`（枪，**最不易被覆盖**）；近战 prefix/postfix `Body::Attack` 临时改写 `targetLookPos`。敌人枚举用 `Object.FindObjectsOfType<Body>()`，排除 `PlayerCamera.main.body` + `!body.conscious` + 非 `GuardScript`/`tag=="Scientist"` | `TurretScript::Shoot`（rank1） |
| 5 | 无限子弹 | 唯一的递减点是 `GunScript::Update` IL_016e–0177（上膛时 `roundsInMag--`）；`GunScript::Fire` 不改 `roundsInMag`。拦截点 = postfix `GunScript::Update` 补满，**完全绕开 JamChance**（`JamChance()` 只依赖 `Item::condition` 与 `Item::isWet`） | postfix `GunScript::Update` |
| 6 | 近战攻速 | 冷却 = `Body::attackCooldown`（public Single），由 `AttackInfo::cooldown` 经意识/负重/兴奋剂公式换算（IL_034b–037f），在 `Body::HandleVariableUpdates` IL_027b–0288 每帧 `-= deltaTime` | postfix `Body::Attack` 除倍率 + 同步 `PlayerCamera::lastAttackCool` |
| 7 | 近战范围 | `AttackInfo::distance` **只被 `Body::Attack` 读**（IL_050b / IL_079b），全程序集无任何 `rangeMultiplier` 参与，数值写死在 27 个 `Item/<>c::<SetupItems>b__43_*` 与 `Body::DoUnarmedAttack` 里 | prefix `Body::Attack` 乘倍率 |

> 对既有文档的两处更正：
> 1. EVIDENCE-EXTRA §20 的结论（自瞄可行、入口 `TurretScript::Shoot` 改 `fi.dir`）**方向正确**，但当时看到的 IL 是被 60 条截断的；本文给出完整证据与"玩家开枪也走这条"的证明（`[calls "TurretScript::Shoot"]` TOTAL=5 含 `GunScript::Fire`）。
> 2. 任务书里"GunScript::Fire 只做后坐力/眼恐/失聪/零件耐久、没有生成弹道"是截断造成的误判：`Fire` 在 IL_0a00 之后组装 `FireInfo` 并调用 `TurretScript::Shoot`。

---

## 一、AttackInfo 是什么

```
[members "^AttackInfo$"]      → 16 个 public 字段 + 1 个 .ctor，无属性/无方法
[il "AttackInfo::.ctor" 60]   → physicalSwing=true, doAttackAnim=true, attackCooldownMult=1
[fld "^AttackInfo::"]         → 28 处 WRITE、Body::Attack 1 处 READ（distance）
```

| 字段签名 | 默认值（.ctor） | 写入方 |
|---|---|---|
| `System.Single AttackInfo::damage` | 0 | 27 个 Use 委托 / `Body::DoUnarmedAttack`；再被 `Body::Attack` IL_002e–0040 乘 run setting `"attackdamage"` |
| `System.Single AttackInfo::structuralDamage` | 0 | 同上；同样乘 `"attackdamage"`（IL_0045–0057） |
| `System.Single AttackInfo::distance` | 0 | 27 个 Use 委托 / `DoUnarmedAttack`；**只被 `Body::Attack` 读** |
| `System.Single AttackInfo::knockBack` | 0 | 27 个 Use 委托 / `DoUnarmedAttack` |
| `System.Single AttackInfo::cooldown` | 0 | 27 个 Use 委托 / `DoUnarmedAttack` |
| `System.Single AttackInfo::staminaUse` | 0 | 同上 |
| `System.Boolean AttackInfo::piercing` | 0 | 同上 |
| `System.String[] AttackInfo::swingSounds` | null | 同上（`"BSSwing1..4"`） |
| `System.Single AttackInfo::volume` | 0 | 同上 |
| `System.Boolean AttackInfo::physicalSwing` | **true** | `.ctor`；27 个委托中部分覆写为 false |
| `System.Single AttackInfo::rotateAmount` | 0 | 27 个 Use 委托 / `DoUnarmedAttack` |
| `System.Boolean AttackInfo::doAttackAnim` | **true** | `.ctor`；部分委托覆写 |
| `System.Single AttackInfo::attackCooldownMult` | **1** | `.ctor`；部分委托覆写 |
| `System.Boolean AttackInfo::metalMoreDamage` | 0 | 27 个 Use 委托 |
| `System.Boolean AttackInfo::unarmed` | 0 | 仅 `Body::DoUnarmedAttack` 置 true |
| `UnityEngine.GameObject AttackInfo::attackAnim` | null | 27 个 Use 委托（`Resources.Load("SwingAnim"/"ClawAnim")`） |

**关键否定结论**：`AttackInfo` **不存在** `dir` / `angle` / `hitMask` / `range` 字段（`[members "^AttackInfo$"]` 全表见上）。因此：
- "命中方向"不是物品给的数据，而是 `Body::Attack` 调用瞬间用 `Body::targetLookPos` 现算的**局部变量**（IL_00bd–00e8，`stloc.1`）→ 外部无法直接改，只能改 `targetLookPos` 或在更外层（`TurretScript::Shoot`）改 `FireInfo::dir`。
- "命中层"（hitMask）在 `Body::Attack` 里是**硬编码的"无 mask"**：`Physics2D::BoxCastAll(Vector2,Vector2,Single,Vector2,Single)` 与 `Physics2D::RaycastAll(Vector2,Vector2,Single)` 都是不带 LayerMask 的重载 = 命中所有层。

实例化点（`[calls ... ]`/`find`）：`newobj AttackInfo::.ctor` 共 **28** 处 = 27 个 `Item/<>c::<SetupItems>b__43_*`（166–172,173,175–179,181,183–185,187,189,191,193–195,197,198,200,238）+ `Body::DoUnarmedAttack`；`[calls "Body::Attack"]` 同样是 **TOTAL=28**（同一批调用方）。每次调用都是**新实例**（`newobj` 写在委托体内，没有任何字段缓存）→ 在 prefix 里直接改 `atk.distance` / `atk.cooldown` 不会被下一刀累积。

样例（单手近战"BS"）：
```
[il "Item/<>c::<SetupItems>b__43_166" 200]
--- internal Void Item/<>c::<SetupItems>b__43_166(Body body, Item item)
    IL_0001: newobj System.Void AttackInfo::.ctor()
    IL_0008: ldc.r4 50      → stfld AttackInfo::damage
    IL_0013: ldc.r4 75      → stfld AttackInfo::structuralDamage
    IL_001e: ldc.r4 0.75    → stfld AttackInfo::attackCooldownMult
    IL_0029: ldc.r4 5.2     → stfld AttackInfo::distance
    IL_0034: ldc.r4 270     → stfld AttackInfo::knockBack
    IL_003f: ldc.r4 0.4     → stfld AttackInfo::cooldown
    IL_004a: ldstr "SwingAnim" → Resources::Load<GameObject> → stfld AttackInfo::attackAnim
    IL_00ae: ldc.i4.0 → callvirt System.Boolean Body::Attack(AttackInfo,System.Int32)
    IL_00b6: (Attack 返回 true 时) Item::condition -= 0.0016666667
```

---

## 二、玩家开枪 / 近战的真实链路（两条）

### 2.1 入口（两条链共用）

```
[il "PlayerCamera::HandleInput" 2000]        # 尾部 IL_0581: call PlayerCamera::HandleAttacks()
[il "PlayerCamera::HandleAttacks" 400]
```
`HandleAttacks` 的早期返回门禁：`woundView.activeSelf` / `UIUtil.IsPointerOverUIElement()` / `MinigameBase.main.currentMinigame != null` / `LiquidTransfer.instance != null` / `blockItemUsage`。
之后：
- 按住 `KeyBinds.GetBind("attack")` 且（无物品 或 `!Stats.usableWithLMB` 或 `Stats.autoAttack`）→ `body.UseItemInHand()`；
- 或 `GetKeyDown("attack")` 同条件 → `body.allowUseItem ? UseItemInHand() : Talker(refuse)`。

```
[il "Body::UseItemInHand" 140]   [calls "Body::UseItemInHand"]  → PlayerCamera::HandleAttacks, Body::HandlePeriodicChecks
--- public Void Body::UseItemInHand()
    IL_0008: Body::get_conscious()            brfalse IL_005d
    IL_0011: Body::HoldingItem(handSlot)      brfalse IL_005d
    IL_001a: Item::get_Stats() → ldfld ItemInfo::usable        brfalse IL_005d
    IL_002d: Item::get_Stats() → ldfld ItemInfo::usableWithLMB brfalse IL_005d
    IL_004a: ldfld ItemInfo/Use ItemInfo::useAction
    IL_0057: callvirt System.Void ItemInfo/Use::Invoke(Body,Item)
    IL_005c: ret
    IL_005d: call System.Void Body::DoUnarmedAttack()     # 手里没有可用物品 → 空手
```
委托类型：`public delegate Void ItemInfo/Use(Body, Item)`（`[members "^ItemInfo$"]` 中 `F public Use useAction`）。

### 2.2 枪械链

| 步 | 方法（精确签名） | 关键 IL |
|---|---|---|
| 1 | `private Void PlayerCamera::HandleInput()` | IL_001f–002e 写 `Body::targetLookPos`；IL_0581 调 `HandleAttacks` |
| 2 | `private Void PlayerCamera::HandleAttacks()` | 门禁后 `Input.GetKey("attack")` → `call Body::UseItemInHand` |
| 3 | `public Void Body::UseItemInHand()` | `ItemInfo::useAction.Invoke(body,item)` |
| 4 | `internal Void Item/<>c::<SetupItems>b__43_156(Body body, Item item)`（同族 159/160/161） | `IL_0001: GetComponent<GunScript>()` → `IL_0007: stfld GunScript::triggerPressed (ldc.i4.1)` → `ret` — **只有这几条指令** |
| 5 | `private Void GunScript::Update()` | 见下方 IL：`triggerPressed && !firingPinStruck && roundInChamber!=Round(None) && !racked && !safe` → `Fire(false)` |
| 6 | `public Void GunScript::Fire(Boolean suicide)` | 后坐力/眼恐/失聪/枪口粒子/`Item::condition`；随后循环 `shotsPerFire` 次组装 `FireInfo` |
| 7 | `public static Void TurretScript::Shoot(FireInfo info)` | `RaycastAll(info.pos, info.dir, 200f, GetMask("Ground","Body","Limb","Descriptor"))` → 伤害结算 |

```
[il "GunScript::Update" 500]
    IL_0001: ldfld GunScript::triggerPressed        brfalse IL_0060
    IL_0009: ldfld GunScript::firingPinStruck       brtrue  IL_0060
    IL_0012: stfld GunScript::firingPinStruck = 1
    IL_001c: Sound::Play("guntrigger", ...)
    IL_0042: ldfld GunScript::roundInChamber        brtrue  IL_0060   # 0=Round 才算有弹
    IL_004a: ldfld GunScript::racked                brtrue  IL_0060
    IL_0052: ldfld GunScript::safe                  brtrue  IL_0060
    IL_005a: ldc.i4.0 → call System.Void GunScript::Fire(System.Boolean)
```
```
[il "GunScript::Fire" 600]
    facing(局部 stloc.0) = body.isRight ? 1 : -1
    rb.velocity -= (Vector2)(transform.right * facing) * knockBack
    body.eyeScareTime = 1
    if (!PlayerCamera.main.body.HasHearingProtection())
        hearingLoss += loudness * (hearingLoss > 20 ? 0.2 : 1)
    muzzleParticle.Play();  roundInChamber = 1 (Casing);
    Item::condition -= conditionLossPerShot * 0.01
    if (firingMode != 0) { if (Random.value > JamChance()) { racked = true; gasTime = desiredGasTime; }
                           else { racked = Random.value > 0.5; Sound.Play("gunjam"); } }
    Sound fireSound
    for (i = 0; i < shotsPerFire; i++)
        FireInfo fi = new FireInfo();                       # newobj
        fi.pos = suicide ? body.transform.position : barrel.position;
        fi.dir = (transform.right + transform.up * Random.Range(-1,1) * verticalSpread) * facing;
        fi.ignoreBody = (suicide == false);                  # ← 玩家开枪恒为 true
        fi.doTinnitus = false; fi.forceHead = suicide;
        fi.structureDamage = this.structureDamage; fi.animalDamage = this.animalDamage;
        TurretScript::Shoot(fi)
    SteamManager::TryUnlockAchievement("PLAYINGWITHFIRE", false)
    body.armsAnimator.SetFloat("gunangle", GetFloat("gunangle") + knockBack * 8)
```
`[calls "TurretScript::Shoot"]` **TOTAL=5**：`GunScript::Fire`、`GuardScript::Fire`、`TurretScript::Update`、`CeilingTurret::OnWillRenderObject`、`GunmineScript::OnWillRenderObject`。
`[calls "GunScript::Fire"]` **TOTAL=2**：`GunScript::Update`（suicide=false）与 `SelfHarmer/<GunSuicide>d__8::MoveNext`（suicide=true）。

弹道与伤害（`TurretScript::Shoot` 全文要点，`[il "TurretScript::Shoot" 900]`）：
```
    RaycastHit2D[] hits = Physics2D::RaycastAll(info.pos, info.dir, 200f,
        LayerMask::GetMask(new[]{"Ground","Body","Limb","Descriptor"}));
    hitPoint = info.pos + info.dir * 200;
    if (info.doTinnitus && Dist(info.pos, PlayerCamera.main.body.pos) < 20 && !护耳) → 耳鸣/失聪/眼panic/Talker("loud")/shake
    float dmgMult = Random.Range(0.85f, 1.15f);  List<Body> damaged = new();
    foreach (hit in hits) {
        if (hit.transform == info.ignoreTrans) continue;
        if (hit.rigidbody) hit.rigidbody.AddForceAtPosition(info.dir * structureDamage, hit.point, ForceMode2D.Force);
        PlayerCamera.main.body.CreateCloudSmall(hit.point, Vector2.zero);
        if (BuildingEntity b && !b.cantHit) { b.health -= (b.animal ? animalDamage : structureDamage) * dmgMult; ... }
        if (hit.collider.gameObject.layer == 6 /*Ground*/) { WorldGeneration.DamageBlock(hit.point + dir*0.5f, ...); hitPoint = hit.point; break; }
        if (hit.CompareTag("Scientist") && EndLabScript.instance) EndLabScript.instance.BeginEscapeSequence();
        if (info.ignoreBody) continue;                          # ← 静态极性见下方注（★ 待运行时确认）
        Limb limb = hit.TryGetComponent<Limb>();  Body b2 = limb ? limb.body : hit.TryGetComponent<Body>();
        if (damaged.Contains(b2)) continue;  damaged.Add(b2);
        b2.rb.velocity += dir * 15 * playerDamageMultiplier;
        if (playerDamageMultiplier > 0.4) b2.Ragdoll(); else b2.shock -= 30;
        Limb l = info.forceHead ? b2.limbs[0] : b2.GetClosestLimb(hit.point);
        l.pain += Random.Range(80,100) * pm / GetArmorReduction(); ... l.skinHealth / muscleHealth / bleedAmount / shrapnel / DamageWearables
        if (l.isVital || l.isHead) b2.internalBleeding += Random.Range(18,22) * pm / armor;
        if (Random.Range(0,1) < 0.3 * pm * pm) (pm > 0.4 ? l.BreakBone() : l.Dislocate());
        if (l.isHead && pm > 0.4) b2.consciousness = 0;  b2.brainHealth -= Random.Range(10,85) * pm / armor; ...
    }
    Instantiate(Resources.Load("Special/TurretLine")) → LineRenderer(0=info.pos, 1=hitPoint) → Destroy(go, 0.05f)
```
注（★ 待运行时确认）：上面那行 IL 静态读作「`ignoreBody == true` → `continue`（跳过 Body/Limb 伤害）」。而 `GunScript::Fire` 把 `ignoreBody` 设为 `suicide == false`，即**玩家开枪 `ignoreBody == true`**；若按此极性，玩家子弹将打不动任何 `Body`——与游戏实际表现相悖，故本文件只登记 IL 事实，极性列入 §九「未能确定」第 1 条。`FireInfo::ignoreBody` 全程序集仅 3 处访问（写：`GunScript::Fire`、`GuardScript::Fire`；读：`TurretScript::Shoot`），不存在第三处翻转，只可能是 `brtrue`/`brfalse` 二者之一，需运行时打靶一次性判定。另注：它与 `FireInfo::ignoreTrans` 是两个独立字段，勿混淆。

### 2.3 近战链

| 步 | 方法 | 关键 IL |
|---|---|---|
| 1–3 | 同上（`HandleInput` → `HandleAttacks` → `UseItemInHand`） | 同上 |
| 4 | `internal Void Item/<>c::<SetupItems>b__43_166(Body, Item)`（27 个） | `newobj AttackInfo` → 写字段 → `Body::Attack(atk, 0)` |
| 5 | `public Boolean Body::Attack(AttackInfo atk, Int32 slot)` | 门禁 → 冷却 → `dir` → `BoxCastAll`/`RaycastAll` → 伤害 |
| 4' | 空手：`private Void Body::DoUnarmedAttack()` | `new AttackInfo{damage=30, structuralDamage=20, distance=4.5, knockBack=200, cooldown=0.2, staminaUse=1, rotateAmount=11.5, unarmed=true, attackAnim=ClawAnim, piercing=false, volume=0.3}` → `Body::Attack(atk, 0)` |

`Body::Attack` 关键片段（`[il "Body::Attack" 2000]`，共 1026 条指令）：
```
IL_0001: Body::get_conscious()          brfalse IL_0c3f        # 未意识 → return false
IL_000c: ldfld Body::attackCooldown > 0 brfalse→ bgt.un IL_0c3f # 冷却中 → return false
IL_0027: starg.s slot = Body::handSlot                          # 传入的 slot 被忽略
IL_002f/0047: AttackInfo::damage / structuralDamage *= WorldGeneration::GetRunSettingFloat("attackdamage")
# 朝向翻转
IL_006e: if (isRight && targetLookPos.x < transform.position.x) Body::SwitchDir()
IL_0093: if (!isRight && targetLookPos.x > transform.position.x) Body::SwitchDir()
# 命中方向（局部变量 stloc.1，无法从外部注入）
IL_00be: ldfld UnityEngine.Vector3 Body::targetLookPos
IL_00c4: ldfld Limb[] Body::limbs   IL_00c9: ldc.i4.1   IL_00ca: ldelem.ref
IL_00d0: callvirt Transform::get_position()
IL_00d5: call Vector3::op_Subtraction(Vector3,Vector3)
IL_00e8: call Vector3::get_normalized() → stloc.1
# 冷却
IL_034d: ldfld AttackInfo::cooldown / (consciousness*0.01) * (1+overEncumberance) / (1+stimulantMultiplier*0.66) → stfld Body::attackCooldown  (IL_037f)
IL_039d: 否则 attackCooldown = AttackInfo::cooldown (IL_03a4)
IL_0385: TryExertSound(atk.cooldown * 1.15f, 0.35f)
# 第一次判定（physicalSwing = true 的挥舞类）
IL_04c6: new Vector2(1f, 3.5f) → V_4                        # 挥击盒尺寸
IL_04da: Mathf.Atan2(dir.y, dir.x) * 57.29578 → V_5          # 盒子角度（度）
IL_0500: limbs[1].transform.position
IL_050a: ldfld AttackInfo::distance
IL_0510: call UnityEngine.RaycastHit2D[] UnityEngine.Physics2D::BoxCastAll(Vector2,Vector2,Single,Vector2,Single)
IL_0517: if (!AttackInfo::physicalSwing) → IL_077c
# 第二次判定（physicalSwing = false，刺/戳类）
IL_0794: limbs[1].transform.position   IL_0799: ldloc.1   IL_079b: ldfld AttackInfo::distance
IL_07a0: call UnityEngine.RaycastHit2D[] UnityEngine.Physics2D::RaycastAll(Vector2,Vector2,Single)
```
> 两个物理查询都**没有 LayerMask 参数**（命中所有层），`Linecast` 才有 `LayerMask.GetMask(new[]{"Ground"})` 视线遮挡检查（IL_0582–0595）。

挥击分支命中后的伤害（`BuildingEntity`/动物）：`health -= atk.damage*dmgMult*(metalMoreDamage&&metallic?10:1)`（IL_05f1–0620）、`AddForceAtPosition(dir*damage*knockBack)`（IL_05cb–05ec）、`attackCooldown = attackCooldown*3.5*attackCooldownMult`（IL_0713–0727）、`PlayerCamera.lastAttackCool = attackCooldown`（IL_072c–0737）；非挥舞分支见 `BlockGround` 破坏（IL_07e7–089b）与其后的 `Limb`/`Body` 伤害段。

---

## 三、玩家瞄准方向来自哪里

**唯一**的鼠标→世界坐标转换点：
```
[il "PlayerCamera::HandleInput" 2000]
IL_001f: ldsfld PlayerCamera PlayerCamera::main
IL_0024: call UnityEngine.Input::get_mousePosition()
IL_0029: callvirt UnityEngine.Vector3 UnityEngine.Camera::ScreenToWorldPoint(UnityEngine.Vector3)
IL_002e: stfld UnityEngine.Vector3 Body::targetLookPos
```
`[fld "^Body::targetLookPos"]`：**WRITE 只有 `PlayerCamera::HandleInput`**；READ 12 处（`Body::Attack`、`Body::HandleVisuals`、`Body::FixedUpdate`、`Body::ThrowVelocity`、`Body::TryStepUp`、`Body::get_peekingBehind`、`GrapplingHook::get_Facing`、`PlayerCamera::HandleBlockPlaceGhost`、`PlayerCamera::HandleGunMenu`、`Item/<>c::<SetupItems>b__43_92/94/95`）。

两条消费路径：

1) **枪：靠"物品 transform 被转到鼠标方向"**
```
[il "Body::HandleVisuals" 1200]（Select-String "IL_0dbf:" -Context 45,12）
IL_0d62: HoldingItem(handSlot)                       brfalse IL_0e27
IL_0d73: Item it = GetItem(handSlot)                 stloc.s V_22
IL_0d86: ldstr "gun" → ItemInfo::HasTag("gun") → V_10
IL_0d9b: GetComponent<GunScript>() → V_23
IL_0da2: Vector2::get_right() * facing(ldloc.0)          # 基准向量 (±1,0)
IL_0dae: ldfld UnityEngine.Vector3 Body::targetLookPos   # 鼠标世界点
IL_0db5: ((GunScript)V_23).transform.position
IL_0dbf: Vector3::op_Subtraction → V_21 → get_normalized()
IL_0dd2: call System.Single UnityEngine.Vector2::SignedAngle(UnityEngine.Vector2,UnityEngine.Vector2) → V_24
IL_0ddf: if (Body::forceNoMovement) IL_0de1: it.transform.localEulerAngles = (0,0, ItemInfo::slotRotation)
                                     IL_0e0a/0e22: it.transform.eulerAngles = (0,0,V_24)   ← 物品本体旋转
IL_0e32: armsAnimator.SetBool("gun", V_10)
IL_0e46: armsAnimator.SetFloat("gunangle", V_9)   # 手臂视觉角，不是弹道
```
所以 `GunScript::Fire` 里的 `transform.right` 就是"物品朝向"，其源头是 `targetLookPos`；但注意两个削弱手感的机制：`ItemInfo::HasTag("gun")` 不成立（非枪物品）或 `Body::forceNoMovement` 为真时，物品被摁到固定角 `slotRotation`，此时开枪方向与鼠标无关。另有 `Body::overrideLookTime / overrideLookPos`（`Body::HandleVisuals` IL_0337–0357：`overrideLookTime > 0` 时用 `overrideLookPos` 代替 `targetLookPos`）——这是游戏自带的"临时改看/改枪口方向"开关，可作为备选注入点。

2) **近战：`Body::Attack` 内部现算**（见 §二 2.3 的 `IL_00be–00e8`）：`dir = (targetLookPos - limbs[1].position).normalized`，随后 `Atan2` 转成盒子角度。**没有中间字段**保存这个角度。

---

## 四、【自瞄方案】

### 4.1 三个可行补丁点（按"最不容易被覆盖"排序）

| 优先级 | 补丁点 | 覆盖范围 | 为什么最稳 / 风险 |
|---|---|---|---|
| **rank 1** | **prefix `public static Void TurretScript::Shoot(FireInfo info)`**，改 `info.dir` | 所有枪械（玩家 `GunScript::Fire`；同时作用于 `GunScript::Update` 的 `shotsPerFire` 每一发） | `FireInfo` 在 `GunScript::Fire` 内部 `newobj` 后**立刻**调用 `Shoot`，中间没有任何其它写 `dir` 的代码；`Shoot` 是 `dir` 的唯一读点（`[fld "^FireInfo::dir"]`：WRITE 5 处全在各射击者自身、READ 只有 `TurretScript::Shoot`）。改这里不动视觉、不动朝向、不影响其它 4 个射击者（用 `ignoreBody`/`pos` 近身判定门禁即可只作用于玩家） |
| rank 2 | postfix `private Void PlayerCamera::HandleInput()`，当有目标时把 `body.targetLookPos` 直接置为敌人世界点 | 枪 + 近战 + 空手（一条钩子全覆盖） | `targetLookPos` 每帧被 `HandleInput` 重写，postfix 时序上一定赢；但它是 12 个读点的公共输入（投掷速度、抓钩朝向、跨步、枪械菜单、格挡幽灵、物品委托），会让"投掷/抓钩/摸尸"等也朝敌人；且可见地转头/转枪。适合"整局锁人"的粗暴档，不作默认 |
| rank 3 | prefix+postfix `public Boolean Body::Attack(AttackInfo, Int32)`：prefix 存 `targetLookPos` 并改写为敌人位置，postfix 还原 | 仅近战/空手 | `dir` 是局部变量，攻不进去，只能改输入源；`Body::Attack` 也会被 `GuardScript` 之类的 NPC 走（`[calls "Body::Attack"]` TOTAL=28 中 27 个是**物品委托**、1 个 `DoUnarmedAttack`，NPC 的近战另走 `GuardScript::MeleeAttack`），所以必须用 `__instance == PlayerCamera.main.body` 门禁。副作用最小（只在攻击瞬间改，且同帧还原） |

**推荐组合**：rank1（枪）+ rank3（近战）。二者互不干扰、都不改视觉。

### 4.2 敌人列表与排除规则

- 枚举：`UnityEngine.Object.FindObjectsOfType<Body>()`（`Body : UnityEngine.MonoBehaviour`；程序集内**没有**任何 `Body` 静态注册表——`[members "^Body$"]` 只有 `interactionRange`/`consciousnessRiseRate`/`consciousnessFallRate`/`censorPain`/`censorMood` 五个 static 字段，雷达同款做法见 EVIDENCE-EXTRA §15）。
- 排除自己：`b != PlayerCamera.main.body`，再加 `b.transform != player.transform` 兜底。
- 排除已倒/已死：`b.conscious == true`（`Body::get_conscious`，`Body::Attack` IL_0001 用同一判定）。
- 敌我：**程序集内没有阵营/好感度系统**（`[types "(Faction|Relation|Team|Loyalty|Reputation)" 无相关类型`；`Body` 无 team/faction 字段）。可用判据只有组件与 tag：`GuardScript`（会开枪会近战的守卫，`GuardScript::Fire` 是其射击入口）+ `tag == "Scientist"`（`TurretScript::Shoot` 也用它判定实验室逃跑）；商人 `TraderScript` 应排除。
- 动物不是 `Body`（是 `BuildingEntity`，`BuildingEntity::animal`），默认不纳入；要打猎请单独开关。
- 视线：照抄 `Body::Attack` IL_0582–0595 的写法 `Physics2D.Linecast(from, to, LayerMask.GetMask(new string[]{"Ground"}))`，命中即视为被墙挡。

### 4.3 可直接照抄的实现

```csharp
// ── 共用选靶 ────────────────────────────────────────────────
internal static class AutoAim
{
    internal static bool  Enabled;
    internal static float MaxRange   = 60f;    // 世界单位
    internal static float MaxAngle   = 35f;    // 只在当前准星 ±35° 内吸附（保手感），0 = 不限
    internal static float HeightOffset = 1.1f; // 瞄准胸口而不是脚底
    internal static bool  RequireLos = true;
    internal static bool  OnlyHostiles = true; // 只认 GuardScript / tag "Scientist"

    internal static Body PickTarget(Vector2 origin, Vector2 currentAim)
    {
        var player = PlayerCamera.main ? PlayerCamera.main.body : null;
        if (player == null) return null;

        Body best = null; float bestSqr = MaxRange * MaxRange;
        foreach (var b in UnityEngine.Object.FindObjectsOfType<Body>())
        {
            if (b == null || b == player || b.transform == player.transform) continue;
            if (!b.conscious) continue;
            if (OnlyHostiles && b.GetComponent<GuardScript>() == null && !b.CompareTag("Scientist")) continue;

            Vector2 to = (Vector2)b.transform.position + Vector2.up * HeightOffset - origin;
            if (MaxAngle > 0f && currentAim != Vector2.zero &&
                Vector2.Angle(currentAim, to) > MaxAngle) continue;

            float sqr = to.sqrMagnitude;
            if (sqr >= bestSqr) continue;
            if (RequireLos && Physics2D.Linecast(origin, (Vector2)b.transform.position,
                                LayerMask.GetMask(new string[] { "Ground" }))) continue;

            bestSqr = sqr; best = b;
        }
        return best;
    }
}

// ── rank1：枪（所有 FireInfo 的 dir 在这里最终生效）───────────
[HarmonyPatch(typeof(TurretScript), "Shoot")]
internal static class AutoAimGunPatch
{
    // FireInfo 是 class，参数按引用传递，直接改字段即可；无需 ref
    private static void Prefix(FireInfo info)
    {
        if (!AutoAim.Enabled || info == null) return;
        if (!info.ignoreBody) return;                       // 只改"玩家开的枪"（suicide == false 时为 true）

        var player = PlayerCamera.main ? PlayerCamera.main.body : null;
        if (player == null || player.limbs == null || player.limbs.Length < 2) return;
        // 双重门禁：枪口必须贴着玩家（挡掉炮塔/地雷/守卫）
        if (Vector2.Distance(info.pos, player.limbs[1].transform.position) > 3f) return;

        var target = AutoAim.PickTarget(info.pos, info.dir);
        if (target == null) return;
        info.dir = ((Vector2)target.transform.position + Vector2.up * AutoAim.HeightOffset - info.pos).normalized;
    }
}

// ── rank3：近战 / 空手 ───────────────────────────────────────
[HarmonyPatch(typeof(Body), "Attack")]
internal static class AutoAimMeleePatch
{
    private static void Prefix(Body __instance, out Vector3 __state)
    {
        __state = __instance.targetLookPos;                  // 先无条件备份，保证 postfix 一定能还原
        if (!AutoAim.Enabled) return;
        if (PlayerCamera.main == null || __instance != PlayerCamera.main.body) return;

        Vector2 origin = __instance.limbs[1].transform.position;
        Vector2 aim = ((Vector2)__instance.targetLookPos - origin);
        var target = AutoAim.PickTarget(origin, aim);
        if (target != null) __instance.targetLookPos = target.transform.position;
    }

    private static void Postfix(Body __instance, Vector3 __state)
        => __instance.targetLookPos = __state;
}
```
注意：rank1 与 rank3 都挂在 `public Boolean Body::Attack(AttackInfo atk, Int32 slot)` / `TurretScript::Shoot(FireInfo)` 的**原始签名**上；HarmonyX 允许同一方法被多个 patch 类挂载，postfix 顺序在同一 `Harmony` 实例内按挂载顺序执行，跨实例无序——§5/§6/§7 的补丁若要互相配合，务必在同一个 `PatchAll` 里注册。

---

## 五、【无限子弹】

### 5.1 计数在哪、谁减

```
[members "^GunScript$"]
  F public Int32 GunScript::roundsInMag        ← 弹匣余弹
  F public Int32 GunScript::magCapacity       ← 弹匣容量
  F public GunScript/RoundInChamber roundInChamber  ← 枚举 { Round=0, Casing=1, None=2 }
  F public Boolean hasMag / racked / lastRacked / triggerPressed / firingPinStruck / safe
  F public Single gasTime / desiredGasTime    ← 循环射速节流
  F public Int32 shotsPerFire                 ← 一次扣扳机打几发
```
```
[fld "^GunScript::roundsInMag"]   TOTAL=8
WRITE GuardScript::Die / GunScript::LoadMag / GunScript::UnloadMag / GunScript::Update
read  GunScript::LoadMag / GunScript::UnloadMag / GunScript::Update ; ldflda PlayerCamera::HandleGunMenu
```
**唯一的递减点**在 `GunScript::Update`（上膛时扣一发），`GunScript::Fire` **完全不碰** `roundsInMag`：
```
IL_0148: ldfld GunScript::roundsInMag  ldc.i4.0  ble.s IL_01a8        # 弹匣空 → 什么都不做
IL_0152: ldfld GunScript::roundInChamber  ldc.i4.2  bne.un.s IL_01a8  # 只有 None(2) 才需要上膛
IL_015a: Random::get_value()
IL_0160: call System.Single GunScript::JamChance()
IL_0165: ble.un.s IL_017e                                            # value <= JamChance → 卡壳分支
IL_0168: stfld GunScript/RoundInChamber GunScript::roundInChamber = 0  # Round 入膛
IL_0175: ldc.i4.1   IL_0176: sub   IL_0177: stfld System.Int32 GunScript::roundsInMag   ← 唯一递减
IL_017e: ldstr "gunjam" → Sound::Play                                 # 卡壳：不扣弹、不补膛
```
`JamChance()` 只依赖 `Item::condition` 与 `Item::isWet`，与弹量无关：
```
[il "GunScript::JamChance" 80]
condition > 0.5 → Body::Remap(condition, 0.5, 1, 0, 0.0025)
else          → Body::Remap(condition, 0, 0.5, 0.0025, 0.1)
if (Item::isWet()) chance += 0.045
```
`LoadMag` 只在"装弹匣"分支 `roundsInMag = AmmoScript::rounds`（IL_0087）；`UnloadMag`/`GuardScript::Die` 写 0。

### 5.2 补丁：postfix `GunScript::Update`
```csharp
[HarmonyPatch(typeof(GunScript), "Update")]
internal static class InfiniteAmmoPatch
{
    private static void Postfix(GunScript __instance)
    {
        if (!Plugin.InfiniteAmmo.Value) return;
        // 只补"曾经非空"的弹匣：roundsInMag == 0 视为玩家主动卸匣/守卫尸体，不补（避免凭空造弹）
        if (__instance.roundsInMag > 0 && __instance.roundsInMag < __instance.magCapacity)
            __instance.roundsInMag = __instance.magCapacity;
    }
}
```
要点：
- 补在 `Update` **之后**（postfix），因为扣弹发生在 `Update` 内部；补在 `Fire` 上是无效的（`Fire` 不减弹）。
- **不需要**碰 `Item::condition`，因此 `JamChance` 行为完全不变，不会引入"越打越卡壳"（EVIDENCE-EXTRA §21 风险条目已排除）。
- 想连卡壳一起去掉：`[HarmonyPatch(typeof(GunScript), nameof(GunScript.JamChance))] static bool Prefix(ref float __result) { __result = 0f; return false; }` —— `Random.value > 0` 恒真 ⇒ 每次上膛成功，且 `Item::condition` 仍按正常速度磨损（不是无限耐久）。
- 弹匣里"那一发"不必管：`roundInChamber` 的循环（`Round→Casing→None→Round`）由 `Fire`+`Update` 自己完成。

---

## 六、【自定义攻速 / 近战速度】

| 目标 | 字段 / 方法 | 证据 |
|---|---|---|
| 每件武器的挥击基础冷却 | `System.Single AttackInfo::cooldown` | 27 个 Use 委托写死（例：`b__43_166` 写 0.4；空手 `DoUnarmedAttack` 写 0.2） |
| 实际冷却（玩家身上） | `System.Single Body::attackCooldown` | `[fld "^Body::attackCooldown"]`：WRITE `Body::Attack`/`HandleVariableUpdates`/`HandlePeriodicChecks`/3 个物品委托/`b__43_150`；READ `Body::Attack`/`HandleVisuals`/`PlayerCamera::HandleWorldUI` |
| 换算公式 | `attackCooldown = atk.cooldown / (consciousness*0.01) * (1+overEncumberance) / (1+stimulantMultiplier*0.66)` | `[il "Body::Attack"]` IL_034b–037f（另有 `ldc.r4 1` 分支在 IL_039d–03a4 直接赋值） |
| 冷却走表 | `attackCooldown -= Time.deltaTime` | `[il "Body::HandleVariableUpdates"]` IL_027b–0288 |
| UI 冷却圈 | `PlayerCamera::lastAttackCool` | `[fld "^PlayerCamera::lastAttackCool"]`（`Body::Attack` IL_072c–0737 写） |
| 枪械射速 | `GunScript::gasTime` / `desiredGasTime` / `firingMode` / `shotsPerFire` | `GunScript::Update` IL_0077–00c9（`gasTime -= deltaTime`），`Fire` 里 `gasTime = desiredGasTime` |

补丁（用 postfix 而不是改 `atk.cooldown`，这样 `TryExertSound(atk.cooldown*1.15, 0.35)` 的气声节奏保持不变）：
```csharp
[HarmonyPatch(typeof(Body), "Attack")]
internal static class MeleeSpeedPatch
{
    private static void Postfix(Body __instance, bool __result)
    {
        float mult = Plugin.MeleeSpeedMult.Value;          // 1.0 = 原速；2.0 = 两倍攻速
        if (!__result || mult <= 1f) return;               // 没打出去（冷却中/无意识）就不动
        if (__instance.attackCooldown > 0f) __instance.attackCooldown /= mult;
        if (PlayerCamera.main != null) PlayerCamera.main.lastAttackCool = __instance.attackCooldown;
    }
}
```
注意：
- `Body::Attack` 里命中后还会二次改写 `attackCooldown = attackCooldown * 3.5 * atk.attackCooldownMult`（IL_0713–0727），postfix 在其之后执行，所以"打中动物额外惩罚"也会被同比缩短。
- 若只想改某类武器：在 prefix 里判 `__instance.GetItem(__instance.handSlot)?.Stats.id`，或直接改 `atk.cooldown`（实例是新建的，安全）。
- 空手（`DoUnarmedAttack`）走同一条 `Body::Attack`，一并生效。
- `HandlePeriodicChecks` 也会写 `attackCooldown`（非战斗路径），postfix 只按 `__result==true` 生效，不受影响。

---

## 七、【近战范围】

```
[fld "^AttackInfo::distance"]   TOTAL=29
WRITE  Body::DoUnarmedAttack (4.5) + 27 个 Item/<>c::<SetupItems>b__43_* 委托
read   Body::Attack          ← 只有这一个读点
```
```
[il "Body::Attack" 2000]
IL_050a: ldfld System.Single AttackInfo::distance      # → BoxCastAll 的 distance 实参（IL_0510）
IL_079b: ldfld System.Single AttackInfo::distance      # → RaycastAll 的 distance 实参（IL_07a0）
```
结论：**没有 `rangeMultiplier` 参与**（`[find "rangeMultiplier"]` / `[members "^UsableObject$"]` 均无相关字段；`ItemInfo` 全表见 §一也无 range 字段）。"范围"是每把武器写死的常量，`Body::Attack` 直接拿它当物理查询长度。

补丁：
```csharp
[HarmonyPatch(typeof(Body), "Attack")]
internal static class MeleeRangePatch
{
    private static void Prefix(AttackInfo atk)
    {
        float mult = Plugin.MeleeRangeMult.Value;
        if (mult == 1f || atk == null || atk.distance <= 0f) return;
        atk.distance *= mult;          // 实例每次新建（见 §一），不会累积
    }
}
```
注意：
- 乘的是 `BoxCastAll/RaycastAll` 的 `distance` 与盒子尺寸 `Vector2(1, 3.5)` 中的长度维度，所以 `mult > 2` 时能穿墙打到墙后（BoxCast 无 mask、无视线检查）；需要"只能打到看得见的"就自己加 `Linecast`。
- 空手（`DoUnarmedAttack`）与所有近战物品一并生效；不影响枪械（枪走 `TurretScript::Shoot`，其射程硬编码 `200f`，要改需在 `Shoot` 前缀里自行 raycast）。
- 想改"打击盒宽度"只能自己重写查询，`AttackInfo` 无对应字段。

---

## 八、风险与待运行时验证

| 项 | 风险 | 处理 |
|---|---|---|
| 自瞄 rank1 的门禁 | `info.ignoreBody` 也可能被其它射击者置 true（`GuardScript::Fire` 的取值未逐条核对） | 已加"枪口距玩家 < 3f"双门禁；若仍误伤 NPC，改为比对 `info.pos == 玩家 barrel.position` |
| 自瞄 rank1 的时序 | `GunScript::Fire` 用的 `transform.right` 来自**上一帧** `Body::HandleVisuals` 的旋转（一帧延迟） | 只影响"未自瞄时的准星真实性"，改写 `info.dir` 后无影响 |
| 自瞄 rank3 的还原 | 若 `Body::Attack` 内部抛异常，postfix 不执行 → `targetLookPos` 留在敌人身上一帧 | 一帧无实质影响（`HandleInput` 每帧重写）；必要时用 try/finally 包住 `__state` 还原 |
| 无限子弹 | 对所有 `GunScript`（含 `GuardScript` 掉落的枪）生效 | 如需只对玩家生效：判 `__instance.body == PlayerCamera.main.body`（`GunScript::get_body` 是私有属性，用 `Traverse` 或改判 `transform.IsChildOf(player.transform)`） |
| 近战攻速 | 倍率过高会让动画/挥击音重叠（`AttackInfo::attackAnim` 实例 `Destroy(...,5f)`） | 上线前夹到 ≤3 |
| 近战范围 | 无 mask 的 BoxCast 放大后穿墙 | 需要时在 prefix 里自己做 LOS 判定 |

## 九、未能确定 / 已排除

- **未能确定**：`TurretScript::Shoot` 里 `if (info.ignoreBody) continue;` 的**极性**——静态看是「ignoreBody 为真则跳过 Body 伤害」，但 `GunScript::Fire` 把玩家开枪设为 `ignoreBody = true`，按此极性玩家子弹将打不动 `Body`，与直觉相悖。
  需运行时打靶一次性判定 `brtrue`/`brfalse`（排除路径：`[fld "^FireInfo::ignoreBody"]` 全程序集仅 3 条访问，写方 `GunScript::Fire`/`GuardScript::Fire`，读方仅 `TurretScript::Shoot`，无第三处翻转）。**不影响 §4**：rank1 只把 `ignoreBody` 当作「这是玩家开的枪」的门禁信号，与它在此处的伤害语义无关。
- **未能确定**：`ItemInfo::HasTag("gun")` 之外是否还有别的物品会让 `Body::HandleVisuals` 旋转手持物（已排除：`HandleVisuals` 里旋转手持物的写点只有 IL_0de1（`localEulerAngles`，`forceNoMovement` 分支）与 IL_0e22（`eulerAngles`）两处，都在 `HasTag("gun")` 分支内）。
- **已排除**：`AttackInfo` 存在方向/掩码字段（全表已列）；`rangeMultiplier`/`UsableObject` 影响近战距离（无此字段、无读点）；阵营/好感度系统（无相关类型）；`Body` 静态注册表（无 static 集合，只能 `FindObjectsOfType<Body>()`）；`GunScript::Fire` 内减弹（无写点）。
- **已排除**：`TurretScript::Shoot` 的 `dir` 会被后续代码覆盖（`FireInfo::dir` 在该方法内只读一次，且方法内不写回 `info`）。
