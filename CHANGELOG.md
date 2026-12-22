# 更新日志

## 1.4.0 / 2026-12-21

### 新增

- 模块总数 **80**（世界 11 → 13）。新增世界模块 **时间控制器 `Timer`**（「天堂制造」：0.1–25.0x 时间流速滑条 + 时间静止开关与快捷键，挂在游戏唯一的速度入口上，暂停/过场/死亡/生成中不动手，关闭或离开世界还原基准值）与 **创世神 `Terraform`**（「更高级的小木斧」：左键绘制/右键擦除、1–16 圆/方笔刷、自由/直线/矩形填充、中键吸管、16 步撤销重做、每帧预算 128 格可调、只在当前层有效且不随存档保存；**绘制对象可选方块 / 液体**（7 种液体：水 / 荧光藻 / 原油 / 树汁 / 污水 / 岩浆 / 猩红垢泥，右键擦除写 0，`freeze_fluid` 可凝固液体模拟，不改方块不刷 chunk））。
- **音响增强**：随机播放 shuffle（每轮 Fisher-Yates 打乱、不立刻重复）；游戏 BGM 独立音量 `game_bgm_volume` 0–100%；进度条显示当前/总时长并可点击拖动 seek（native 流式不可 seek 时禁用并提示，FLAC 从目标帧重解尾段，歌词随 seek 同步）。
- **中文输入**：接入 IMGUI 原生文本框（`GUI.SetNextControlName` / `GUI.TextField` / `GUI.FocusControl`），覆盖设置弹层的文本与数值输入、选择器搜索与耐久、宏编辑器文本参数、存档修改器文本框；寻路命令行仍是旧通道。早期并排对比 8 方案的「输入法测试」窗口已移除。
- **模块调试**浮窗（界面设置按钮）：按模块显示名列调试项（`debug_timing` / `diag` 等），可拖可滚动；这些调试项在普通模块设置弹层里自动隐藏。
- **首启「温馨提示」模态**：配置 `[LiveGUI] FirstRunNotice` 默认 false，首次启动自动打开界面提示本模组完全开源免费并给出作者与仓库地址，确认后写回 true。
- **界面小彩蛋**：界面设置右下角版号小字（现 v1.4.0）；1.5 秒内连点 5 次开启彩虹界面（第 1–4 次逐步提示、第 5 次开启，节日日期弹节日问候；彩虹开启后再点一次版号即静默关闭、计数清零，只改显示、不改写用户 Accent）；按日期自动的节日配色与装饰（圣诞 / 新年 / 万圣节，不写配置）。
- **音响快捷键**：新增 `window_key` 设置（语言键 `music_window_key` = 打开/关闭音乐窗口快捷键），一键开关 `MusicWindow`；改键中 / 文本编辑态 / 首启弹窗捕获时不触发；与模块开关键同键时跳过并记一次日志；开窗同一帧吞掉 Space/Esc，避免一开窗就开始播放或立刻关掉。
- **宏：删除可撤销**：删掉的规则先标记为「已删除（尚未写入文件，可撤销）」，点「撤销删除」即可恢复（`customrules_undo_remove` / `customrules_removed_pending` / `customrules_undo_done`）。
- 语言键 zh / en 各 1126。

- **音响音量改百分数**：`volume` 0–100%（默认 80%），与「游戏 BGM 音量」（也是 %）统一；旧的小数配置经 ConfigMigrations schema 2→3 + SoundPlayer 的 `IConfigMigration` ×100 自动迁移。
- **时间控制器 `exclude_natural`**（默认开，新键 `timer_exclude_natural`）：排除游戏自然加速场景——UnconsciousFast 25x / DyingFast 3.5x 不压回，醒来或任意非自然档清掉覆盖标志后重新接管。
- 语言键 zh / en 各 1127。

### 修复

- **滑条拖动**：游戏的 `MouseDrag` / `MouseUp` 事件投递不可靠，过去按下后只跳一下就不再跟手。现在只把 `MouseDown` 当起拖，续拖改为轮询 `Input.GetMouseButton(0)` 与 `Input.mousePosition`，覆盖设置弹层、颜色三通道、窗口标题栏、选择器、MusicWindow、LifeEditorWindow、ModuleDebugWindow 与 TerraformWindow。
- **宏**：动作「启动/禁用模块」下拉改显示本地化模块名（与主界面一致、按显示名排序），保存值仍是内部 Name，旧规则兼容。
- **通知 toast**：自动换行（中文逐字、英文优先断词），每条高度动态、最多 6 行超出加省略号、宽度上限 320px。
- **滚动条**：统一 `Theme.ScrollBarWidth = max(4, OutlineWidth×5)`（Scale 1 → 5px）用于全部滚动条的轨道/滑块与几何，命中抓取带 `max(ScrollBarWidth, 8×Scale)`（1x 时 8px）；点轨道空白翻一页、按住可拖（`Input` 轮询），覆盖 Window / MusicWindow / LifeEditorWindow / ModuleDebugWindow / TerraformWindow / PickerWindow。
- **忍者**：移除 `safe` 保守模式设置；新增 `LaserDroneScript.Open` 拦截——忍者生效时开壳发现整段跳过（伪装态不现形、闭合态不开壳），`drone` / `follow` 默认开，冷冻无人机不再能看穿忍者。

- **一次性模块自关**（Blink / Immortal / Baritone）：`ModuleBase.SetEnabled(true)` 先置 `Enabled = true` 再调 `OnEnable`，`OnEnable` 抛异常时回滚；在 `OnEnable` 里自关的模块保持关闭。
- **跳层清理旧物品**：`CleanLeftovers` 改为遍历 `CaptureItems` 保存的直接引用，不再读完成时的 `Item.allItems`。
- **HUD 悬浮窗不穿透 ClickGUI**：雷达 / 状态栏 HUD / 注射 HUD 起拖前过 `ClickGuiManager.IsPointerOverWindow` / `HudLayer.PointerOverClickGui` 门禁，与 ClickGUI 窗口重叠时不再被穿透拖动。
- **启动顺序**：`Plugin` 改为 `PatchAll` 全部挂完之后才 `_store.LoadAll()`（修 Baritone 启动时健康检查误判拒绝启用）；schema 3 迁移只在 `fromSchema < 2` 时才跑 Ninja 1→2 的硬编码兜底。

### 修复（第二版审计，SHIT-MOUNTAIN-AUDIT-2.md）

- **数据安全**：`SaveFile` 写入改为 tmp + `File.Replace` 原子替换 + 回读校验，`RestoreBackup` 同样；回滚失败记日志；`InMainMenu` 增加读档过渡判据；槽缓存按 path + mtime + size。`FragileCreatures` 还原加存活门禁 / ID 复用校验 / OnDisable 顺序。`CustomRules` 的 `custom.json` 原子写、延迟加载、5 秒重试；宏窗口软删除可撤销、模块标签缓存、仅位置变化 > 0.5px 才落盘。
- **核心**：`Plugin.Awake` 的 `GetTypes` 捕获 `ReflectionTypeLoadException` 并逐条输出 LoaderExceptions；模块故障态 `Faulted` 与用户意图分离（`Running = Enabled && !Faulted`，Fail 不再写 enabled=0，OnDisable 异常记日志，Immortal / Blink 自关走 Manager，模块行与调试面板计数显示 Running）；`ConfigStore.WithBatchSave` 关 `SaveOnConfigSet` 批量只写一次；`ModuleLog` 去重表加计数 + Reset（语言重建 / 场景卸载 / 世界重载）；`HudLayer.ReleaseAllInput` / `PruneDead` / `SyncEditMode`；`EnumSetting` 存「文本 + 序号」兼容旧序号与切语言；`SettingAliases` 空迁移表 + `ConfigMigrations` 读磁盘 schema 判定；`ReloadForLanguage` try/finally 保底重建；`GameInputBlocker` 松手不再把 GUI 期间拖拽回放到世界（只清引用）。
- **反射 / 静默失效**：`HazardScan` 异常不缓存并穿透到 `TrapRules` 的 LegacyHazard 兜底；`AntiEffects` 先解析 darkening 成功才压暗（fail-open）；`GunCycle` 暴露 `TryGetGasTime` / `SetGasTime`、失败 60s 重试，`NoJam` 删第二份反射；失败闩家族（ItemDatabase / SpawnCatalog / LanguageSwitch / LocaleAliases / CustomRules / NightVision / BandageMaster / CargoWalk / NoSlippery）改带时间戳重试；Ninja / PathBox / PathCommands / EntityNames / Esp 反射缺失有日志；Ninja OnEnable 补补丁健康行；`PathHealth` 用 `Harmony.GetPatchInfo` 校验寻路补丁，Baritone 健康检查失败拒绝启用；`BoneMaster` limb==null 放行；Ninja 炮塔状态还原改 `HarmonyFinalizer`。
- **性能**：`PathRenderer` 仅 Repaint + 预览折线每 2 格取点 + 虚线节上限 32；7 个渲染模块 OnGUI 加 Repaint 门控（Esp / Trajectories / Freecam / LockHighlight / ExplosiveTimer / Radar / StatusHud，Freecam 另加输入阻断感知）；`SnapshotScheduler` 每拍一次 `BuildingEntity` 扫描并传两层、ExplosiveTimer 开关早退、6 个 `RegenerateWorld` Postfix 合并为 1；A* 时间片检查间隔 64→8；`DangerById` 按 id 缓存；Terraform 撤销重做进每帧预算、UI 命中 / 投影每帧缓存一次；FLAC 解码 scratch 复用 + 64 位 `ReadBits` + 上传块缓冲复用；`Draw.Measure` 复用 GUIContent、FitCache 结构体键、GuiStyles 整数键；`ModuleTooltips` 折行缓存；Search 命中上限 300 并显示「已显示最近 300 / 共 N」；Radar「显示自己」染色修好；NightVision 优先级仲裁与 AntiEffects 同步。
- **行为 / 正确性**：Timer 冻结 + 跳层（生成期写回基准 + unscaled 看门狗）；`WorldGenState` / `SkipLayer` 改 unscaledTime；玩家携带判据统一 `PlayerCarry`；跨隙跳无走速样本不再放行、WalkSpeed EMA 跨世界重置；`PathService` 失败清 Result + LastError、`RegenerateWorld` 失效走 Invalidate、Climbable 失效戳；`InfiniteAmmo` 不再把背包空弹匣无条件回满、关闭清幽灵弹量；`GravityArbiter`（Flight > Jesus > AntiGravity）；Mood / Radiation / Temperature / Wet 加 alive 门禁；`Immortal` 失败退避 1/2/3s；`Fov` 相机丢失基线不再累积、叠加层可重新捕获；Eye / Fov 的 VisionMask 统一解析；Freecam 输入阻断感知；`SoundPlayer` 单曲失败自动跳下一首（上限 10）；跳转状态 `ResetSeekState` 收口。

### 备注（审计中明确未做）

- 大结构去重未做：`HudFloatingWindow` 基类、`PinnedBodyModule` / M36 合并、视线 / 血条 / 线段统一、`GunScriptUpdateHub`。
- FLAC seek 仍为顺序解码尾段；GUI 侧显式 `Config.Save` 未改为置脏 + 1s 节流（本轮只修了 `ConfigStore` 批量写）；ItemNames 迁入 Snapshots 未做。

## 1.3.1 / 2026-12-15

### 适配 2026-12-15 游戏更新

- **补丁全量核对**：98 个 HarmonyPatch 特性 → 65 个唯一目标（64 个游戏方法 + 自家 `PathService.Tick`），**65/65 存在**，缺失 0、签名不兼容 0，AccessTools 与反射字段全部存在。
- **跳层**：层号口径修正。玩家看到的层号是 `biomeDepth + 1`，而 `RegenerateWorld` 在 `WaitUntil` 之后还会再 +1；旧代码写 `biomeDepth = target - 1` 会整整落高一层。现在启动前写 `target - 2`（`WorldGenState.BiomeDepthForTarget`），上界取 `amountOfLayers`；状态栏「层数」改为显示 `biomeDepth + 1`。
- **存档修改器**：适配多存档槽——`persistentDataPath` 下每个 `*.sv` 是一个槽（GUID 文件名、无索引文件、按修改时间倒序），读档成功仍会删掉该槽文件。新增第一个页签「存档槽」，共 7 个页签（存档槽 / 身体 / 肢体 / 物品 / 世界 / 运行设置 / 配方）；每个槽各有一份自己的 `<槽>.bak`；`runSettings` 升到 52 项，校验改为按名字核对每项类型，不再因版本增减条数而误报；配方条数按读入时记录。
- **物品表**：302 个物品（新增 `flare` 应急信号弹 → 实用物品、`cookedanimalflesh` 烤熟的动物肉块 → 食物），wiki 匹配 302/302。
- **版本号**：1.3.1。

## 1.3.0 / 2025-12-13

### 新增

- 模块总数 **78**，新增**医疗**与**自定义**两个分类（枚举顺序 Combat → Player → Medical → Movement → Render → World → Misc → Custom）。截肢大师、包扎大师、正骨大师、拔片大师、万灵药、抗辐射六个模块从「玩家」迁到「医疗」，配置段名不变，旧配置照常读取。
- **杀意感知**（视觉，默认关）：把陷阱真实的攻击判定范围画出来——钟乳石/冰锥/碎颅者向下 40m、尖刺向上 6m、炮塔 200m 且被地面截断、顶置炮塔跟着炮管转向、枪雷 1m 扳机 + 200m 弹道、地雷 12m 爆炸圆、音波炮径向 + 视线、辐射按 `radAtZero` 画等剂量虚线；脚本里没有距离字段的装置（捕兽夹/风扇/锯片/激光无人机/线圈/活塞/弹跳板/铁丝网/地玻璃/间歇泉/抓握草）不画。
- **刷生物**（杂项）+ 通用选择器：左栏搜索与列表、右栏明细、耐久滑条、已添加列表逐行删除，可「到指针」生成，窗口能拖拽/拉尺寸/记位置。生物 id 就是预制体名（与游戏 spawn 命令同一约定），名单从 Resources 里按 Body / 动物过滤（实测 12 个预制体）。刷物品也换成了同一个窗口。
- **存档修改器**（世界，默认关，仅主菜单）：直接读写 save.sv（gzip + JSON），页签覆盖身体 36 / 技能 15 / 肢体 12×15 / 物品 4×N / 世界 14；压缩与解压走游戏自己的 SaveSystem，写回前自动备份 .bak，写完回读校验，不一致自动回滚；非 ASCII 名字转 üXXXX 转义，绕开游戏写档只认 ASCII 的缺陷。
- **自定义规则**（自定义分类，默认开）：触发条件 15 种 + 动作 10 种，外加冷却、剂量、部位参数；规则存在 `BepInEx/config/Live/custom.json`，编辑器里带「立即测试」，改完即生效。
- **人生修改器**（玩家，默认关）：躯干 21 个字段 + 每个肢体 9 个字段 + 负面状态 + 技能经验，写回前按游戏自己的 Clamp 值域钳制；工具条一键全部治疗 / 满血 / 清空负面 / 重置为默认。
- **忍者**（玩家，默认关）：炮塔与枪雷在扫描前就被标成「已发现」，地雷、电圈、捕兽夹只吞玩家自己触发的；天花板炮塔没有「是否玩家」分支，属已知例外。
- **无中生有**（玩家，默认关）：材料不全也能按配方产出，缺的只留空位、空槽不扣东西，产物一次只生成一份。
- **抗干扰**（医疗，默认关）：掐掉脑外伤引发的画面镜像与操作反向的源头协程，两种症状一起消失。
- **音响重写为本地音乐播放器**：支持 wav / ogg / mp3，扫描 `%USERPROFILE%\Music\LiveMusic`（设置里可改）；歌词走游戏公开的对话通道，角色昏迷 / 脑损伤 / 过场时降级为自绘 HUD 字幕条并在窗口里说明原因。LRC 支持一行多时间标签、`offset`、增强型逐字标签（剥掉样式保留整行），中英歌词按当前语言选 `.zh.lrc` / `.en.lrc` 或 `stem.json` 的双字段，缺失时回退并标记。

### 改进

- **窗口输入闩**从共享布尔改成按持有者引用计数（`RequestInput` / `ReleaseInput`，`ReleaseAllInput` 兜底）：调试面板、快速导航、选择器、规则编辑器、人生修改器、伴奏窗口同时打开时不再互相关闩，先关的那个不会替别人放开键鼠。
- **不掉耐久**：只放行 `rotSpeed < 0` 的耐久回补（icepack −0.9/s、chestdrain、spacedrain），正常腐坏照旧拦；开枪后的耐久回填只补回本枪扣掉的那部分，不再顺手把枪补满。

### 实机反馈后的补充（同属 1.3.0）

- **音乐**：切歌改为主线程不阻塞（native 走 `DownloadHandlerAudioClip.streamAudio` 流式解码，实测切歌 568 ms → 26–46 ms），下一首在当前曲目播放期间预载（命中时切歌 0–2 ms）；支持 **FLAC**（Unity 原生 `AudioType` 无此格式，故内置纯 C# 解码器，用 STREAMINFO 的 PCM MD5 自校验，202/202 文件通过；16/24-bit、44.1–192 kHz、mono/stereo/多声道），并加 FLAC 内存闸门（默认 300 MB，超限跳过并提示）；歌词优先读同名 `.lrc`/JSON，其次读**音频内嵌标签**（ID3v2 USLT / FLAC Vorbis `LYRICS`，实测 843/849 首靠内嵌）；新增「让角色说歌词」开关（默认开）与 `debug_timing` 耗时日志。
- **寻路**：岩浆（液体 id 6）与炽热方块（`heatedrock` 36 / `mantle` 39）改为**硬闸门**默认禁行，新增「允许穿越岩浆」与「岩浆代价倍率」（默认 20）；水/血/redsludge 仍是危险加价；跨隙跳可飞越岩浆但落点仍把关；挖开排除炽热方块。
- **存档修改器**：页签扩到六个（身体 / 肢体 / 物品 / 世界 / 运行设置 / 配方）——运行设置含 `runSettings` 51 项（`unchipped` 等）与 12 条局级标量，配方页 137 条按下标与 `Recipes.recipes` 对应；缺档不再抛异常（给一句人话、按钮置灰，仅 `.bak` 存在时还原可用）；越界值改为钳制而非整批失败；修复「身体/世界」页签点选与布尔点击；新增「添加物品」「删除选中」。
- **选择器统一**：滚动条可拖/点轨道翻页、「数量」并入面板（耐久上方）、列表型数据源统一 `PickerListSource`；大扫除、查找、矿透、脆皮生物、自动吃喝全部迁到新面板（旧配置键原样保留），旧 `IdPicker`/`ReadOnlySetting` 已删除。
- **状态栏 HUD** 扩到 24 行（脑组织完整度、意识、疼痛、血量、出血、免疫力、体温、饥饿、口渴、反胃、体重、心情、精力、呼吸频率、辐射、心率、血压、血氧、力量、韧性、智力、剩余时间、体力、层数），血压按游戏公式显示「高压/低压」。
- **人生修改器**：修复命中判定坐标系错配（「写回」与整条工具条此前从未被点中）；写回后在窗口打开期间保持该值（游戏每帧重算躯干字段）。
- **杀意感知**：辐射圆改为「圆心十字 + 斜线 + 半径读数」+ 真实圆环（正交相机视口仅 10 m 高，21.7 m 的圈几何上不可能整圈入屏）；发现路径增加直接扫 `RadioactiveObject`。
- **忍者**：补上射线型陷阱（`SpikeStabberScript::CheckStab` 向上 6 m、`FanTrap` 扇叶 6.5 m）与尖刺踩踏；**明确不管冷冻无人机**（说明里写「更高科技，能看穿忍者」，三个无人机开关默认关）。
- **命名**：ESP/雷达/自瞄统一官方译名「冷冻无人机」/ Cryo-drone（`laserdrone` 伪装态官方名其实是「物资箱」，开壳后才是 `laserdrone2`），身份按组件 `LaserDroneScript` 判，伪装态也显示真身；旧名「激光无人机」仍可作为搜索输入。
- **其它**：「自定义」分类与模块改名为「宏 / Macro」（内部标识 `Custom`/`CustomRules`/`custom.json` 不变）；刷物品/刷生物设置弹层只剩「打开面板」；`ninja_des`/`conjure_des` 等旧描述键删除，统一走 `tooltip_*`。
## 1.2.0 / 2025-12-05

### 新增

- 语言表改为《我的世界》模组式：文案全部移到 `Live/Lang/{zh-CN,en}.json` 并随 DLL 一起编译，代码里 689 处内联双语改成 `L.K("键")`（`tooltip_<模块>`、`keybind`、`noclip`…）；外部 `BepInEx/config/Live/lang/*.json` 仍可覆盖。DLL 体积反而从 770 KB 降到 494 KB。
- 灵魂出窍：自由相机位置每帧回钳到与游戏同源的边界，不再出现「相机停在边界、鬼魂还在往外走」。
- 界面设置新增「调试」面板：256 条环形日志 + 模块数/语言/版本/FPS/玩家格坐标，可复制或清空。
- 滑条数值可点击手动输入（回车生效、Esc 取消、越界自动钳制）。
- 设置项按依赖隐藏：父开关关闭时，其颜色/子项不再占行高（通用 `DependsOn` 机制，ESP 已接 13 条）。
- 反重力可调：滑条为重力倍率（0 悬浮 / 1 原版 / 负值上升），关闭时写回实测值。
- 自瞄新增「瞄点纵向偏移」，对生物/陷阱/显现体统一生效。
- ESP 新增「陷阱冷却时间」：地雷引信、枪雷/线圈重置、炮塔 15s 重置/0.5s 开火，无字段的显示「就绪」。
- 新增战斗模块「自动破坏」「杀戮光环」，世界模块「无视距离放置」。

### 修复

- 灵魂出窍后无法移动（含关闭功能后）：`forceNoMovement` 被二次采样闩死，改为单次采样 + 无条件还原。
- 未植入芯片 + 全知之眼 + 灵魂出窍时的巨大中空黑圈：视野遮罩圆心改跟随自由相机、半径取屏幕对角线。
- 脆皮生物：关闭/清空后血量不恢复（空名单被当成「全部动物」）；商人按 `health >= 200` 判存活，钳到 1 会直接变尸体，现给 200.01 的安全下限。
- 自动破坏：会去打有血量但不该打的固定装置（维生舱加热器/泵/淋浴器/灯具）；瞄点归属错误导致对着 `cantHit` 的子物体空放；新增子弹口径视线与「空手也破坏」。
- 杀戮光环/自动破坏：视线射线从玩家自己的碰撞体内起算被判遮挡（两个模块都完全不出手）；沙藤等 Descriptor 层物体被当成墙（子弹其实穿过）。
- 寻路：贴墙下滑判据、安全落高硬闸、钻透地板、跨隙跳在无走速样本时失效、失败摘要缺少现场、快速导航「耗时」冻结。
- 快速导航耗时改为按「目标变化或 Running 假→真」重启计时。

## 1.1.0 / 2025-11-28

### 修复（用户反馈的 19 + 18 + 14 项里的缺陷）

- 语言切换不再需要重启：设置项标签过去是模块构造时求值的字符串，换语言只改绘制期文案。现在换语言会重建全部模块与 GUI（存盘、卸载、换语言、重建、恢复配置），标签、窗口标题、悬停说明、底部提示条即时同步。
- 不卡壳 / 无限子弹 / 自动装弹：卡壳分支不给 gasTime 赋值导致永久哑火；弹匣枪容量在弹匣物品上、旧逻辑在 roundsInMag == 0 时直接返回；两处都按 IL 证据重写。
- 自瞄：删掉「枪口距手 <= 3m」的门禁（手枪 0.96m、步枪 1.93m、泵动霰弹枪 3.21m，等于只有手枪能用），改为「这一枪在玩家自己的 GunScript::Fire 调用栈里」；员工（GuardScript）与陷阱不是 Body，改走独立敌对层；不再自建场景扫描，与 ESP 同帧。
- 近战加成只作用于玩家：Body::Attack 是玩家与 NPC 共用方法，MeleeSpeed / MeleeRange 过去会给敌人的挥击也加成，并把敌人冷却写进玩家的冷却圈。
- 反屏幕特效：关闭「血迹」会把 _BloodAmount（血量着色值）清零导致整屏灰白；全局变暗只写 darkProgress 会让 darkening 永不复位，进而 RegenerateWorld 的 WaitUntil 永挂、纸条不销毁、timeScale 卡 0.16（表现为卡死）。现在改由 _Bloodloss 承担血迹，darkening 用三态判据收敛。
- 跳层：完成判据取错字段（doingRegen 在 InstantiateWorld 之前就被清 false），改为四个闩的显式状态机 + 90s 兜底；跳层前捕获物品引用，只清理本次生成的旧实例。
- 卡死第二因：任一模块抛异常会让输入闩 Blocked 停在 true（GUI 能开关但游戏键鼠全哑）。现在逐模块 try/catch、每帧重算、GUI 隐藏即撤销。
- 万灵药（Immortal）：字段表化后逐字段跳过，不再整段失败；加死亡门禁（Body::alive 就是 brainHealth > 0，写回 100 会把尸体重判成活人）。
- 雷达 / ESP / 查找：屏幕外目标改画箭头 + 距离；物品名走 label、ItemInfo.fullName、Locale.GetItem 三档回退（smallbattery 等 4 个 id 不在 GlobalItems 会抛异常）；携带物品不再显示成世界点；陷阱判据改为读组件 IL（wiki 26 条全中）。
- 其它：抛物线预测起点改手持物位置并按真实重力与投掷力积分；爆炸物倒计时对地雷走事件驱动（最坏延迟 500ms 降到 1 帧）；自动吃喝支持黑白名单与口渴；刷好感量纲 0 到 200；隔空取物补 DoPickupCheck 的穿墙；喷子散射框改用同一顶点表栅格化；撬锁扇形补中线。

### 新增

- 模块总数 66（战斗 10 / 玩家 18 / 移动 12 / 视觉 12 / 世界 8 / 杂项 6），含状态栏 HUD、矿透、全知之眼、强制保存、讲价高手、保持温度/心情、抗辐射、大扫除、注射剂量 HUD、脆皮生物、永不耳鸣等。
- 界面：ESC 关闭、长文本悬停滚动、颜色选择器默认收起、滚轮反转、中文可粘贴输入、悬停说明 66 条。

### 重构（不改行为）

- EntityCache 1043 行拆成 85 行门面 + 12 个分层快照文件；消费者零改动。
- ClickGuiManager 876 行拆成 5 个 partial（输入 / 窗口与外观 / 持久化 / 渲染 / 核心）。
- Aim 666 行拆成 272 + AimTargets 393，去掉第二份场景扫描。
- SkipLayer 527 行拆成 347 + WorldGenState 343（反射字段名全仓一处）。
- ConfigStore 349 行拆成 379 + ConfigMigrations 319：新增 [LiveMeta] Schema 与模块改名迁移（幂等、不覆盖新值、不删旧段）。
- 6 份日志器合并为 ModuleLog；5 份世界到屏幕投影合并为 WorldProject；4 份分类下拉合并为 CategoryPicker；43 个方块 id 合并为 BlockTable（带运行期漂移自检）。
- Theme 外观字段改为只读，模块无法再改全局缩放与配色。
- 文档新增 docs/ARCHITECTURE.md（as-built）；修正 11 处与代码不符的描述；AIM.md 与 EVIDENCE-EXTRA.md 标注为实现前取证快照。

### 已知限制

见 docs/MODULES.md 的「已知限制」表（自动发电机不可行、耶稣为近似、传送无落点检测、视野的 orthographicSize 同时是地图边界钳制依据、商人 TraderScript::Start 天生 100% 好感等）。
