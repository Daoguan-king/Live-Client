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

## 5. 补丁（Patches/ 与各模块内嵌）

- Patches/：输入阻断（PlayerCamera.Update/LateUpdate、EventSystem、KeyBinds.GetBind、MinigameBase.Update、AdaptiveButton.Update）。
- 模块内嵌补丁类命名 = 模块名 + Patch，全部 internal static，靠反射挂载；每类第一个判断必须是 if (!Active) return;。
- 共享方法的归属判定：Body::Attack、Body::DoPickupCheck 这类玩家与 NPC 共用的方法，改数值前必须引用相等判 PlayerCamera.main.body，否则等于给敌人加成（MeleeSpeed / MeleeRange 已踩过）。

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
