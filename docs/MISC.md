# 杂项（Misc）批次可行性侦察

> 只读静态侦察。目标程序集 `D:\SteamLibrary\steamapps\common\Casualties Unknown\CasualtiesUnknown_Data\Managed\Assembly-CSharp.dll`。
> 工具 `Tools\AsmScan\bin\Release\net8.0\AsmScan.exe`（`AsmScan.exe <mode> <regex> [limit]`，mode = types|members|find|calls|fld|str|il；**il 第三参数是指令上限，默认 60，看全必须传 2000**）。
> 本文不重复 `AIM.md` / `EVIDENCE-EXTRA.md` 已确认的事实，只补杂项需要的部分。**已实测推翻 `EVIDENCE-EXTRA.md` 第 117 行风险 1**（“用 GlobalItems 的键去 Create 会拿到 null”不成立，见 §1）。

## 总览

| # | 功能 | 结论 | 能否枚举可选项 | GUI 控件需求 |
|---|------|------|----------------|--------------|
| 1 | 刷物品（指定物品） | **可行** | 能：运行时 243 个物品 id + 10 个分类 | 下拉框（分类 → 物品） |
| 2 | 查找（按名字搜索并高亮） | **可行**（物品为游戏真名；生物/陷阱/容器为模组合成标签） | 能：搜索键来自 `Item::GlobalItems` 与 `EntityCache` | 文本框 + 开关 |
| 3 | 无视智力 | **可行** | 固定 8 类读取点已全量枚举 | 开关（可选分项） |
| 4 | 音响 / 指定音效 | **可行** | 能：运行时 `Resources.LoadAll<AudioClip>("Sounds")` | 下拉框 + 播放按钮 |
| 5 | 切换游戏语言 | **可行**（会整场景重载） | 能：`Locale.GetAllLanguages()`，磁盘实测 4 个语言文件 | 下拉框 + 应用按钮 |

### 5 项共用的结论（先看这条）

Live 现成的设置类型够用，**5 项都不需要新增 GUI 契约**：
- `Live/Core/Settings.cs:99` `EnumSetting`（`Options` / `Index` / `Value`）→ 物品、音效、语言三个下拉框。
- `Live/Core/Settings.cs:132` `TextSetting`（唯一 string 值 + `NotifyChanged`）→ §2 的搜索框。
- `Live/Core/Settings.cs:157` `ActionSetting`（`ActionSetting(string key, Func<string> getText, Action invoke)`，`Persistent => false`，注释原文“点一下执行一次（刷物品、播放音效这类即时操作）”）→ 生成按钮、播放按钮、应用语言按钮。

---

## 1. 刷物品（指定物品）

**结论：可行。** 证据链闭合，不需要实机验证即可确定调用姿势：`Utils::Create` 的入参就是 `Item::GlobalItems` 的 Key。

**能否枚举可选项：能。** 运行时 `Item::GlobalItems`（`public static Dictionary<string, ItemInfo>`）的 Key 全量可取（`Item::SetupItems` 实测 243 个 `new ItemInfo::.ctor`，即 243 个物品），按 `ItemInfo::category` 实测 10 类：`medical|custom|utility|drug|container|trash|food|water|unobtainable|tool`。→ GUI 用两级下拉（分类 → 物品）。

### 入口证据

```
public static GameObject Utils::Create(String id, Vector2 pos, Single rot)
    IL_0001: call UnityEngine.Resources::Load(System.String)            // id = Resources 路径
    IL_0007: call Vector2::op_Implicit(Vector3)
    IL_0017: call Quaternion::Euler(Single,Single,Single)
    IL_001c: call UnityEngine.Object::Instantiate(Object,Vector3,Quaternion)
    IL_0021: isinst GameObject
public static GameObject Utils::Create(String id, Transform trans)       // 同样 Load + Instantiate(Object,Transform)
```

id 从哪来 = `ItemLootPool.pool` 里的字符串 = `Item::GlobalItems` 的 Key：
```
public static Dictionary<string, List<string>> ItemLootPool::pool
public static void ItemLootPool::InitializePool()
    IL_000a: 遍历 Item::GlobalItems
    IL_0068: ldloca V_1 / IL_006a: KeyValuePair::get_Key      // 拿的是 Key
    ...      List<string>::Add 到 pool[ItemInfo::category]
public static List<ValueTuple<string,ItemInfo>> ItemLootPool::AllItemsFromPool(String category)
    IL_0008: TryGetValue(category)
    IL_002f: Enumerable::Select(id => new ValueTuple<string,ItemInfo>(id, Item::GetItem(id)))
    IL_003a: ldnull                                          // 分类不存在返回 null
```

决定性证据（同一个字符串既当 pool 键又当 Create 参数）：
```
ConsoleScript::<RegisterAllCommands>b__51_5     // spawncategory 命令
    IL_0025: call ItemLootPool::AllItemsFromPool(category)
    IL_0054: ldfld ValueTuple`2::Item1          // pool 里的字符串
    IL_0086: call Utils::Create(String,Vector2,Single)
ConsoleScript::<RegisterAllCommands>g__SpawnBodyItem|51_51
    IL_0010: pool[cat] → Utils::PickRandom → IL_0038: Utils::Create → GetComponent<Item>() → Body::AutoPickUpItem
```

原版 `spawn` 命令（`ConsoleScript::<RegisterAllCommands>b__51_4`）就是刷物品的完整参考实现，生成后要做的事全在这里：
```
IL_0018: ldc.r4 1 → stloc.1        // 默认 condition = 1（不是 100）
IL_001e: ldc.i4.1 → stloc.2        // 默认数量 1
IL_006d: Utils::Create(args[1], pos, 0f)
IL_007d: Object::op_Implicit       // 判空
IL_0084~0099: 空则 throw new Exception("Could not find entity " + id + ".")
IL_009e: GameObject::TryGetComponent<Item>(out V_6)
IL_00a8: Item::SetCondition(Single)                                    // ① 耐久
IL_00b1: TryGetComponent<AmmoScript>(out V_8)
IL_00bf: itemType == 1 → IL_00cd maxRounds * cond → RoundToInt → stfld AmmoScript::rounds    // ② 弹药
IL_0102: Vector2::Distance(item.pos, PlayerCamera.body.pos) < 2 → Body::AutoPickUpItem(item)   // ③ 近身自动拾取
IL_0123: TryGetComponent<BuildingEntity>(out V_7) → stfld BuildingEntity::blockPlacedOn = WorldGeneration::WorldToBlockPos(pos + Vector2.down)  // ④ 建筑落地格
```

生成后是否需要额外初始化：**不需要手动 Setup——`Item` 上没有 Setup 方法**（只有 `static SetupItems()` 建表）。注册在 `Item::Start` 自动完成：
```
private Void Item::Start()
    IL_0037: AddComponent<LiquidAffect>() → stfld Item::affect
    IL_0048: Item::allItems.Add(this)
```
所以 `Create` 之后唯一必须补的是 ①`SetCondition(1f)`（否则用 prefab 序列化耐久）与 ②弹药（`AmmoScript.itemType == 1` 时 `rounds = RoundToInt(maxRounds * cond)`）。`Item::id` 由 prefab 序列化值提供、**不可写**（`fld 'Item::id'` = 26 read / 0 WRITE），模组不需要也不能设置它。

### 推荐接入点
- 数据源：`Item::GlobalItems`（每个 `ItemInfo` 取 `category` / `fullName`），缓存一次；`WorldGeneration::RegenerateWorld` 之后重取（`SetupItems` 也在那里调）。
- 执行：`Utils.Create(id, pos, 0f)` → `TryGetComponent<Item>` → `SetCondition(1f)` → `TryGetComponent<AmmoScript>` 补 `rounds` → 距离 < 2 时 `Body.AutoPickUpItem`（照抄 `b__51_4` 的 ①②③④）。
- 坐标：`Camera.main.ScreenToWorldPoint(Input.mousePosition)`（原版命令就用这个，`IL_0020~IL_0034`），或 `PlayerCamera.body.transform.position`。
- GUI：`EnumSetting`（分类）→ `EnumSetting`（该分类下的物品，切换分类时重建 `Options`）→ `ActionSetting`（生成）。可枚举，**不需要搜索框**。

### 风险
- 243 项塞进一个下拉太长，必须分类两级。
- 不存在的 id → `Resources.Load` 未命中 → `Utils::Create` 返回 null，必须像原版那样判空后再用（`IL_007d`）。
- `Item::GetItem(id)` 是 `GlobalItems[id]` 直接索引（缺 key 抛 `KeyNotFoundException`），只在 id 确定来自 `GlobalItems` 时用。
- 未生成世界 / 无 `PlayerCamera.body` 时 `AutoPickUpItem` 会空引用；照抄前先判 `PlayerCamera.main != null && PlayerCamera.main.body != null`。

---

## 2. 查找（按名字搜索并高亮）

**结论：可行。** 物品有真正的本地化名字来源；生物 / 陷阱 / 容器**没有**游戏侧名字字段，只能搜索模组合成的标签（`EntityCache` 已经这么做）。

**能否枚举可选项：能（搜索键可枚举），语义分两层：**
- 物品：`Item::GlobalItems` 的 Key + `ItemInfo::fullName`（本地化全名）+ `Item::label`（玩家自定义名，可为空）——游戏真实名字。
- 生物 / 陷阱 / 容器：无注册表、无名字字段，搜索键 = `EntityCache` 现成的 `Label`（生物按挂载脚本判定：守卫 / 商人 / 蜘蛛，否则 `gameObject.name`；陷阱按组件类型；容器 `gameObject.name + "  x" + 数量`）。

### 入口证据

物品名三来源（`Item::get_fullName` 全 IL）：
```
IL_004c: ldfld Item::label → IL_0051 String::IsNullOrEmpty
        非空 → ldfld Item::label                                   // 玩家自定义名优先
        空   → call Item::get_Stats() → ldfld ItemInfo::fullName    // 游戏本地化全名
IL_008e: PlayerCamera::ConditionToColorCode(condition) → " (" + 百分比 + "%" + EndColor() + ")"
```
→ `Item::get_fullName()` 带 `<color>` / `<sprite>` 富文本，**只能用于展示，不能当搜索键**；搜索键用 `Item.label` + `ItemInfo.fullName` 原串。

生物没有名字：
```
types 'Character|Animal'  →  TOTAL=0        // 没有 Character / Animal / BodyInfo 类型
members '^Body$'          →  只有 Int32 charType 与 LimbByName(String)   // 无 name 字段
```
角色 prefab 只有三条硬编码路径（`PlayerCamera::SpawnCharacter(Int32 chr)`）：`"Special/Characters/Experiment"`（IL_0009）、`"Special/Characters/Milky"`（IL_001e）、`"Special/Characters/Dune"`（IL_0033）。

`Locale::GetCharacter(String)` 是**台词**不是名字：
```
public static List`1 Locale::GetCharacter(String str)
    IL_0001~: PlayerCamera::main.body.charType → Locale::GetCharacter(str, charType)
public static List`1 Locale::GetCharacter(String str, Int32 chr)
    IL_0011: ldfld Language::character[chr] → Dictionary<string,List<string>>::TryGetValue(str)
    IL_0024: 未命中 → new List<string>() { str }        // 回退成原串
```
调用者全是对话/喊叫逻辑（`Body::Scream`、`Talker::Talk`、`TraderScript::TryHaggle`、`CorpseScript::OnWillRenderObject` …），返回多语言台词变体列表。

**唯一全局表是 `Item::allItems`**，其余类型靠 `FindObjectsOfType`：`Live/Modules/Render/EntityCache.cs:121`（Body）、`:139~146`（8 种陷阱组件）、`:169`（Container）。

### 推荐接入点
- 直接复用 `Live/Modules/Render/EntityCache.cs`：`Acquire()` / `Release()` 引用计数 + 0.5s 缓存 + `WorldGeneration::RegenerateWorld` postfix 失效（`:223`）全部现成，`Items/Bodies/Traps/Containers` 四条列表已带 `Label`。**不要新写扫场景代码。**
- 匹配：`label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0`；物品额外把 `Item::GlobalItems[id].fullName` 纳入匹配（`EntityCache.Entity` 只有 `Transform/Label/Body`，取 `ItemInfo` 需 `GetComponent<Item>()` 或给结构体加字段——加字段属跨模块改动，需 Lead 批准）。
- 高亮：`ModuleBase.OnGui` 里对命中项画框，绘制范式照抄 `Esp.cs:16~19`（`BoxSizeBase / LabelWidthBase / LabelFontBase` 缩放），缓存范式照抄 `LockHighlight.cs:24~35`（独立 0.5s 缓存 + `ColorSetting`/`SliderSetting`）。位置一律取 `transform.position`（**禁止 `Body::rb`**，本程序集未引用 `Physics2DModule`）。
- GUI：`TextSetting`（搜索串）+ `BoolSetting`（分类开关）+ `ColorSetting`（高亮色）+ `SliderSetting`（范围）。

### 风险
- 生物名是模组按组件类型猜的（`EntityCache.cs:190~196`），不是游戏文本：搜“守卫”能中，搜剧情里出现的专有人名不会中。GUI 需写明。
- `EntityCache` 每 0.5s 才刷新，物品被拾取后最多 0.5s 仍显示（`Esp` 已接受同样延迟）。
- 改 `Entity` 结构体会影响 `Esp`、`Radar` 两个现有使用者。

---

## 3. 无视智力

**结论：可行。** 用户原话只有“无视智力”，实测“智力”在程序集里就是 `Skills::INT`（**没有** `intelligence` 字段，`find 'intelligence|smartness|Iq'` 的命中全是 `liquid*` 被 `iq` 误匹配）。

**能否枚举可选项：能，且是有限集。** `fld 'Skills::INT'` = 25 处（4 写 + 18 读 + 3 `ldflda`），约束的功能共 8 类，全部列出如下。

### 入口证据

```
class Skills                     // System.Object
    public Int32 STR, RES, INT;
    public Single expSTR, expRES, expINT;
    public Int32 minSTR,maxSTR,minRES,maxRES,minINT,maxINT;
    public Single STRGainMult, RESGainMult, INTGainMult;
    Setup(Int32) / UpdateExpBoundaries() / AddExp(Int32,Single) / CheckForLevelUp(Int32&,Single,Int32&)
    static GetExperienceForLevel(Int32) / BaseSkills(Int32) / BaseMultipliers(Int32)
Body::skills                     // public 字段；所有读取点都是 ldfld Body::skills → ldfld Skills::INT
```

① 物品识别（`Recognition`）——“看得到物品说明”的唯一开关：
```
class Recognition { public Int32 min; public Boolean get_recognizable(); }
public Boolean Recognition::get_recognizable()
    IL_0001: ldfld Recognition::min
    IL_0006: ldsfld PlayerCamera::main → ldfld Body → ldfld Skills → ldfld Skills::INT
    IL_001a: cgt          // min > INT ?
    IL_001c: ldc.i4.0 / IL_001d: ceq
    IL_001e: ret          // => return !(min > INT)，即 min <= INT 才认得出
```
`fld 'ItemInfo::rec'` 共 8 处：写 `Item::SetupItems`、`ItemInfo::.ctor`；读 `Body::WearWearable`、`MinigameBase::ActiveMinigameUpdate`、`PlayerCamera::OpenItemCustomizer`、`PlayerCamera::ItemHoverDescription`、`PlayerCamera::HandleCurrentlyHeldIcon`、`WorldGeneration/<FinishWorldGeneration>d__215::MoveNext`。

`PlayerCamera::ItemHoverDescription(Item)` 是名字/描述被替换的地方：`IL_003d: ldfld ItemInfo::rec` → `IL_0042: call get_recognizable`；false 分支把名字换成 `Locale::GetOther("unknown" + category)`（`medical|drug|tool|container|utility|water|food` 走 `unknown<category>`，其余走 `unknownobject`），描述换成 `Locale::GetOther("unknownobjectdsc")` + 粉色警告 `"unknownobjectwarning"`（`{0}` 填 `Recognition::min`）后**直接 return**，不再拼耐久/电池/液体/重量。

② 配方可见：
```
public Boolean Recipe::get_visible()
    IL_0001: ldfld Recipe::specialKnown → brtrue → return true
    IL_0017: ldfld Skills::INT → IL_001d: ldfld Recipe::INT → IL_0022: sub → IL_0023: ldc.i4.s -3 → clt → ceq
    // => specialKnown || !((INT - Recipe::INT) < -3)，即 INT >= Recipe::INT - 3 可见
```
同族：`PlayerCamera::RecipeINTToColor`、`PlayerCamera::RefreshCurrentlySelectedRecipe`、`RecipeResult::SpawnResult`。

③ 能否读书：
```
public Boolean Body::get_canRead()
    IL_0001: ldfld Body::mindWipe → op_Implicit → true → return false
    IL_000e: ldfld Body::charType → IL_0013: ldc.i4.2 → beq → return false      // charType==2 永不能读
    IL_0017: ldfld Skills::INT → IL_0021: ldc.i4.4 → cgt → ret                  // INT > 4
```

④ 开锁精度（数字阈值，不是布尔）：
```
public Void LockpingMinigame::Start()
    IL_00d9: Minigame::get_game().get_body().skills.INT → IL_00ee: ldc.i4.s 10 → sub → stfld LockpingMinigame::pickLevel
    IL_00f7: (无道具分支) pickLevel = -1
public Void Openable::OnUse()
    IL_0060: ldstr "lockpickingkit" → Body::FindByIdThorough("lockpickingkit", out V_0)
    IL_007c: ldfld Skills::INT → IL_0081: ldc.i4.s 10 → IL_0083: bge
    IL_0085: ldnull → stloc.0                     // INT < 10 时把撬锁工具置空（不给加成）
```

⑤ 其余读取点：`Body::HandlePeriodicChecks`（周期检定）、`WoundView::UpdateSkillUI`（技能 UI 显示）、`Skills::get_INTFrom10` / `UpdateExpBoundaries` / `AddExp`（经验与边界）、`Item/<>c::<SetupItems>b__43_27/28/29`。写入点只有 4 处：`Skills::Setup`、`ConsoleScript::<RegisterAllCommands>b__51_12`、`MindwipeScript/<WipeRoutine>d__5::MoveNext`、`WorldGeneration::Start`。

**旁证（纠正前序 FEATURES.md 的混淆）：** `GlobalDark::DistortStr(String)` 与智力无关——唯一调用者是 `GlobalDark::HandleTooltip`，是黑暗/幻觉下的文本扭曲。`PlayerCamera::alwaysExpandDescriptions` 也不是智力通道（它绕的是悬停展开），真正的门是 `Recognition::get_recognizable`。

### 推荐接入点

**方案 A（全局、单点，推荐）：抬高 `INT` 字段本身。** 8 类读取点全是 `ldfld Skills::INT`（没有属性包装、没有集中访问器），把 `PlayerCamera.main.body.skills.INT` 写到阈值以上（例如 10）即一次性覆盖物品识别、配方、读书、开锁、开箱、周期检定全部路径。
```
// 开启：orig = body.skills.INT; body.skills.INT = 10;
// 关闭：body.skills.INT = orig;
```
重取时机：`WorldGeneration::RegenerateWorld` / `Start` 会重建 `PlayerCamera.body`，必须重新套用（与 `EntityCache` 的失效点同一处）。

**方案 B（精确、分项可控）：逐个 Harmony Prefix。**

| 目标 | 补丁 | 语义 |
|------|------|------|
| 物品识别 | `Recognition::get_recognizable` Prefix → `__result = true; return false` | 一次覆盖全部 6 个 `ItemInfo::rec` 读取点 |
| 配方可见 | `Recipe::get_visible` Prefix → `__result = true` | 配方全可见 |
| 读书 | `Body::get_canRead` Prefix → `__result = true` | 但 `charType == 2` 的原意（文盲角色）也被绕 |
| 开锁 | `LockpingMinigame::Start` Postfix → 覆写 `pickLevel` | `pickLevel` 取值语义**需实机验证** |
| 开箱带工具 | `Openable::OnUse` | `INT<10` 的清零是方法内局部变量（`IL_0085 ldnull → stloc.0`），事后无法改，只能 Transpiler 或 Prefix 重写 `OnUse` |

**建议默认走方案 A**（单点、无 Transpiler、行为等价于“智力足够”）；方案 B 里 `Openable::OnUse` 那条不做（成本/收益不划算）。

### 风险
- 方案 A 会连 `WoundView::UpdateSkillUI` 一起显示成 10，玩家能看见“智力被改”（可选：Prefix `UpdateSkillUI` 回填原值）。
- 方案 A 直接写字段不回算 `Skills::UpdateExpBoundaries`，升级边界经验曲线与显示值不一致；方案 B 无此问题。
- `MindwipeScript` 的 `WipeRoutine` 会写 `INT`，与“保存/恢复原值”的时机冲突——恢复逻辑必须在 wipe 之后重取原值，或开启期间周期性兜底（0.5s 轮询足够）。
- `charType == 2` 的角色 `canRead` 恒 false（原版设计），方案 A 的 INT 抬高对它无效；要连通它只能方案 B 的 `Body::get_canRead` Prefix。

---

## 4. 音响 / 指定音效

**结论：可行，且不需要“名字 → 路径”的字符串重建。** `Sound::Play` 是 **static**，自己 `new GameObject("a", typeof(AudioSource))`，不依赖 `Sound` 组件实例（`Sound` 类**没有任何字段**）。

**能否枚举可选项：能（运行时）。** 静态清单不可得（只有 20 条硬编码 `Sounds/...` 字面量），但 `Resources.LoadAll<AudioClip>("Sounds")` 可用，**并且游戏自己就是这么枚举音频的**。关键点：枚举拿到的是 `AudioClip` 对象，直接喂 `AudioClip` 重载即可，**不要**用 `clip.name` 去拼路径（`name` 对子目录内音频会丢目录前缀）。

### 入口证据

```
class Sound : MonoBehaviour      // 无字段，仅 2 个静态重载 + .ctor
public static AudioSource Play(AudioClip clip, Vector2 pos, bool twoDimensional, bool pitchShift,
                                Transform follow, float volume, float pitch, bool noReverb, bool ignoreMixer)
public static AudioSource Play(String clip,   Vector2 pos, bool twoDimensional, bool pitchShift,
                                Transform follow, float volume, float pitch, bool noReverb, bool ignoreMixer)

// String 重载：
    IL_0000: ldstr "Sounds/"
    IL_0006: String::Concat
    IL_000b: Resources::Load<AudioClip>(...)
    IL_001d: call Play(AudioClip, ...)                     // 转调另一个重载
// AudioClip 重载：
    IL_0001: op_Inequality(clip, null) → false 则 return null
    IL_000c: new GameObject("a", typeof(AudioSource))
    IL_0037: transform.position = pos
    IL_004d~005b: pitchShift ? Random.Range(pitch-0.15, pitch+0.15) : pitch
    follow 非空 → SetParent(follow)                        // 跟随移动
    twoDimensional ? spatialBlend = 0 : 1
    dopplerLevel = 0
    WorldGeneration::world 存在且 !ignoreMixer → outputAudioMixerGroup = WorldGeneration::world.soundMixerGroup
    volume / set_clip / bypassReverbZones = noReverb / PlayOneShot(clip)
    AddComponent<PlayedSound>()                            // 自带自毁组件
    return AudioSource
```

枚举可行性的直接证据（游戏自己的音频下拉框）：
```
public Void MP3Menu::UpdateList()
    IL_0014: ldstr "Sounds/music"
    IL_0019: Resources::LoadAll<AudioClip>(String)
    IL_001e: Enumerable::ToList<AudioClip>
    IL_003b~0046: clips[i].get_name() → TMP_Dropdown/OptionData   // 逐个 clip 名做下拉项
```
`calls 'Resources::LoadAll'` 全量 7 处：`CampfireAnimation::Start`、`ConsoleScript::RegisterSpawnEntities`、`ConsoleScript::RegisterPlayerDetails`、`LiquidAffect::Start`、`MoodleManager::Awake`、`MP3Menu::UpdateList`、`WorldGeneration::Awake`。其中 `ConsoleScript::RegisterSpawnEntities` 的 `IL_001f: Resources::LoadAll<GameObject>("")` 证明 root 级 `LoadAll` 在本工程可用（结果名灌进控制台补全 `Command::argAutofill`）。

静态字面量（`str '^Sounds/'` TOTAL=20）**不完整**，只能当抽样：`Sounds/slide`、`Sounds/`（`CrystalBehaviour::AddEffectAudio` 拼接）、`Sounds/Splash/Big|Medium|Small`、`Sounds/music`、`Sounds/music/THETUTORIAL`、`Sounds/pant`、`Sounds/warningLoop`、`Sounds/music/whathaveidone`、`Sounds/footstep/`（`WorldGeneration::Awake`）、`Sounds/biopod`、`Sounds/music/freedom`、`Sounds/music/endlabdrone`、`Sounds/music/surfacebreachA|B`。

### 推荐接入点
```
// 一次性枚举（缓存到模组侧 List<AudioClip>，不要每帧 LoadAll）
AudioClip[] all = Resources.LoadAll<AudioClip>("Sounds");
// 播放：音频对象直接给 AudioClip 重载，绕开路径重建
Sound.Play(clip, transform.position, true, false, null, 1f, 1f, false, false);
```
- `twoDimensional = true` 给音响（无距离衰减）；`follow = 玩家 transform` 可让声音跟人走；`pitchShift = false` 保证音高不变。
- GUI：`EnumSetting`（`clip.name` 列表，可用子目录前缀做分组）→ `ActionSetting`（播放）。可枚举，**不需要搜索框**；音效过多时再加 `TextSetting` 过滤，属体验优化。
- 若实测 `LoadAll("Sounds")` 不递归到子目录（**需实机验证**），改为逐个 `LoadAll("Sounds/music")` / `LoadAll("Sounds/Splash")` / `LoadAll("Sounds/footstep")` 合并去重。

### 风险
- **`clip.name` 不是路径**：`Sounds/music/THETUTORIAL` 的 `clip.name` 只有 `THETUTORIAL`，用 `Sound.Play(name)` 会去找 `Sounds/THETUTORIAL` 而落空（返回 null，不抛异常）→ 必须用 `AudioClip` 重载。
- `Resources.LoadAll` 会把全部音频载入内存（音效总数未知，**需实机验证**内存影响）；只在冷启动或开关打开时调一次，绝不按键重复调用。
- 音效若在 Addressables/AssetBundle 而非 `Resources`，`LoadAll` 拿不到；`MP3Menu::UpdateList` 用同一调用能出列表即证明在 `Resources` 里（IL 已证实）。
- `Sound::Play` 的 `follow` 传已销毁对象会让 `SetParent` 抛异常，传 `null` 最稳。

---

## 5. 切换游戏语言

**结论：可行，但切换动作 = `SceneManager.LoadScene(当前场景名)`，即整场景重载。** 这是游戏自己的实现，不是模组副作用。

**能否枚举可选项：能（双通道）。** 运行时 `Locale.GetAllLanguages()`，每条 `MiniLang.reference` 就是 `ChangeLanguage` 的入参；磁盘上 `CasualtiesUnknown_Data\Lang\` 实测 4 个文件：`EN.json`、`zh-CN.json`、`维基中文v1.9.4.json`、`zh-GT0.5.3beta.json`。

### 入口证据

```
public static Void Locale::ChangeLanguage(String str)
    IL_0001: stsfld Locale::currentLangName = str
    IL_0006: ldstr "locale" → IL_000b: PlayerPrefs::SetString("locale", str)
    IL_0011: ldnull → stsfld Language Locale::currentLang
    IL_0017: SceneManager::GetActiveScene → stloc.0 → IL_001f: Scene::get_name
    IL_0024: SceneManager::LoadScene(name)          // 整场景重载

public static List`1 Locale::GetAllLanguages()
    IL_0000: Application::get_version → stloc.0
    IL_000c: Application::get_dataPath + "/Lang/" + "*.json" → Directory::EnumerateFiles
    IL_0037: File::ReadAllText → IL_003d: JsonConvert::DeserializeObject<Language>
    IL_0045: Path::GetFileNameWithoutExtension → stloc.s V_5 (filename)
    IL_0056~00c5: MiniLang.name = Language.name + " (" + filename + ")"（版本不等时追加 "<color=red> (Outdated! ver->cur)"）
    IL_00d3: MiniLang.description = Language.description
    IL_00e1: stfld MiniLang::reference = filename         // ← ChangeLanguage 的入参
    IL_00f1~0124: 解析失败 → MiniLang.name="<color=red>Invalid!"，reference="error"
```

```
class Language { public string name, description, version;
                 public Dictionary<string,string> main, buildings, moodles, other, pauseQuotes;
                 public Dictionary<string,string>[] character;      // 按 charType 索引
                 public List<string>[] notes;  public List<...> pdaNotes; }
```

游戏自己的 UI 就是这么做的（可直接抄）：
```
calls 'Locale::'  →  SettingsMenu::SelectTab                            -> Locale::GetAllLanguages
                     SettingsMenu/<>c__DisplayClass9_4::<SelectTab>b__5  -> Locale::ChangeLanguage
```

### 推荐接入点
```
List<MiniLang> langs = Locale.GetAllLanguages();       // 取 .name 做显示，.reference 做入参
Locale.ChangeLanguage(lang.reference);                  // 内部写 PlayerPrefs("locale") + 重载场景
```
- GUI：`EnumSetting`（`MiniLang.name` 列表）→ `ActionSetting`（应用）。可枚举，**不需要搜索框**。
- 打开设置页时调一次 `GetAllLanguages()` 缓存（它要走 4 次 `File.ReadAllText` + Newtonsoft 反序列化，不要每帧或每键调用）。
- 过滤 `MiniLang.reference == "error"` 与空串（原版靠 `error` 标记坏文件）。

### 风险
- **整场景重载**：`SceneManager.LoadScene(当前场景)` 销毁一切非 `DontDestroyOnLoad` 对象。模组世界态（刷出的物品、ESP 缓存、面板状态）全部丢失；`EntityCache` 依赖的 `WorldGeneration::RegenerateWorld` postfix 在重载路径上是否触发**需实机验证**，保险做法是应用语言后立刻 `EntityCache` 失效 + 重取 `PlayerCamera.main`。
- BepInEx 插件实例不受影响（它不在场景里），但任何缓存了 `Item` / `Body` / `Transform` 引用的模组字段都变成已销毁对象，重载后必须全部重取。
- 语言文件与游戏版本绑定：`version` 不等于 `Application.version` 时原版标 Outdated 但仍可切换，该文件中缺失的键无法预判（静态只能对比 4 个 json 的键集，未做）；缺键时 `Locale::GetItem` / `GetOther` 的回退行为**需实机验证**。
- `ChangeLanguage` 把 `Locale::currentLang` 置 null，靠重载后的 `LoadLanguage()` 懒加载；模组若在重载前调 `Locale::Get*` 会触发一次多余文件读取（不崩，但重复 IO）。

---

## 关键命令（可复现）

```powershell
$A = 'C:\Users\Administrator\Documents\DSH\Casualties_Unknown\Tools\AsmScan\bin\Release\net8.0\AsmScan.exe'
& $A il   'Utils::Create' 2000                       # 1: Create 两个重载
& $A il   'ItemLootPool::InitializePool' 2000        # 1: pool 由 GlobalItems 的 Key 构成
& $A il   'ItemLootPool::AllItemsFromPool' 2000
& $A il   'ConsoleScript::<RegisterAllCommands>b__51_4' 300    # 1: spawn 命令完整参考实现
& $A il   'ConsoleScript::<RegisterAllCommands>b__51_5' 300    # 1: pool 字符串原样喂 Create（决定性）
& $A il   'Item::SetupItems' 200000                  # 1: 243 个 ItemInfo.ctor（脚本见下）
& $A il   'Item::get_fullName' 2000                  # 2: 名字三来源
& $A il   'Locale::GetCharacter' 200                # 2: 台词不是名字
& $A types 'Character|Animal'                        # 2: TOTAL=0
& $A il   'Recognition::get_recognizable' 200        # 3: min <= INT
& $A il   'Recipe::get_visible' 400                  # 3: INT >= Recipe::INT - 3
& $A il   'Body::get_canRead' 400                    # 3: INT > 4
& $A il   'LockpingMinigame::Start' 700              # 3: pickLevel = INT-10
& $A il   'Openable::OnUse' 500                      # 3: INT<10 工具置空（局部变量）
& $A fld  'ItemInfo::rec'                            # 3: 8 处读写点
& $A fld  'Skills::INT'                              # 3: 25 处读写点
& $A il   'Sound::Play' 2000                         # 4: 两个重载 + GameObject 创建
& $A il   'MP3Menu::UpdateList' 2000                 # 4: LoadAll<AudioClip> 枚举先例
& $A calls 'Resources::LoadAll'                      # 4: 全量 7 处调用者
& $A str  '^Sounds/'                                 # 4: 静态字面量 20 条（不完整）
& $A il   'Locale::ChangeLanguage' 200               # 5: PlayerPrefs + 场景重载
& $A il   'Locale::GetAllLanguages' 400              # 5: MiniLang.reference = 文件名
& $A calls 'Locale::'                                # 5: SettingsMenu 就是原版先例
Get-ChildItem 'D:\SteamLibrary\steamapps\common\Casualties Unknown\CasualtiesUnknown_Data\Lang'   # 5: 实测 4 个语言文件
```

243 个物品 id 的提取（PowerShell，与第 1 节数字一致）：
```powershell
$out = & $A il 'Item::SetupItems' 200000
$prev = ''; $keys = @(); $cats = @(); $n = 0
foreach ($line in $out) {
  if ($line -match 'newobj System[.]Void ItemInfo::[.]ctor') { $n++; if ($prev -match 'ldstr "(.*)"$') { $keys += $matches[1] } }
  if ($line -match 'stfld System[.]String ItemInfo::category') { if ($prev -match 'ldstr "(.*)"$') { $cats += $matches[1] } }
  $prev = $line
}
"INFO_CTOR_COUNT=$n"                                   # 243
"CATS_DISTINCT=" + (($cats | Select-Object -Unique) -join '|')
$keys -join ','
```

## 未定论 / 需实机验证（明确列出，不猜）
1. `Resources.LoadAll<AudioClip>("Sounds")` 是否递归到全部子目录（`MP3Menu` 只证了 `"Sounds/music"` 这一层）——若否，按已知子目录合并去重。
2. `LockpingMinigame::pickLevel` 的数值语义（`INT - 10` 的方向性已知，但“多少算满精度”未验证）。
3. `Resources.LoadAll` 全部音效的内存占用（音效总数静态不可枚举）。
4. 场景重载路径上 `WorldGeneration::RegenerateWorld` 是否触发（决定 `EntityCache` 能否自愈，或必须手动失效）。
5. 缺键时 `Locale::GetItem` / `GetOther` 的回退行为（Outdated 语言文件的实际表现）。
