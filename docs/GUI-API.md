# Live 模组 GUI 契约（已冻结）

架构分工：ModuleBase + ModuleManager + 一个手绘 IMGUI 的 ClickGUI 管理器（据 `CheaterMod/` 的分工整理，但该参考目录已不在仓库里；现行实现即 `Core/ModuleBase.cs`、`Core/ModuleManager.cs`、`GUI/ClickGuiManager.cs`）。
视觉与交互来自 `Wurst7/src/main/java/net/wurstclient/clickgui/`：
每个分类一个可拖拽窗口，标题栏=强调色，模块列表=行，悬停展开设置，右上角钥匙/箭头等图标。

## 已有、不要改的文件（Lead 所有）

| 文件 | 作用 |
| --- | --- |
| `Plugin.cs` | BepInPlugin 入口；Update 调 `ClickGui.HandleInput()` + 模块键位/更新；OnGUI 最后调 `ClickGui.Render()` |
| `Core/ModuleBase.cs` | 模块基类：Name / DisplayName / Description / Category / Bind / Settings / OnEnable / OnDisable / OnUpdate / OnGui |
| `Core/Settings.cs` | 抽象基类 `Setting` + **7 种**具体类型：BoolSetting / SliderSetting / EnumSetting / TextSetting / ActionSetting / KeybindSetting / ColorSetting（`Settings.cs:36/56/99/144/169/196/251`）。都继承 `Setting` 的 `Changed` 事件与 Serialize/Deserialize；`ActionSetting` 是一次性按钮（`Persistent => false`，Serialize 返回空串，`Settings.cs:169-193`） |
| `Core/ModuleCategory.cs` | Combat / Player / Movement / Render / World / Misc，`All` 有序 |
| `Core/ModuleManager.cs` | 注册、StateChanged 事件、SetEnabled/Toggle、HandleKeybinds、UpdateAll、GuiAll、GetCategory |
| `Core/L.cs` | `L.T("中文", "English")` 本地化 |
| `GUI/Theme.cs` | 颜色与尺寸常量（Wurst 配色），`Scale` 缩放 |
| `Modules/ModuleRegistry.cs` | 反射自动注册 Modules/ 下的模块 |

## 必须实现的对外契约

```csharp
namespace Live.GUI {
  public sealed class ClickGuiManager {
    public ClickGuiManager(ModuleManager modules, BepInEx.Configuration.ConfigFile config);
    public bool Visible { get; }
    public bool CapturingKey { get; }   // true 时 Plugin 不再派发模块快捷键
    public void Toggle();
    public void HandleInput();  // 每帧：R-SHIFT 开关、光标解锁、键位捕获、拖拽、滚轮
    public void Render();       // OnGUI：绘制所有窗口（必须最顶层，最后绘制）
    public void LoadState();    // 从 ConfigFile 恢复窗口位置/大小/折叠状态
    public void SaveState();    // 写回 ConfigFile
  }
}
namespace Live.Utils {
  public static class Notifications {
    public static void Show(string text, bool enabled);
    public static void Draw();
  }
}
namespace Live.Core {
  public sealed class ConfigStore {
    public ConfigStore(BepInEx.Configuration.ConfigFile config, ModuleManager modules);
    public void LoadAll();
    public void SaveAll();
  }
}
```

## 交互规格（Wurst 行为）

- **开关键**：`RightShift`，可在 GUI 内改绑（`CapturingKey` 期间吞掉输入）。
- **光标**：GUI 打开期间 `Cursor.lockState = CursorLockMode.None; Cursor.visible = true;`，关闭时还原进入前的值（`ClickGuiManager.cs:894-903`；旧注释引的 `CheaterMod/Plugin.cs:165` 已 0 命中）。
- **窗口**：每个 `ModuleCategory` 一个窗口，`width = Theme.WindowWidth`；标题栏高 `Theme.TitleBarHeight`，可拖动、可折叠（点击标题栏箭头）、位置限制在屏幕内。
- **模块行**：行高 `Theme.RowHeight`；未启用文字=Theme.Text，启用=Theme.Enabled 且行底=Theme.Enabled@0.25；鼠标悬停浅色高亮；右键/左键点击行切换开关。
- **设置面板**：悬停行右侧出现 ⚙/箭头，点击展开该模块的设置（Wurst 的 `Popup`）：BoolSetting=开关、SliderSetting=滑条、EnumSetting=下拉、TextSetting=输入框、ActionSetting=整行按钮（点一次执行一次，不持久化）、KeybindSetting=点击后捕获按键、ColorSetting=色块（默认只显示色块与十六进制，点色块才展开 R/G/B 三条滑条，点别处自动收起，同一时刻只允许一个展开）。渲染分支见 `Live/GUI/SettingsPopup.cs:118-129`。改值即通过 `Setting.Changed` 触发保存。

- **界面语言**：`LiveGUI/Language`（0=中文，1=English，首次运行跟随系统语言）。启动时由 `Plugin.Awake` 在模块构造之前读入 `L.Language`；运行期在「界面设置」里切换对绘制时解析的文案立即生效，模块设置项标签要重启游戏。

- **悬停说明**：模块行悬停 0.35s 后在光标旁弹出说明气泡（`Live/GUI/ModuleTooltips.cs`），文案表在 `ModuleTooltipText.cs`（键 = 模块 internal Name，中/英两条），缺条目回落模块 Description。

- **ESC**：不在键位捕获、也不在文本编辑时，按 ESC 关闭 ClickGUI（与开关键等价）；捕获态 ESC 仍是取消/解绑，编辑态 ESC 仍是丢弃缓冲。

- **界面设置窗口**：缩放 / 不透明度 / 强调色 / 滚轮反转 / 界面语言 / 「非游戏界面隐藏 HUD」（写 `HudLayer.HideOutsideGame`，HUD 元素用它配合 `HudLayer.InGame` 决定是否绘制）/ 重置窗口位置 / 全部折叠 / 全部展开。
- **图标**：全部用 IMGUI 手绘（`Texture2D` 纯色 + `GUI.Label`/`GUI.DrawTexture`），不加载外部资源。
- **字体**：中文必须可显示 —— 用 `Font.CreateDynamicFontFromOSFont(new[]{"Microsoft YaHei UI","Microsoft YaHei","SimHei","Segoe UI"}, size)` 创建 GUIStyle，不要依赖 GUI.skin 默认字体。
- **禁止**：`UnityEngine.UI`、任何新第三方依赖、Resources 资源包。只能引用 BepInEx + UnityEngine 程序集。

## 硬约束：`Setting` 会被游戏的同名类型遮蔽（已实测）

游戏的 `Assembly-CSharp.dll` 在**全局命名空间**里声明了 `Setting` 类型。C# 名称查找先走到全局命名空间，
再到 `using` 指令，所以在 `Live/GUI/**`、`Live/Modules/**` 里裸写 `Setting` 会解析到**游戏的那个类型**，
表现为一堆 `CS1061: "Setting" 未包含 "Key" 的定义`。

已验证的两种写法：

```csharp
// 1) 全限定（当前 GUI 层采用）
if (setting is Live.Core.BoolSetting) { ... }

// 2) 或用文件级别名，推荐给后续新增的模块/GUI 文件
using CreateSetting = Live.Core.Setting;
using BoolSetting  = Live.Core.BoolSetting;   // BoolSetting 等具体类型不冲突，可省略
```

`BoolSetting` / `SliderSetting` / `EnumSetting` / `TextSetting` / `ActionSetting` / `KeybindSetting` / `ColorSetting` 均不冲突，
只有基类 `Setting` 需要处理。

## 验证

```bash
cd Live && dotnet build -c Release --nologo
```
必须 0 error。`-p:GameFolder="..."` 可覆盖游戏路径；`-p:Deploy=true` 会复制到 BepInEx/plugins/Live/。
