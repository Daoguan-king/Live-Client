# Live 模块悬停气泡文案

共 **94** 条 `tooltip_*` 键（`Live/Lang/zh-CN.json` 与 `Live/Lang/en.json` 各 94 条），覆盖 **87** 个模块中的 **87** 个（`tooltip_` + 模块 `Name` 小写，一一对应，没有缺键）；多出的 7 条是 `tooltip_life_editor` 与 6 个新模块的带下划线键（`tooltip_finger_blast` / `tooltip_water_breath` / `tooltip_character_swap` / `tooltip_drug_effects` / `tooltip_world_seed` / `tooltip_plush_rub`）——这些模块的 `Description` 读的是带下划线的键，自动查表用的无下划线键同样都在，见文末「键名特例」。
键 = `"tooltip_"` + 模块内部 `Name` 的小写（**不是**显示名：`Immortal` 显示为「万灵药」，键仍是 `tooltip_immortal`）。
运行时代码：`Live/GUI/ModuleTooltipText.cs`（`KeyPrefix + module.Name.ToLowerInvariant()` 查 `L.K`；缺键或两种语言都缺时回退 `Description`）；气泡绘制：`Live/GUI/ModuleTooltips.cs`。文案本体住在语言表里、随 `EmbeddedResource` 编进 DLL；**本文件只是它的可读副本**，改文案要改语言表并重新构建，或在 `BepInEx/config/Live/lang/*.json` 写同名键覆盖。玩家原文所在的 `功能详细信息.md` 在仓库里不存在（0 命中），其梗已逐条并入本表。中文保留梗并补一句功能说明；英文按 Mod Menu / Trainer 圈子口吻重写，不作直译。
长度预算：中文 ≤ 40 字、英文 ≤ 110 字符——气泡约两行，再长会被断行或截断。

## 与文案源的差异（维护须知）

- 源文档 65 条（`视觉` 标注 12 条但只列了 11 条），而模块比它多：`NoTinnitus`（永不耳鸣）源文档缺条，本表按同一口吻补写（「耳朵借我」）。
- 源文档里的表情梗（`🤡`「一键引爆」、`🖐️😡🤚`「刷物品」）改写成文字梗（「小丑行为」/「财来」）：Unity IMGUI 的字体不含 emoji 字形，气泡里会显示成方块。
- 原文里只写梗、不说明功能的条目，在梗后面补了一句功能（如「我手很长」→「近战挥击盒与刺击射线按倍率拉长」）。
- 1.2.0 / 1.3.0 新增或改写的模块（`KillSense` / `SpawnCreature` / `SaveEditor` / `CustomRules` / `AntiDisturb` / `Baritone` / `SoundPlayer`）沿用同一口径：先梗、后一句功能。

## 分类清单（9 分类 / 87 模块）

分类顺序取自 `Live/Core/ModuleCategory.cs:20-33` 的 `Order` 字段（Combat → Player → Medical → Movement → Render → World → Misc → Fun → Custom），与 GUI 分组顺序一致；表内按内部 `Name` 字母序排列。

### 战斗 / Combat（12 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Aim` | 自瞄 | 使用抖枪术来准确瞄准目标：开火瞬间把子弹拐向最近的敌人 | Aim assist. A little gun-fu, a lot of headshots — shots curve onto the nearest enemy. |
| `AutoBreak` | 自动破坏 | 熊孩子说是——自动对准并攻击范围内的可破坏地面物件 | Brat says hi — auto-aims and breaks destructible ground props in range |
| `AutoRack` | 自动拉栓 | 你已经是一个成熟的枪了，该学会自己拉栓了——泵动枪打一发自动上膛 | Auto-rack. Your gun grew up: pump-action cycles itself after every shot. |
| `AutoReload` | 自动装弹 | 你已经是一个成熟的枪了，该学会自己装弹了——缺弹自动从背包装填 | Auto-reload. Out of rounds? It feeds itself from your backpack — mags and tubes alike. |
| `CustomFireRate` | 自定义射速 | 我拿的是机枪！——把半自动/全自动的射速按倍率拉满 | Fire-rate slider. Turn any semi-auto into a buzzsaw — RPM is yours to set. |
| `FingerBlast` | 指爆 | 按热键在鼠标位置制造一次爆炸（范围可调） | Press the hotkey to detonate an explosion at the cursor (adjustable radius) |
| `InfiniteAmmo` | 无限子弹 | 子弹 = Inf.——手里这把枪打空立刻补满，不花你一颗库存 | Infinite ammo. The mag refills the instant it empties — just hold the trigger. |
| `KillAura` | 杀戮光环 | Rua~杀~戮~光~环——全自动瞄准并攻击范围内的实体 | Rua~ kill~ aura~ — auto-aims and attacks entities in range |
| `MeleeRange` | 近战范围 | 我手很长——近战挥击盒与刺击射线按倍率拉长 | Melee reach hack. Swing box and thrust ray stretched by a multiplier — long arms. |
| `MeleeSpeed` | 近战攻速 | 急迫III——近战冷却按倍率缩短，界面冷却圈同步 | Melee speed. Haste III for your swing cooldown — the HUD ring keeps up too. |
| `NoJam` | 不卡壳 | 卡壳？不存在的——卡壳判定归零，连旧的卡壳残留也顺手修好 | No jams. Jam roll zeroed and stuck bolts unstuck — click-click-click never again. |
| `NoRecoil` | 无后坐力 | 区区这点后坐力？——后坐与抬枪归零，弹道散布可选也归零 | No recoil. Kick and muzzle climb zeroed, optional zero spread — pure laser spray. |

### 玩家 / Player（17 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `AutoClean` | 我有洁癖 | 我有洁癖——污垢恒 0，血迹脏污不显示也不掉心情 | Neat freak. Dirt stays at zero — no blood, no grime, no trader side-eye. |
| `AutoEat` | 自动吃喝 | 你已经成熟了，该学会自己吃饭了——饿了渴了自动吃喝 | Auto-eat. Hunger and thirst below your thresholds get fed from the backpack. |
| `CharacterSwap` | 切换角色 | 切换角色：选择目标角色，下一层生效（保留物品、伤势与技能） | Character swap: pick a target character; applies on the next layer (keeps items, injuries, skills) |
| `Conjure` | 无中生有 | 你哪儿来的材料？——制作时缺啥补啥，身上已有的材料照常扣除 | Crafting skips the ingredient check. Missing parts are free; whatever you already carry is still consumed. Nothing is duplicated and no stack goes negative. |
| `FragileCreatures` | 脆皮生物 | 堪比大学生——选中生物血量钳到 1，摸一下就死 | Glass enemies. Chosen creatures get 1 HP — one tap kills anything alive. |
| `LifeEditor` | 人生修改器 | 把全身可调数值与器官做成一个可编辑窗口：躯干 21 项、每个肢体、负面状态、技能与经验（只在游戏中生效） | Every tunable body value and organ in one editable window: 21 torso fields, each limb, debuffs, skills and XP (in-game only) |
| `MerchantFavor` | 刷好感 | 親密度↑——所有商人好感度拉到滑条值 | Affinity up — every trader's favor set to the slider value |
| `Mood` | 保持心情 | 心情很重要——心情钉在设定值，界面读数也跟着一致 | Mood lock. Happiness pinned to the chosen value, and the UI finally agrees. |
| `Ninja` | 忍者 | I'm 令甲，I like 应身——一般的坠落类、枪械类陷阱不会发现你，音波炮与顶置炮塔对你停摆，冷冻无人机如今也看不穿忍者 | Traps cannot see you. You are a ninja. |
| `NoBlackout` | 无昏迷 | 同学，这里不让睡觉——意识恒 100，疼痛休克都打不昏 | No blackout. Consciousness locked at 100 — shock and pain can't put you under. |
| `NoRagdoll` | 不倒地 | 同学，这里不让睡觉——陷阱与爆炸冲击都不再让你倒地 | No ragdoll. Traps and blasts never flop you — death still drops you as usual. |
| `NoTinnitus` | 永不耳鸣 | 耳朵借我——听力损伤归零，炸完不再耳鸣也不再闷响 | No tinnitus. Explosions leave your ears pristine — no ringing, no 30s mute. |
| `Reach` | 隔空取物 | 职业小偷——交互距离 ×3，勾选后还能穿墙取物 | Long-arm looting. Pickup range times three — and yes, through walls. |
| `Stamina` | 无限体力 | 魔！爪！——体力每帧回满，跑跳攻击手摇都不耗 | Infinite stamina. Sprint, swing and crank forever — that bar never empties. |
| `Temperature` | 保持体温 | 冷了穿秋裤，热了吹空调——体温钉在 32–41℃ 的安全区间 | Thermal lock. Body temp pinned to a safe °C — no freezing, no heatstroke. |
| `WaterBreath` | 水下呼吸 | 水下不因呼吸受限消耗血氧（其它氧气上限与低氧伤害照常） | Underwater breathing no longer drains blood oxygen (other oxygen caps and hypoxia still apply) |
| `Wet` | 小狗抖水 | 汪~汪~汪~——湿度每帧归零，落水淋雨出汗都不湿 | Shake off water. One dog-mode wiggle and wetness hits zero — no rain penalty. |

### 医疗 / Medical（8 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `AmputateMaster` | 截肢大师 | 全自动截肢2.0——第一刀就判定断肢，小游戏瞬间完成 | Auto-amputation 2.0. First cut finishes the minigame; the game still cleans up. |
| `AntiDisturb` | 抗干扰 | 谁改我键位了？——脑外伤引发的画面镜像与操作反向直接掐在源头 | No mirror, no inverted controls. Brain damage can't flip your screen or your movement — stopped at the source (off by default). |
| `BandageMaster` | 包扎大师 | 大夫看了都说好——按出血量自动缠，止住就收手 | Bandage pro. Wraps until the bleeding is covered, then stops. Doctors approve. |
| `BoneMaster` | 正骨大师 | 咔！咔！咔！——正骨小游戏打开即完成，关节自动复位 | Bone setter. Crack-crack — the dislocation minigame ends the moment it opens. |
| `DrugEffects` | 药物效果 | 查看/调整/冻结/停止当前计时效果，添加计时器、药物与液体；右上角 HUD 显示剩余时间 | View/adjust/freeze/stop active timed effects; add timers, drugs and liquids; top-right HUD shows remaining time |
| `Immortal` | 万灵药 | 起来，不许睡！——一键全身治疗，治完自动关闭 | Panacea. One tap patches every wound — breaks, bleed, infection, shrapnel — then off. |
| `Radiation` | 抗辐射 | 切尔诺贝利幸存者——辐射值钉在设定值 | Chernobyl survivor — radiation pinned at the slider value |
| `ShardMaster` | 拔片大师 | 碎片取出来了吗？——拔片小游戏打开即清空，不提供镊子 | Shard puller. Tweezers not included — the shrapnel minigame clears itself. |

### 移动 / Movement（12 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `AirJump` | 空中跳跃 | 左脚踩右脚——滞空时再跳一次，不耗体力 | Air jump. Step on your own foot mid-air — one extra jump, zero stamina. |
| `AntiGravity` | 反重力 | 谷歌用了都说好——重力归零，水平移动与起跳照旧 | Anti-gravity. Zero G for you alone — drift around, and still jump normally. |
| `Blink` | 定点传送 | 瑞克很喜欢用——传送到鼠标所指位置，默认键 F | Blink. Port to wherever the cursor points — Rick's favourite party trick. |
| `CargoWalk` | 负重行走 | 一袋米要扛几楼？——负重与超重都不再减速 | Cargo walk. Weightless hauling — a bag of rice up ten flights at full speed. |
| `ClimbSpeed` | 攀爬速度 | 纯种猴子——攀爬的上下输入按倍率放大 | Climb speed. Pure-bred monkey — ladders and ropes blur past you. |
| `Flight` | 飞行 | 装B让你飞起来——WASD 直接飞，松手悬停不落 | Flight. WASD straight through the air — let go and hover like a show-off. |
| `Jesus` | 耶稣 | 他曾经在公元32年逾越节前后用过——自动浮在水面与熔岩上 | Walk on water. Jesus mode, circa 32 AD — lakes and lava are pavement now. |
| `JumpHeight` | 跳跃高度 | 跳高冠军——起跳初速度按倍率放大，仅玩家生效 | Jump height. High-jump champ — clear walls you had no business clearing. |
| `NoClip` | 穿墙 | > noclip_ ——关掉碰撞，穿墙穿地；卡住会送回安全点 | Noclip. Walk through walls and floors; a safe spot is restored on exit. |
| `NoFall` | 无摔落伤害 | 尼奥用过——落地不结算肢体冲击伤害 | No fall damage. Neo did it first — jump off anything and walk it off. |
| `NoSlippery` | 不脚滑 | 你不是狐狸——冰面不打滑，说停就停 | No slipping. Perfect traction on ice and wet floors — stop on a dime. |
| `Speed` | 移动速度 | 闪电侠——水平加速度与游戏限速一起按倍率放大 | Speedhack. Acceleration and the game's speed cap scaled together — Flash mode. |

### 视觉 / Render（13 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `AntiEffects` | 反屏幕特效 | 当心眼睛！！！——致盲、晕屏、变暗等屏幕特效逐项关闭 | No screen effects. Flashbangs, vignette, blur and darkening off — save your retinas. |
| `Esp` | 透视 ESP | 相传二娃的眼睛有这个功能——方框标注物品、生物与陷阱 | Wallhack ESP. Boxes on items, creatures, traps, containers and crystals. |
| `ExplosiveTimer` | 爆炸物倒计时 | 炸了吗？如炸——地雷与炸药上画出剩余引信 | Explosive timer. Live fuses on mines and dynamite — know exactly when it pops. |
| `Eye` | 全知之眼 | 我的眼睛就是尺——用于去除无芯片模式下的遮挡 | All-seeing eye. The no-chip vision fan becomes a full circle — walls hide nothing. |
| `Fov` | 视野 | 站得高看得远——调整视野距离 60–140 滑条 | Stand high, see far — view distance slider 60-140 |
| `Freecam` | 灵魂出窍 | 我没死，我只是看得很远——镜头出窍，本体原地不动 | Freecam. Out-of-body scouting at slider speed — your body stays put. |
| `InjectionHud` | 注射剂量 HUD | 这个剂量不会有事吧？——注射时逐支显示已注入的剂量 | Dose HUD. Live ml readout per syringe — check before you accidentally OD. |
| `KillSense` | 杀意感知 | 它想杀你——把陷阱真实的攻击判定范围画出来：砸落/尖刺的直线、爆炸与辐射的圆环 | It wants you dead. Draws each trap's real attack range: dropper/spike lines, blast and radiation rings. |
| `LockHighlight` | 开锁高亮 | 你就是做小偷的料——高亮所有撬锁点与密码锁 | Lock highlight. Every pickable lock and keypad outlined, progress optional. |
| `NightVision` | 夜视全亮 | 夜猫子——改写亮度与夜视参数，洞里夜里都全亮 | Night vision. Caves and midnight runs in full bright — no flashlight needed. |
| `Radar` | 雷达 | 这个雷达没辐射吧？——小地图式实体雷达，可拖动 | Entity radar. Minimap-style blips for everything nearby — draggable, zero rads. |
| `StatusHud` | 状态栏 HUD | 方便直观——关键状态一屏看全，每项可单独开关 | Status HUD. Stamina, mood, temp, rads and vitals on one clean panel. |
| `Trajectories` | 轨迹预测 | 抛物线太难了——画出真实弹道与投掷落点，可算反弹 | Trajectory prediction. Real muzzle lines and throw arcs with impact markers. |

### 世界 / World（15 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `AutoPickup` | 自动拾取 | 手慢无，顺手的事——每 0.2 秒收拢身边地面物品 | Auto-pickup. Ground loot hops into your pack every 0.2s — nothing left behind. |
| `Bargain` | 讲价高手 | 菜市场的大妈be like——自动讲价到第 7 次，惩罚前收手 | Haggling pro. Market-auntie prices — auto-haggle to 7, before the penalty. |
| `Baritone` | 寻路 | 听过男高音吗？一个《我的世界》的寻路模组，现在移植到这里了，不过不稳定 | Ever heard of Baritone? A Minecraft pathfinding mod, now ported here — still unstable. |
| `BigCleanup` | 大扫除 | 真勤奋啊——按半径清掉指定物品，默认只扫弹壳 | Big cleanup. Sweep chosen item IDs out of the world — shell casings by default. |
| `Detonate` | 一键引爆 | 说炸就炸——半径内的炸药与地雷全部按游戏逻辑炸掉 | One-key detonate. Every mine and dynamite in range goes off — clown-mode demolition. |
| `Durability` | 耐久修补 | 一次性：启用后把身上全部物品的耐久修满，然后自动关闭 | One-shot: repairs all carried items to full condition, then turns itself off |
| `ForceSave` | 强制保存 | 不让保存？我偏要——立刻存档并返回主菜单 | Force save. Save and bail to the main menu whenever you like — console style. |
| `NoPlaceLimit` | 无视距离放置 | 看我超级大~陆~——用废料 / 脚手架 / 攀爬绳放置时不再受 5 单位距离限制 | Behold my super-sized ~continent~ — scrap, scaffolding and climbing rope place with no 5-unit range limit |
| `QuickLockpick` | 秒撬锁 | 最强小偷——跳过撬锁小游戏，直接执行开锁判定 | Instant lockpick. Skip the minigame — the game's own instantOpen does the rest. |
| `SaveEditor` | 存档修改器 | 只在主菜单可用：逐项读取/修改/写回 save.sv，支持备份与恢复 | Main menu only: read, edit and write back save.sv (gzip + JSON). Backs up to save.sv.bak before writing, verifies by re-reading, and rolls back on mismatch |
| `SkipLayer` | 跳层 | 我在大气层——直接重生成到指定层，需二次确认 | Layer skip. Regenerate straight to the layer you want — double-tap to commit. |
| `SuperMiner` | 超级矿工 | 想必能挖到黄金吧？——结构伤害放大，徒手也能破方块 | Super miner. Structural damage cranked — even bare hands mine ore now. |
| `Terraform` | 创世神 | 更高级的小木斧——自由编辑地形 | A fancier wooden axe — sculpt the terrain freely. |
| `Timer` | 时间控制器 | 「天堂制造」——改变时间流速 | "Made in Heaven" — change the flow of time. |
| `WorldSeed` | 世界种子 | 进入新层级前弹出种子窗口：默认随机种子并全选，未修改时倒计时自动确认 | Before a new layer is generated, asks for a seed: random default fully selected, auto-confirms unless edited |

### 杂项 / Misc（7 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `IgnoreIntelligence` | 无视智力 | Int. = Inf.——智力钉到目标值，读书撬锁全按它判 | Ignore INT. Intelligence pinned high — reading, recipes and lockpicking pass. |
| `LanguageSwitch` | 切换语言 | 这是用于切换游戏语言的，不是模组的——切换会重载场景 | Switches the GAME's language, not the mod's. Expect a scene reload. |
| `Search` | 查找 | 福尔摩斯转世——按名字高亮物品生物，屏外目标给箭头 | Search. Highlight anything by name — off-screen targets get an edge arrow. |
| `SoundPlayer` | 音响 | 是他，自带BGM的人！——递归扫描音乐文件夹，播放 wav/ogg/mp3/flac | Local music player: recursively scans your music folder, plays wav/ogg/mp3/flac, reads same-name .lrc or embedded lyrics, and feeds each line through the game's own speech bubble / on-screen subtitle (voice toggle available). |
| `SpawnCreature` | 刷生物 | 万物皆可刷——按名字搜索生物预制体，点到哪生成到哪 | Spawn any creature: search prefabs by name, spawn at your feet or at the cursor. |
| `SpawnItem` | 刷物品 | 财来——按分类刷出任意物品，耐久与弹药照补 | Item spawner. Pick category, item, amount — money printer goes brrr. |
| `Xray` | 矿透 | X-ray——选中的方块描边标名，隔着墙也看得见 | X-ray. Outlined block names through solid rock — map the whole cave. |

### 好玩 / Fun（2 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `Mushroom` | 蘑菇 | 云南蘑菇——让画面像吃了菌子一样弯曲、扭动（迷幻视觉效果），关闭后立即恢复 | Yunnan mushroom — bends and wobbles the screen like a trip (psychedelic visual effect); restores instantly when turned off |
| `PlushRub` | 揉搓玩偶 | 背包里有玩偶时按设定间隔自动揉一下，发出吱吱声 | Automatically squeezes a plushie in your inventory at a set interval |

### 宏 / Macro（1 个模块）

| Name | 显示名 | 中文 | English |
| --- | --- | --- | --- |
| `CustomRules` | 宏 | 未知伤亡即将步入自动化——触发条件 + 动作 + 参数。规则保存在 BepInEx/config/Live/custom.json，改动即时生效。 | No-code macros: trigger + action + parameters. Macros live in BepInEx/config/Live/custom.json and apply immediately. |

## 键名特例（7 条）

以下模块的 `Description` 用带下划线的键；自动查表用的 `tooltip_` + `Name` 小写键同样存在（气泡显示自动查表键的文案）：

| 模块 | 分类 | 自动查表用的键（气泡） | 额外键（`Description` 用） |
| --- | --- | --- | --- |
| `LifeEditor` | 玩家 | `tooltip_lifeeditor` | `tooltip_life_editor` |
| `FingerBlast` | 战斗 | `tooltip_fingerblast` | `tooltip_finger_blast` |
| `WaterBreath` | 玩家 | `tooltip_waterbreath` | `tooltip_water_breath` |
| `CharacterSwap` | 玩家 | `tooltip_characterswap` | `tooltip_character_swap` |
| `DrugEffects` | 医疗 | `tooltip_drugeffects` | `tooltip_drug_effects` |
| `WorldSeed` | 世界 | `tooltip_worldseed` | `tooltip_world_seed` |
| `PlushRub` | 好玩 | `tooltip_plushrub` | `tooltip_plush_rub` |

`Conjure` / `Ninja` 曾经缺键、气泡回退到模块自己的 `Description`，现在两条键都已补进语言表（`tooltip_conjure` / `tooltip_ninja`），模块 `Description` 也改指它们；语言表里已经没有任何「Name + des」形式的旧回退键。

## 自检（缺 / 多集合比对）

在 `Live/` 目录下跑（PowerShell；`Name` 的表达式体与 `get { return "..." }` 两种写法都覆盖）：

```powershell
$src   = (Get-ChildItem -Recurse Modules -Filter *.cs | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n"
$names = [regex]::Matches($src, 'override\s+string\s+Name\s*(?:=>|\{\s*get\s*\{\s*return\s*)\s*"([^"]+)"') | ForEach-Object { $_.Groups[1].Value.ToLowerInvariant() } | Sort-Object -Unique
$keys  = (Get-Content Lang\zh-CN.json -Raw | ConvertFrom-Json).PSObject.Properties.Name | Where-Object { $_ -like 'tooltip_*' } | ForEach-Object { $_.Substring(8) } | Sort-Object -Unique
Compare-Object $names $keys   # <= 只在模块里（缺键），=> 只在表里（多余键）
```

当前结果：87 个模块名 vs 94 条键——**无缺**，多 7（`life_editor` 与 6 个带下划线额外键；自动查表用的 `tooltip_lifeeditor` / `tooltip_fingerblast` 等同样存在）。
