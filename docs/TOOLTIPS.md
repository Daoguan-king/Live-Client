# Live 模块悬停气泡文案

共 **70** 条（66 条原有 + 4 条由模块 Description 迁入：`tooltip_baritone` / `tooltip_autobreak` / `tooltip_killaura` / `tooltip_noplacelimit`），与 `Live/Modules/**/*.cs` 的 `public override string Name =>` 值一一对应（键 = 内部 Name 的小写，**不是**显示名：`Immortal` 显示为「万灵药」，键是 `tooltip_immortal`）。
运行时代码：`Live/GUI/ModuleTooltipText.cs`（薄查表：`L.K("tooltip_" + Name.ToLowerInvariant())`）；气泡绘制：`Live/GUI/ModuleTooltips.cs`。缺条目时回退模块自身 `Description`。

文案源：`Live/Lang/zh-CN.json` 与 `en.json` 的 `tooltip_<name>` 键（随 `EmbeddedResource` 编进 DLL）；**本文件只是它的可读副本**，改文案要改语言表并重新构建，或在 `BepInEx/config/Live/lang/*.json` 写同名键覆盖。玩家原文所在的 `功能详细信息.md` 在仓库里不存在（0 命中），其梗已逐条并入本表。中文保留梗并补一句功能说明；英文按 Mod Menu / Trainer 圈子口吻重写，不作直译。
长度预算：中文 ≤ 40 字、英文 ≤ 110 字符——气泡约两行，再长会被断行或截断。

## 与文案源的差异（维护须知）

- 源文档共 65 条（`视觉` 标注 12 条但只列了 11 条），而模块共 66 个：**`NoTinnitus`（永不耳鸣）源文档缺条**，本表按同一口吻补写（「耳朵借我」）。
- 源文档里的表情梗（`🤡`「一键引爆」、`🖐️😡🤚`「刷物品」）改写成文字梗（「小丑行为」/「财来」）：Unity IMGUI 的字体不含 emoji 字形，气泡里会显示成方块。
- 原文里只写梗、不说明功能的条目，在梗后面补了一句功能（如「我手很长」→「近战挥击盒与刺击射线按倍率拉长」）。

## 战斗（10）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Aim` | 自瞄 | 使用抖枪术来准确瞄准目标：开火瞬间把子弹拐向最近的敌人 | Aim assist. A little gun-fu, a lot of headshots — shots curve onto the nearest enemy. |
| `AutoRack` | 自动拉栓 | 你已经是一个成熟的枪了，该学会自己拉栓了——泵动枪打一发自动上膛 | Auto-rack. Your gun grew up: pump-action cycles itself after every shot. |
| `AutoReload` | 自动装弹 | 你已经是一个成熟的枪了，该学会自己装弹了——缺弹自动从背包装填 | Auto-reload. Out of rounds? It feeds itself from your backpack — mags and tubes alike. |
| `InfiniteAmmo` | 无限子弹 | 子弹 = Inf.——手里这把枪打空立刻补满，不花你一颗库存 | Infinite ammo. The mag refills the instant it empties — just hold the trigger. |
| `CustomFireRate` | 自定义射速 | 我拿的是机枪！——把半自动/全自动的射速按倍率拉满 | Fire-rate slider. Turn any semi-auto into a buzzsaw — RPM is yours to set. |
| `NoJam` | 不卡壳 | 多大了还卡壳？——卡壳判定归零，连旧的卡壳残留也顺手修好 | No jams. Jam roll zeroed and stuck bolts unstuck — click-click-click never again. |
| `NoRecoil` | 无后坐力 | 区区这点后坐力？——后坐与抬枪归零，弹道散布可选也归零 | No recoil. Kick and muzzle climb zeroed, optional zero spread — pure laser spray. |
| `MeleeRange` | 近战范围 | 我手很长——近战挥击盒与刺击射线按倍率拉长 | Melee reach hack. Swing box and thrust ray stretched by a multiplier — long arms. |
| `MeleeSpeed` | 近战攻速 | 急迫III——近战冷却按倍率缩短，界面冷却圈同步 | Melee speed. Haste III for your swing cooldown — the HUD ring keeps up too. |
| `Durability` | 不掉耐久 | 无法损坏——开枪磨损、护具受损、物品老化全部清零 | No durability loss. Gun wear, armor damage and item decay all zeroed. |

## 玩家（19）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Immortal` | 万灵药 | 起来，不许睡！——一键全身治疗，治完自动关闭 | Panacea. One tap patches every wound — breaks, bleed, infection, shrapnel — then off. |
| `Radiation` | 抗辐射 | 切尔诺贝利幸存者——辐射值钉在设定值（默认 0） | Radiation shield. Walk the Zone like a Chernobyl local — rads pinned at zero. |
| `Wet` | 小狗抖水 | 汪~汪~汪~——湿度每帧归零，落水淋雨出汗都不湿 | Shake off water. One dog-mode wiggle and wetness hits zero — no rain penalty. |
| `Stamina` | 无限体力 | 魔！爪！——体力每帧回满，跑跳攻击手摇都不耗 | Infinite stamina. Sprint, swing and crank forever — that bar never empties. |
| `Temperature` | 保持体温 | 冷了穿秋裤，热了吹空调——体温钉在 32–41℃ 的安全区间 | Thermal lock. Body temp pinned to a safe °C — no freezing, no heatstroke. |
| `Mood` | 保持心情 | 心情很重要——心情钉在设定值，界面读数也跟着一致 | Mood lock. Happiness pinned to the chosen value, and the UI finally agrees. |
| `AutoEat` | 自动吃喝 | 你已经成熟了，该学会自己吃饭了——饿了渴了自动吃喝 | Auto-eat. Hunger and thirst below your thresholds get fed from the backpack. |
| `BandageMaster` | 包扎大师 | 大夫看了都说好——按出血量自动缠，止住就收手 | Bandage pro. Wraps until the bleeding is covered, then stops. Doctors approve. |
| `AmputateMaster` | 截肢大师 | 全自动截肢2.0——第一刀就判定断肢，小游戏瞬间完成 | Auto-amputation 2.0. First cut finishes the minigame; the game still cleans up. |
| `BoneMaster` | 正骨大师 | 咔！咔！咔！——正骨小游戏打开即完成，关节自动复位 | Bone setter. Crack-crack — the dislocation minigame ends the moment it opens. |
| `ShardMaster` | 拔片大师 | 碎片取出来了吗？——拔片小游戏打开即清空，不提供镊子 | Shard puller. Tweezers not included — the shrapnel minigame clears itself. |
| `Reach` | 隔空取物 | 职业小偷——交互距离 ×3，勾选后还能穿墙取物 | Long-arm looting. Pickup range times three — and yes, through walls. |
| `NoBlackout` | 无昏迷 | 同学，这里不让睡觉——意识恒 100，疼痛休克都打不昏 | No blackout. Consciousness locked at 100 — shock and pain can't put you under. |
| `NoRagdoll` | 不倒地 | 同学，这里不让睡觉——陷阱与爆炸冲击都不再让你倒地 | No ragdoll. Traps and blasts never flop you — death still drops you as usual. |
| `AutoClean` | 我有洁癖 | 我有洁癖——污垢恒 0，血迹脏污不显示也不掉心情 | Neat freak. Dirt stays at zero — no blood, no grime, no trader side-eye. |
| `FragileCreatures` | 脆皮生物 | 堪比大学生——选中生物血量钳到 1，摸一下就死 | Glass enemies. Chosen creatures get 1 HP — one tap kills anything alive. |
| `MerchantFavor` | 刷好感 | 親密度↑——所有商人好感度拉到滑条值（满 200） | Merchant favor. Every trader's rep maxed at 200 — best prices, no haggling. |
| `InjectionHud` | 注射剂量 HUD | 这个剂量不会有事吧？——注射时逐支显示已注入的剂量 | Dose HUD. Live ml readout per syringe — check before you accidentally OD. |
| `NoTinnitus` | 永不耳鸣 | 耳朵借我——听力损伤归零，炸完不再耳鸣也不再闷响 | No tinnitus. Explosions leave your ears pristine — no ringing, no 30s mute. |

## 移动（12）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Speed` | 移动速度 | 闪电侠——水平加速度与游戏限速一起按倍率放大 | Speedhack. Acceleration and the game's speed cap scaled together — Flash mode. |
| `ClimbSpeed` | 攀爬速度 | 纯种猴子——攀爬的上下输入按倍率放大 | Climb speed. Pure-bred monkey — ladders and ropes blur past you. |
| `JumpHeight` | 跳跃高度 | 跳高冠军——起跳初速度按倍率放大，仅玩家生效 | Jump height. High-jump champ — clear walls you had no business clearing. |
| `AirJump` | 空中跳跃 | 左脚踩右脚——滞空时再跳一次，不耗体力 | Air jump. Step on your own foot mid-air — one extra jump, zero stamina. |
| `Flight` | 飞行 | 装B让你飞起来——WASD 直接飞，松手悬停不落 | Flight. WASD straight through the air — let go and hover like a show-off. |
| `NoClip` | 穿墙 | > noclip——关掉碰撞，穿墙穿地；卡住会送回安全点 | Noclip. Walk through walls and floors; a safe spot is restored on exit. |
| `AntiGravity` | 反重力 | Aiti-gravity——重力归零，水平移动与起跳照旧 | Anti-gravity. Zero G for you alone — drift around, and still jump normally. |
| `NoSlippery` | 不脚滑 | 你不是狐狸——冰面不打滑，说停就停 | No slipping. Perfect traction on ice and wet floors — stop on a dime. |
| `Jesus` | 耶稣 | 他曾经在公元32年逾越节前后用过——自动浮在水面与熔岩上 | Walk on water. Jesus mode, circa 32 AD — lakes and lava are pavement now. |
| `CargoWalk` | 负重行走 | 一袋米要扛几楼？——负重与超重都不再减速 | Cargo walk. Weightless hauling — a bag of rice up ten flights at full speed. |
| `NoFall` | 无摔落伤害 | 尼奥用过——落地不结算肢体冲击伤害 | No fall damage. Neo did it first — jump off anything and walk it off. |
| `Blink` | 定点传送 | 瑞克很喜欢用——传送到鼠标所指位置，默认键 F | Blink. Port to wherever the cursor points — Rick's favourite party trick. |

## 视觉（11）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Esp` | 透视 ESP | 相传二娃的眼睛有这个功能——方框标注物品、生物与陷阱 | Wallhack ESP. Boxes on items, creatures, traps, containers and crystals. |
| `Radar` | 雷达 | 这个雷达没辐射吧？——小地图式实体雷达，可拖动 | Entity radar. Minimap-style blips for everything nearby — draggable, zero rads. |
| `StatusHud` | 状态栏 HUD | 方便直观——关键状态一屏看全，每项可单独开关 | Status HUD. Stamina, mood, temp, rads and vitals on one clean panel. |
| `Eye` | 全知之眼 | 用于去除无芯片模式下的遮挡——视线扇形扩成整圆 | All-seeing eye. The no-chip vision fan becomes a full circle — walls hide nothing. |
| `NightVision` | 夜视全亮 | 夜猫子——改写亮度与夜视参数，洞里夜里都全亮 | Night vision. Caves and midnight runs in full bright — no flashlight needed. |
| `AntiEffects` | 反屏幕特效 | 我的眼睛！！！——致盲、晕屏、变暗等屏幕特效逐项关闭 | No screen effects. Flashbangs, vignette, blur and darkening off — save your retinas. |
| `Fov` | 视野 | 站得高看得远——视野角度 60–140° 滑条 | FOV slider. Push the camera from 60° to 140° — spot the flank first. |
| `Trajectories` | 轨迹预测 | 抛物线太难了——画出真实弹道与投掷落点，可算反弹 | Trajectory prediction. Real muzzle lines and throw arcs with impact markers. |
| `Freecam` | 灵魂出窍 | 我没死，我只是看得远——镜头出窍，本体原地不动 | Freecam. Out-of-body scouting at slider speed — your body stays put. |
| `LockHighlight` | 开锁高亮 | 你就是做小偷的料——高亮所有撬锁点与密码锁 | Lock highlight. Every pickable lock and keypad outlined, progress optional. |
| `ExplosiveTimer` | 爆炸物倒计时 | 炸了吗？如炸——地雷与炸药上画出剩余引信 | Explosive timer. Live fuses on mines and dynamite — know exactly when it pops. |

## 世界（8）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `QuickLockpick` | 秒撬锁 | 最强小偷——跳过撬锁小游戏，直接执行开锁判定 | Instant lockpick. Skip the minigame — the game's own instantOpen does the rest. |
| `AutoPickup` | 自动拾取 | 手慢无，顺手的事——每 0.2 秒收拢身边地面物品 | Auto-pickup. Ground loot hops into your pack every 0.2s — nothing left behind. |
| `SuperMiner` | 超级矿工 | 想必能挖到黄金吧？——结构伤害放大，徒手也能破方块 | Super miner. Structural damage cranked — even bare hands mine ore now. |
| `SkipLayer` | 跳层 | 我在大气层——直接重生成到指定层，需二次确认 | Layer skip. Regenerate straight to the layer you want — double-tap to commit. |
| `Detonate` | 一键引爆 | 一键引爆——半径内的炸药与地雷全部按游戏逻辑炸掉 | One-key detonate. Every mine and dynamite in range goes off — clown-mode demolition. |
| `ForceSave` | 强制保存 | 不让保存？我偏要——立刻存档并返回主菜单 | Force save. Save and bail to the main menu whenever you like — console style. |
| `Bargain` | 讲价高手 | 菜市场的大妈be like——自动讲价到第 7 次，惩罚前收手 | Haggling pro. Market-auntie prices — auto-haggle to 7, before the penalty. |
| `BigCleanup` | 大扫除 | 真勤奋啊——按半径清掉指定物品，默认只扫弹壳 | Big cleanup. Sweep chosen item IDs out of the world — shell casings by default. |

## 杂项（6）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `SpawnItem` | 刷物品 | 财来——按分类刷出任意物品，耐久与弹药照补 | Item spawner. Pick category, item, amount — money printer goes brrr. |
| `Search` | 查找 | 福尔摩斯转世——按名字高亮物品生物，屏外目标给箭头 | Search. Highlight anything by name — off-screen targets get an edge arrow. |
| `Xray` | 矿透 | X-ray——选中的方块描边标名，隔着墙也看得见 | X-ray. Outlined block names through solid rock — map the whole cave. |
| `IgnoreIntelligence` | 无视智力 | Int. = Inf.——智力钉到目标值，读书撬锁全按它判 | Ignore INT. Intelligence pinned high — reading, recipes and lockpicking pass. |
| `LanguageSwitch` | 切换语言 | 这是用于切换游戏语言的，不是模组的——切换会重载场景 | Switches the GAME's language, not the mod's. Expect a scene reload. |
| `SoundPlayer` | 音响 | 自带音响——在脚下播放任意游戏音效，无距离衰减 | Boom box. Play any game sound right on top of you — 2D, no falloff. |

## 自检（缺 / 多集合比对）

在 `Live/` 目录下跑：

```powershell
$names = Select-String -Path Modules\*\*.cs -Pattern 'Name => "([^"]+)"' |% { $_.Matches[0].Groups[1].Value } | Sort-Object -Unique
$keys  = Select-String -Path GUI\ModuleTooltipText.cs -Pattern '^\s*\{ "([^"]+)", new\[\]' |% { $_.Matches[0].Groups[1].Value } | Sort-Object -Unique
Compare-Object $names $keys   # 无输出 = 一一对应；<= 只在模块里（缺条目），=> 只在表里（多余键）
```

当前结果：66 vs 66，无缺无多（`Compare-Object` 空输出）。
