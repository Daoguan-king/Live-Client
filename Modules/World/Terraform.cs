using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Misc;
using Live.Modules.World.Path;
using Live.Patches;
using Live.Utils;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.World
{
    /// <summary>
    /// 创世神（Terraform）：更高级的小木斧 —— 在当前视角下自由编辑地形。
    ///
    /// 世界侧取证（AsmScan il，2026-12-15 版 Assembly-CSharp.dll）：
    ///   · WorldGeneration::SetBlock(Vector2Int, UInt16) 只做两件事：
    ///       worldBlocks.Set(clamp(pos, 0..width-1 / 0..height-1), block) → UpdateChunkClosest(原始 pos)；
    ///     不触发掉落、不掉物品、不播声音、不改光照、不写盘、没有任何距离限制。
    ///   · UpdateChunkClosest(pos) = UpdateChunk(pos / CHUNKSIZE)；UpdateChunk 对整块 chunk 的
    ///     CHUNKSIZE×CHUNKSIZE（CHUNKSIZE = 64，来自 WorldGeneration::.cctor ldc.i4.s 64）重新 Tilemap.SetTile，
    ///     然后 Invoke ChunkUpdated[chunk]。
    ///     ⇒ 每调一次 SetBlock 就重写 4096 个瓦片。批量改格时必须自己合并：
    ///       内点用 SetBlockNoUpdate 写 worldBlocks（clamp 到 [0, width-2] / [0, height-2]），
    ///       边界列/行（x == width-1 或 y == height-1）退回 SetBlock，最后每个脏 chunk 只调一次 UpdateChunk。
    ///   · SetBlock 的 UpdateChunkClosest 用的是原始 pos（不是 clamp 后的），越界 pos 会让 chunks[,] 越界 —— 
    ///     所以本模块写盘前一律先钳到世界范围内。
    ///   · UpdateChunk 用 tiles[worldBlocks.Get(...)] 取瓦片；tiles 长度不足会抛异常 ⇒ 写前用
    ///     WorldGeneration::GetBlockInfo(id) != null（0..42）与 tiles.Length 双重校验。
    ///   · 碰撞：每个 chunk 的 GameObject 在 InstantiateWorld 里同时挂了 TilemapCollider2D + CompositeCollider2D；
    ///     Tilemap.SetTile 后由 Unity 自己的瓦片碰撞体刷新，不需要额外调用（游戏里也没有 flush 调用）。
    ///   · 存档：SaveInfo / SaveSystem 只存角色、物品、biomeDepth、cHeight/cAge/cId/cVer 等种子参数，
    ///     worldBlocks 不在存档里（读档/换层由种子重生成）⇒ 地形编辑不随存档保存，也无法在边界内补存。
    ///   · 坐标：WorldToBlockPos(Vector2) = (int)(pos + halfWidth/Height)，BlockToWorldPos 是格心；
    ///     与 GamePathWorld.CellOf / 游戏自己的 PlayerCamera::HandleBlockHover 完全同源（后者就是
    ///     Camera.main.ScreenToWorldPoint(Input.mousePosition) → world.WorldToBlockPos）。
    ///   · 相机：Fov 每帧写 Camera.main.orthographicSize（60–140°，size = base * tan(angle/2)/tan(30°)），
    ///     并挂在 PlayerCamera.LateUpdate 的 postfix 上。本模块每次换算都现读 Camera.main.ScreenToWorldPoint /
    ///     WorldProject 投影，不缓存相机尺寸，因此 Fov 放大/缩小后鼠标落点与屏幕预览始终一致。
    ///
    /// 输入门禁：只在游戏内（HudLayer.InGame：世界存在、非生成中、未暂停、有玩家）；
    /// ClickGui 打开、HudLayer.WantsInput（本面板或别的 HUD 面板）、GameInputBlocker.Blocked 时一律不画；
    /// 指针悬停在游戏自己的 UI 上（UIUtil.IsPointerOverUIElement）、小游戏或液体转移进行中也不画。
    /// 滚动历史/重做：Ctrl+Z 撤销、Ctrl+Y（或 Ctrl+Shift+Z）重做；单笔最多 16384 格，历史最多 16 笔。
    /// 每帧最多应用 N 格（设置项 max_cells，默认 128），其余进队列逐帧排空，不丢笔画。
    ///
    /// 游戏鼠标动作抑制（TerraformInputGate.cs，AsmScan il 取证）：
    ///   · 左键默认键位 "attack" = KeyCode.Mouse0（Settings::DefaultSettings IL_0d43-0d53 ldc.i4 323），
    ///     唯一处理入口 PlayerCamera::HandleAttacks（只有 PlayerCamera::HandleInput IL_0581 一个调用点），
    ///     其全部逻辑就是 attack 键 → Body::UseItemInHand()（未持物时 UseItemInHand→DoUnarmedAttack→Body::Attack；
    ///     持武器时物品行为→Body::Attack；也有放方块/使用/自动连击分支）。
    ///   · 右键默认键位 "iteminteract" = KeyCode.Mouse1（IL_0d90-0d9b ldc.i4 324），
    ///     唯一处理入口 PlayerCamera::HandleDragging（只有 PlayerCamera::Update IL_0067 一个调用点）：
    ///     GetKeyDown→HandleStartDragging（→TryPickupFromUI/TryPickupFromWorld），GetKeyUp→HandleReleaseDragging
    ///     （→TryPerformUIActions/TryPerformWorldActions 丢弃/入箱），每帧 HandleWhileDragging。
    ///   · PlayerCamera::HandleInput 还负责把 WASD/空格/throw 等键盘写进 Body.moveDir（IL_0273-0512），**不拦**；
    ///     只在绘制按键按住、指针在世界内且不在 UI 上、本模块没有面板/输入闩时，用 Prefix 跳过上述两个方法。
    ///     HandleInput 里的 iteminteract 仅用于 craftingPanel 开着时切界面（IL_0168-018c）。
    ///   与现有补丁的关系：MeleeRange/MeleeSpeed/SuperMiner 挂 Body.Attack、NoPlaceLimit 挂 Body.UseItemInHand；
    ///   本门禁挂在它们上游的 PlayerCamera 两个方法上，条件不满足一律放行，不与之争用同一方法。
    ///
    /// 寻路缓存：GamePathWorld.DropAround(cx, cy) 的入参是**格坐标**（GamePathWorld.cs:158 按 x±2 / y-8..y+2
    /// 逐格 Remove），每格实际写入后（含撤销/重做）调用一次。
    ///
    /// 液体绘制（FluidManager，AsmScan il/members 取证）：
    ///   · FluidManager.fluid 是 Byte[width, height]，[x, y]；0 = 空（不是水，FluidManager::Empty 要求 fluid==0；
    ///     RenderFluids 对 0 直接跳过），1..7 = water / lumalgae / oil / sap / dirtywater / magma / redsludge
    ///     （FluidManager::LiquidName 按 id-1 查 water/lumalgae/oil/sap/dirtywater/magma/redsludge 本地化键）。
    ///   · 写入只走 FluidManager.SetLiquid(x, y, type)（public；内部按 WorldGeneration.world 宽高 clamp 后 fluid.Set），
    ///     不调 WorldGeneration.SetBlock、不刷 chunk、不动方块数组；右键擦除 = SetLiquid(x, y, 0)。
    ///   · RenderFluids 用 LiquidParticlePrefabs[fluid[x,y]-1] 直接索引（只渲染 SimulationRange 里的玩家 ±64 列窗口）
    ///     ⇒ 写前校验 prefabs.Count >= id，否则游戏 Update 里会 IndexOutOfRange。
    ///   · 模拟：FluidManager.FixedUpdate 每物理帧调 SimulationStep()，滚动窗口内非 0 液体会下落/侧向扩散/贴底清零。
    ///     设置项 freeze_fluid 勾选后由 TerraformFluidGate.cs 的 Harmony Prefix 跳过 SimulationStep（渲染照常）。
    ///   · 撤销：TerraformStroke.FluidEdits 记 (x, y, Old, New byte)，ApplyHistory 入 _pending 队列按每帧预算回放（M14，与正向同一条路）；方块/液体各记各的。
    ///
    /// 预览（OnGui，仅 Repaint）：BuildPreviewRuns 把 _previewCells 展开成填充行段 + 外边界单位边，
    /// DrawPreviewRuns/DrawEdgeRuns 按 (行/列, 侧, 连续坐标) 排序合并成直线段再投影绘制；
    /// 每次绘制都用当前 Camera.main 经 WorldProject.TryProject 投影（不缓存 orthoSize），Fov 改后自动对齐。
    /// </summary>
    public sealed class Terraform : ModuleBase
    {
        internal const int UndoLimit = 16;
        internal const int MaxStrokeCells = 16384;
        internal const int MinBrushSize = 1;
        internal const int MaxBrushSize = 16;
        internal const float MinBudget = 16f;
        internal const float MaxBudget = 2048f;
        private const int PreviewLimit = MaxStrokeCells;

        /// <summary>当前启用的模块实例（窗口 / 重生成补丁用；语言重建后指向新实例）。</summary>
        internal static Terraform Instance;

        private readonly SliderSetting _size;
        private readonly EnumSetting _shape;
        private readonly EnumSetting _mode;
        private readonly SliderSetting _budget;
        private readonly BoolSetting _freezeFluid;
        private readonly KeybindSetting _windowKey;
        private bool _windowKeyConflictLogged;

        internal const int MinLiquidId = 1;
        internal const int MaxLiquidId = 7;

        // ── 当前选中的方块 id（默认 1 轻质岩；0 = 空气，可用于手动选空气）──
        private int _blockId = 1;

        // ── 绘制对象：方块 或 液体（FluidManager.fluid[x,y]，0 = 空，1..7 = 液体 id）──
        private bool _liquidMode;
        private int _liquidId = 1;

        // ── 世界身份 ──
        private WorldGeneration _world;

        // ── 交互状态 ──
        private bool _dragging;
        private int _activeButton;
        private ushort _activeBlock;
        private bool _activeLiquid;
        private Vector2Int _anchor;
        private Vector2Int _shapeCursor;
        private Vector2Int _lastBrushCell;
        private bool _hasLastBrushCell;
        private bool _strokeClosing;
        private bool _limitNotified;
        private bool _hoverValid;
        private Vector2Int _hoverCell;
        private int _width;
        private int _height;

        // ── 待应用的格子队列（每帧按预算排空）──
        private struct PendingCell
        {
            internal int X;
            internal int Y;
            internal ushort Block;   // 方块 id，或液体 id（Liquid == true 时）
            internal bool Liquid;    // true = 写 FluidManager.fluid，false = 写 worldBlocks
            internal bool Record;    // true = 排空时记进当前笔画（正向绘制）；false = 撤销/重做回放，不记新笔
        }

        // 预览轮廓/填充的合并线段（OnGui 用，复用避免每帧分配）。
        private struct PreviewEdge
        {
            internal int Fixed;   // 水平边 = 行 y；垂直边 = 列 x；填充段 = 行 y
            internal int Side;    // 0 = min 侧（下边 / 左边），1 = max 侧（上边 / 右边）
            internal int Pos;     // 水平边的 x / 垂直边的 y / 填充段的 x
        }

        private readonly Queue<PendingCell> _pending = new Queue<PendingCell>();
        private readonly List<PendingCell> _shapeCells = new List<PendingCell>();
        private readonly HashSet<long> _shapeSeen = new HashSet<long>();
        private readonly HashSet<long> _dirtyChunks = new HashSet<long>();
        private TerraformStroke _stroke;

        // ── 历史（最近 N 笔）──
        private readonly List<TerraformStroke> _undo = new List<TerraformStroke>();
        private readonly List<TerraformStroke> _redo = new List<TerraformStroke>();

        // ── 预览（OnGui，Repaint 阶段）──
        private readonly List<Vector2Int> _previewCells = new List<Vector2Int>();
        private readonly HashSet<long> _previewSet = new HashSet<long>();
        private readonly List<Vector2Int> _scratch = new List<Vector2Int>();
        private readonly List<Vector2Int> _points = new List<Vector2Int>();
        private readonly List<PreviewEdge> _hEdges = new List<PreviewEdge>();
        private readonly List<PreviewEdge> _vEdges = new List<PreviewEdge>();
        private readonly List<PreviewEdge> _fillRuns = new List<PreviewEdge>();
        private static readonly Comparison<PreviewEdge> EdgeOrder = ComparePreviewEdge;
        private static readonly Comparison<PreviewEdge> FillOrder = ComparePreviewFill;

        public Terraform()
        {
            Instance = this;
            Add(new ActionSetting("open", () => L.K("terraform_open"), () => TerraformWindow.Instance.Toggle()));
            _windowKey = Add(new KeybindSetting("window_key", L.K("terraform_window_key"), KeyCode.None));
            _size = Add(new SliderSetting("brush_size", L.K("terraform_brush_size"), 2.0, MinBrushSize, MaxBrushSize, 0));
            _shape = Add(new EnumSetting("shape", L.K("terraform_shape"),
                new[] { L.K("terraform_shape_circle"), L.K("terraform_shape_square") }));
            _mode = Add(new EnumSetting("mode", L.K("terraform_mode"),
                new[] { L.K("terraform_mode_brush"), L.K("terraform_mode_line"), L.K("terraform_mode_rect") }));
            _budget = Add(new SliderSetting("max_cells", L.K("terraform_max_cells"), 128.0, MinBudget, MaxBudget, 0));
            _freezeFluid = Add(new BoolSetting("freeze_fluid", L.K("terraform_freeze_fluid"), false));
        }

        public override string Name => "Terraform";

        public override string DisplayName => L.K("terraform");

        public override string Description => L.K("tooltip_terraform");

        public override ModuleCategory Category => ModuleCategory.World;

        // ───────────────────────── 窗口读写的状态 ─────────────────────────

        internal int BlockId => _blockId;

        internal int BrushSize => Mathf.Clamp((int)_size.ValueF, MinBrushSize, MaxBrushSize);

        internal int Budget => Mathf.Clamp((int)_budget.ValueF, (int)MinBudget, (int)MaxBudget);

        internal int ShapeIndex => _shape.Index == 1 ? 1 : 0;

        internal TerraformMode Mode
        {
            get
            {
                int i = _mode.Index;
                if (i == 1) return TerraformMode.Line;
                if (i == 2) return TerraformMode.Rect;
                return TerraformMode.Brush;
            }
        }

        internal bool SquareShape => ShapeIndex == 1;

        internal int UndoCount => _undo.Count;

        internal int RedoCount => _redo.Count;

        internal void SetBlockId(int id)
        {
            if (id < 0 || id > BlockTable.MaxId || !BlockTable.Has(id)) return;
            _blockId = id;
        }

        internal void SetBrushSize(int size)
        {
            _size.Value = Mathf.Clamp(size, MinBrushSize, MaxBrushSize);
        }

        internal void SetShape(int index)
        {
            _shape.Index = index == 1 ? 1 : 0;
        }

        internal void SetMode(int index)
        {
            _mode.Index = Mathf.Clamp(index, 0, 2);
        }

        // ───────────────────────── 液体状态 / 名称 / 颜色 ─────────────────────────

        internal bool LiquidMode => _liquidMode;

        internal int LiquidId => _liquidId;

        internal void SetLiquidMode(bool liquid)
        {
            _liquidMode = liquid;
        }

        internal void SetLiquidId(int id)
        {
            if (id < MinLiquidId || id > MaxLiquidId) return;
            _liquidId = id;
        }

        internal string SelectedName()
        {
            if (_liquidMode) return LiquidName(_liquidId);
            return BlockTable.Label(_blockId) + "  #" + _blockId;
        }

        /// <summary>液体 id → 游戏 Locale::GetOther 的键。照抄 FluidManager::LiquidName 的 switch（id-1 → 7 路）。</summary>
        internal static string LiquidKey(int id)
        {
            switch (id)
            {
                case 1: return "water";
                case 2: return "lumalgae";
                case 3: return "oil";
                case 4: return "sap";
                case 5: return "dirtywater";
                case 6: return "magma";
                case 7: return "redsludge";
                default: return null;
            }
        }

        /// <summary>
        /// 液体名：按界面语言 L.Language 取内置中/英文名（与游戏 other.&lt;key&gt; 的 zh-CN / EN 译文一致），
        /// 切界面语言立即生效；不再读游戏 Locale.GetOther（它只跟游戏语言，要重载场景才变）。
        /// </summary>
        internal static string LiquidName(int id)
        {
            switch (id)
            {
                case 1: return L.T("水", "Water");
                case 2: return L.T("荧光藻", "Lumalgae");
                case 3: return L.T("原油", "Oil");
                case 4: return L.T("树汁", "Tree sap");
                case 5: return L.T("污水", "Dirty water");
                case 6: return L.T("岩浆", "Magma");
                case 7: return L.T("猩红垢泥", "Red sludge");
                default: return "#" + id;
            }
        }

        /// <summary>
        /// 液体颜色：FluidManager.liquidColors 是按 fluid 值直接索引的（LiquidColor IL：GetLiquid → ldelem.any），
        /// 0 = 空位，1..7 = 液体。数组缺失/越界/异常时回退强调色。返回值 alpha 固定 1。
        /// </summary>
        internal static Color LiquidColor(int id)
        {
            try
            {
                FluidManager fluids = FluidManager.main;
                if (fluids != null && fluids.liquidColors != null && id >= 0 && id < fluids.liquidColors.Length)
                {
                    Color c = fluids.liquidColors[id];
                    c.a = 1f;
                    return c;
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.LiquidColor", e);
            }
            return Theme.Accent;
        }

        /// <summary>液体模拟门禁（TerraformFluidGate.cs 调用）：勾选「凝固液体模拟」且模块启用、游戏内时跳过 SimulationStep。</summary>
        internal static bool ShouldFreezeFluids()
        {
            try
            {
                Terraform instance = Instance;
                if (instance == null || !instance.Enabled || !instance._freezeFluid.Value) return false;
                if (!HudLayer.InGame) return false;
                return FluidManager.main != null;
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.FreezeCheck", e);
                return false;
            }
        }

        // ───────────────────────── 生命周期 ─────────────────────────

        public override void OnEnable()
        {
            Instance = this;
            if (!ReferenceEquals(WorldGeneration.world, _world))
            {
                _world = WorldGeneration.world;
                ClearHistory();
                DropPending();
            }
            _dragging = false;
            _hasLastBrushCell = false;
            _hoverValid = false;
        }

        public override void OnDisable()
        {
            try { TerraformWindow.Instance.Close(); }
            catch (Exception e) { WorldLog.Once("Terraform.CloseWindow", e); }

            try
            {
                FinishStroke();
                DropPending();
                _dragging = false;
                _hasLastBrushCell = false;
                _hoverValid = false;
                _world = null;
            }
            catch (Exception e) { WorldLog.Once("Terraform.Disable", e); }

            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        /// <summary>WorldGeneration.RegenerateWorld 的 postfix 调用：旧世界的地形与坐标全部作废。</summary>
        internal static void HandleWorldRegenerated()
        {
            Terraform instance = Instance;
            if (instance == null) return;
            instance.ClearHistory();
            instance.DropPending();
            instance._dragging = false;
            instance._hasLastBrushCell = false;
            instance._hoverValid = false;
        }

        // ───────────────────────── 每帧主流程 ─────────────────────────

        public override void OnUpdate()
        {
            // 窗口热键最先轮询：窗口没开、世界未就绪时也要能打开；模块禁用时 OnUpdate 不被调用，天然只在启用时生效。
            TickWindowHotkey();
            try
            {
                WorldGeneration world = WorldGeneration.world;
                if (!ReferenceEquals(world, _world))
                {
                    _world = world;
                    ClearHistory();
                    DropPending();
                    _hoverValid = false;
                }

                if (!HudLayer.InGame || world == null)
                {
                    CancelDrag();
                    _hoverValid = false;
                    return;
                }

                int width = (int)world.width;
                int height = (int)world.height;
                if (width < 2 || height < 2) return;
                if (TilesLength(world) == 0) return;
                _width = width;
                _height = height;

                BlockTable.Refresh();

                if (IsGameSideBusy())
                {
                    CancelDrag();
                    _hoverValid = false;
                    DrainPending(world);
                    return;
                }

                bool windowOpen = TerraformWindow.Instance.IsOpen;
                bool guiBlocking = IsGuiBlocking();

                if (windowOpen)
                {
                    // 面板打开时（输入闩在面板手里）仍然允许 Ctrl+Z / Ctrl+Y，但不画世界。
                    if (!IsClickGuiVisible()) HandleHistoryKeys();
                    CancelDrag();
                    DrainPending(world);
                    return;
                }

                if (guiBlocking)
                {
                    CancelDrag();
                    DrainPending(world);
                    return;
                }

                HandleHistoryKeys();
                UpdateHover(world);
                HandleMouse(world);
                DrainPending(world);
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.Update", e);
                _dragging = false;
                _hasLastBrushCell = false;
                _hoverValid = false;
                _pending.Clear();
                _shapeCells.Clear();
                _dirtyChunks.Clear();
                _stroke = null;
                _strokeClosing = false;
            }
        }

        /// <summary>
        /// 创世神窗口快捷键（照 SoundPlayer.TickWindowHotkey）：改键捕获 / 文本编辑（ClickGuiManager.CapturingKey）期间不触发；
        /// 与模块自身 Bind 同键时只记一次日志、不触发；命中则开/关 TerraformWindow。
        /// </summary>
        private void TickWindowHotkey()
        {
            KeyCode key = _windowKey.Value;
            if (key == KeyCode.None || !Input.GetKeyDown(key)) return;

            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            if (gui != null && gui.CapturingKey) return;

            if (Bind.Value == key)
            {
                if (!_windowKeyConflictLogged)
                {
                    _windowKeyConflictLogged = true;
                    WorldLog.Info("Terraform window hotkey conflicts with module bind: " + key);
                }
                return;
            }

            _windowKeyConflictLogged = false;
            TerraformWindow.Instance.Toggle();
        }

        private static bool IsClickGuiVisible()
        {
            ClickGuiManager gui = LivePlugin.Instance == null ? null : LivePlugin.Instance.ClickGui;
            return gui != null && gui.Visible;
        }

        /// <summary>ClickGUI / 任何 HUD 面板 / 输入阻断器接管输入时，世界侧不得画画。</summary>
        private static bool IsGuiBlocking()
        {
            if (IsClickGuiVisible()) return true;
            if (HudLayer.WantsInput) return true;
            return GameInputBlocker.Blocked;
        }

        /// <summary>小游戏进行中或液体转移界面打开：游戏的鼠标语义属于它们，本模块既不画也不抑制。</summary>
        private static bool IsGameSideBusy()
        {
            try
            {
                MinigameBase mini = MinigameBase.main;
                if (mini != null && mini.currentMinigame != null) return true;
                if (LiquidTransfer.instance != null) return true;
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.GameBusy", e);
            }
            return false;
        }

        private static int _uiProbeFrame = -1;
        private static bool _uiProbeResult;

        /// <summary>指针是否悬在游戏自己的 UI（EventSystem 的 UI 层）上：与 PlayerCamera::HandleAttacks IL_000d 同一个判据。
        /// L16：同一帧只做一次 UI 命中测试（OnUpdate / 两个门禁 Prefix / OnGui 共用）。</summary>
        private static bool IsPointerOverGameUi()
        {
            int frame = Time.frameCount;
            if (frame == _uiProbeFrame) return _uiProbeResult;
            bool result;
            try { result = UIUtil.IsPointerOverUIElement(); }
            catch (Exception e) { WorldLog.Once("Terraform.UiProbe", e); result = false; }
            _uiProbeFrame = frame;
            _uiProbeResult = result;
            return result;
        }

        private static int _pointerFrame = -1;
        private static WorldGeneration _pointerWorld;
        private static Camera _pointerCam;
        private static Vector2Int _pointerCell;
        private static bool _pointerValid;

        /// <summary>
        /// 鼠标 → 格坐标 + 是否可绘制（世界内且不在游戏 UI 上）。同帧同世界同相机只投影一次（L16）：
        /// OnUpdate 的 UpdateHover、ShouldSuppressGameMouse、OnGui 共用结果。
        /// </summary>
        private static bool TryPointerCell(WorldGeneration world, Camera cam, out Vector2Int cell)
        {
            int frame = Time.frameCount;
            if (frame == _pointerFrame && ReferenceEquals(world, _pointerWorld) && ReferenceEquals(cam, _pointerCam))
            {
                cell = _pointerCell;
                return _pointerValid;
            }

            Vector3 point = cam.ScreenToWorldPoint(Input.mousePosition);
            Vector2Int c = world.WorldToBlockPos(new Vector2(point.x, point.y));
            bool valid = c.x >= 0 && c.y >= 0 && c.x < (int)world.width && c.y < (int)world.height
                         && !IsPointerOverGameUi();
            _pointerFrame = frame;
            _pointerWorld = world;
            _pointerCam = cam;
            _pointerCell = c;
            _pointerValid = valid;
            cell = c;
            return valid;
        }

        /// <summary>
        /// 游戏鼠标动作门禁（TerraformInputGate.cs 的两个 Prefix 调用）：
        /// 仅当创世神启用、左键或右键正按着、指针在当前世界绘图区内且不在任何面板/游戏 UI 上时返回 true，
        /// 让 PlayerCamera::HandleAttacks（左键 attack）与 PlayerCamera::HandleDragging（右键 iteminteract）整段跳过。
        /// 不依赖本模块 OnUpdate 与 PlayerCamera.Update 的先后顺序（按下那一帧就按 Input 实况判定），
        /// 松手后立刻放行（让游戏自己的 GetKeyUp 收尾逻辑照常跑）。异常一律返回 false（放行）。
        /// </summary>
        internal static bool ShouldSuppressGameMouse()
        {
            try
            {
                Terraform instance = Instance;
                if (instance == null || !instance.Enabled) return false;
                if (!Input.GetMouseButton(0) && !Input.GetMouseButton(1)) return false;
                if (HudLayer.WantsInput) return false;          // 本面板 / 其它 HUD 面板接管
                if (IsClickGuiVisible()) return false;          // ClickGUI 打开时 PlayerCamera.Update 已被整体跳过
                if (GameInputBlocker.Blocked) return false;
                if (!HudLayer.InGame) return false;
                if (IsGameSideBusy()) return false;
                Camera cam = Camera.main;
                WorldGeneration world = WorldGeneration.world;
                if (cam == null || world == null) return false;
                int width = (int)world.width;
                int height = (int)world.height;
                if (width < 2 || height < 2) return false;
                if (TilesLength(world) == 0) return false;

                // L16：与 UpdateHover / OnGui 共用同帧的鼠标→格投影与 UI 命中结果。
                return TryPointerCell(world, cam, out _);
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.SuppressMouse", e);
                return false;
            }
        }

        /// <summary>世界已就绪且可编辑：游戏内（世界存在、非生成中、未暂停、有玩家）且尺寸/瓦片有效。</summary>
        private static bool IsWritableBlock(WorldGeneration world, int id)
        {
            if (world == null || id < 0 || id > BlockTable.MaxId || !BlockTable.Has(id)) return false;
            int tiles = TilesLength(world);
            if (tiles == 0) return false;
            if (tiles > 0 && id >= tiles) return false;
            try { return world.GetBlockInfo((ushort)id) != null; }
            catch (Exception e) { WorldLog.Once("Terraform.BlockInfo", e); return false; }
        }

        /// <summary>
        /// 液体可写：FluidManager.main 存在、fluid 数组非空且尺寸覆盖当前世界；
        /// id == 0（空）总是合法；1..7 还要求 LiquidParticlePrefabs.Count >= id ——
        /// RenderFluids 用 LiquidParticlePrefabs[fluid[x,y]-1] 直接索引，越界会在游戏 Update 里抛异常。
        /// </summary>
        private static bool IsWritableLiquid(WorldGeneration world, FluidManager fluids, int id)
        {
            if (world == null || fluids == null) return false;
            if (id < 0 || id > MaxLiquidId) return false;
            if (!ReferenceEquals(FluidManager.main, fluids)) return false;
            byte[,] grid = fluids.fluid;
            if (grid == null) return false;
            int w = (int)world.width;
            int h = (int)world.height;
            if (w < 2 || h < 2) return false;
            if (grid.GetLength(0) < w || grid.GetLength(1) < h) return false;
            if (id == 0) return true;
            List<GameObject> prefabs = fluids.LiquidParticlePrefabs;
            return prefabs != null && prefabs.Count >= id;
        }

        private static bool IsWritableTarget(WorldGeneration world, int id, bool liquid)
        {
            if (liquid) return IsWritableLiquid(world, FluidManager.main, id);
            return IsWritableBlock(world, id);
        }

        private static FieldInfo _tilesField;
        private static WorldGeneration _tilesWorld;
        private static int _tilesLength;

        /// <summary>
        /// WorldGeneration.tiles（TileBase[]）的长度：csproj 没引用 UnityEngine.TilemapModule，
        /// 不能在编译期碰 TileBase 类型，所以用反射读一次并缓存（世界实例变了才重读）。
        /// 返回 0 表示不可写（字段解析失败 / 数组为空）：M13 —— 读不到时记一次日志并拒绝放行，
        /// 不再保留 -1 让长度护栏静默消失。
        /// UpdateChunk 里是 tiles[worldBlocks.Get(...)]，长度不足会让整块 chunk 刷新抛 IndexOutOfRange。
        /// </summary>
        private static int TilesLength(WorldGeneration world)
        {
            if (ReferenceEquals(world, _tilesWorld)) return _tilesLength;
            _tilesWorld = world;
            _tilesLength = 0;
            if (world == null) return _tilesLength;
            try
            {
                if (_tilesField == null)
                    _tilesField = AccessTools.Field(typeof(WorldGeneration), "tiles");
                if (_tilesField == null)
                {
                    WorldLog.Once("Terraform.Tiles",
                        new MissingFieldException("WorldGeneration.tiles not found (game update?); terraform edits are refused"));
                    return _tilesLength;
                }
                object value = _tilesField.GetValue(world);
                Array array = value as Array;
                if (array != null) _tilesLength = array.Length;
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.Tiles", e);
                _tilesLength = 0;
            }
            return _tilesLength;
        }

        private static int ChunkSize
        {
            get
            {
                int cs = WorldGeneration.CHUNKSIZE;
                return cs > 0 ? cs : 64;
            }
        }

        private static long ChunkKey(int cx, int cy)
        {
            return ((long)cx << 32) | (long)(uint)cy;
        }

        // ───────────────────────── 坐标换算（每帧现读相机）─────────────────────────

        private void UpdateHover(WorldGeneration world)
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                _hoverValid = false;
                return;
            }

            // 与游戏 PlayerCamera::HandleBlockHover 同一条路径：Camera.main.ScreenToWorldPoint(Input.mousePosition)
            // → world.WorldToBlockPos。每次现读 Camera.main，Fov 在本帧 LateUpdate 改掉的 orthographicSize 立即生效。
            // L16：同帧结果缓存见 TryPointerCell（门禁与 OnGui 复用）。
            _hoverValid = TryPointerCell(world, cam, out _hoverCell);
        }

        // ───────────────────────── 历史（撤销 / 重做）─────────────────────────

        private void HandleHistoryKeys()
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!ctrl) return;

            if (Input.GetKeyDown(KeyCode.Z))
            {
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (shift) Redo();
                else Undo();
            }
            else if (Input.GetKeyDown(KeyCode.Y))
            {
                Redo();
            }
        }

        internal void Undo()
        {
            if (_stroke != null || _strokeClosing || _pending.Count > 0) return;
            if (_undo.Count == 0) return;
            WorldGeneration world = WorldGeneration.world;
            if (!HudLayer.InGame || world == null || TilesLength(world) == 0) return;
            if (world.width < 2 || world.height < 2) return;

            TerraformStroke stroke = _undo[_undo.Count - 1];
            _undo.RemoveAt(_undo.Count - 1);
            ApplyHistory(world, stroke, true);
            _redo.Add(stroke);
            while (_redo.Count > UndoLimit) _redo.RemoveAt(0);
        }

        internal void Redo()
        {
            if (_stroke != null || _strokeClosing || _pending.Count > 0) return;
            if (_redo.Count == 0) return;
            WorldGeneration world = WorldGeneration.world;
            if (!HudLayer.InGame || world == null || TilesLength(world) == 0) return;
            if (world.width < 2 || world.height < 2) return;

            TerraformStroke stroke = _redo[_redo.Count - 1];
            _redo.RemoveAt(_redo.Count - 1);
            _undo.Add(stroke);
            while (_undo.Count > UndoLimit) _undo.RemoveAt(0);
            ApplyHistory(world, stroke, false);
        }

        /// <summary>
        /// 撤销/重做入队（M14）：与正向笔画共用 _pending 每帧预算队列，不再一帧写完整笔。
        /// Record=false 的格子排空时只写世界、不记进 _stroke 的编辑表；_strokeClosing=true 在排空期间阻新笔。
        /// </summary>
        private void ApplyHistory(WorldGeneration world, TerraformStroke stroke, bool undo)
        {
            if (stroke == null || world == null) return;
            int width = (int)world.width;
            int height = (int)world.height;
            if (width < 2 || height < 2) return;
            _dirtyChunks.Clear();

            // 方块改动：一整笔只可能是方块或液体之一（按下时定死），两类分开回放、互不影响。
            for (int i = 0; i < stroke.Edits.Count && _pending.Count < MaxStrokeCells; i++)
            {
                TerraformEdit edit = stroke.Edits[i];
                if (edit.X < 0 || edit.Y < 0 || edit.X >= width || edit.Y >= height) continue;
                _pending.Enqueue(new PendingCell
                {
                    X = edit.X,
                    Y = edit.Y,
                    Block = undo ? edit.Old : edit.New,
                    Liquid = false,
                    Record = false
                });
            }

            // 液体改动：排空时走 FluidManager.SetLiquid，不碰 worldBlocks / chunk。
            for (int i = 0; i < stroke.FluidEdits.Count && _pending.Count < MaxStrokeCells; i++)
            {
                TerraformFluidEdit edit = stroke.FluidEdits[i];
                byte value = undo ? edit.Old : edit.New;
                if (value > MaxLiquidId) continue;
                _pending.Enqueue(new PendingCell
                {
                    X = edit.X,
                    Y = edit.Y,
                    Block = value,
                    Liquid = true,
                    Record = false
                });
            }

            if (_pending.Count > 0) _strokeClosing = true;
        }

        // ───────────────────────── 鼠标输入 ─────────────────────────

        private void HandleMouse(WorldGeneration world)
        {
            TerraformMode mode = Mode;

            // 吸管：中键取鼠标下方方块 / 液体 id（按当前绘制对象；只接受游戏认可、可写的 id）。
            if (!_dragging && _pending.Count == 0 && _stroke == null
                && Input.GetMouseButtonDown(2) && _hoverValid)
            {
                if (_liquidMode)
                {
                    FluidManager fluids = FluidManager.main;
                    if (fluids != null)
                    {
                        int underLiquid = fluids.GetLiquid(_hoverCell.x, _hoverCell.y);
                        if (underLiquid >= MinLiquidId && underLiquid <= MaxLiquidId && IsWritableLiquid(world, fluids, underLiquid))
                        {
                            SetLiquidId(underLiquid);
                            Notifications.ShowInfo(L.Kf("terraform_picked", LiquidName(underLiquid)));
                        }
                    }
                }
                else
                {
                    ushort under = world.GetBlock(_hoverCell);
                    if (IsWritableBlock(world, under))
                    {
                        SetBlockId(under);
                        Notifications.ShowInfo(L.Kf("terraform_picked", BlockTable.Label(under)));
                    }
                }
                return;
            }

            if (_dragging)
            {
                if (Input.GetMouseButton(_activeButton))
                {
                    if (mode == TerraformMode.Brush && _hoverValid)
                    {
                        if (_hasLastBrushCell)
                        {
                            _points.Clear();
                            TerraformBrush.Line(_lastBrushCell, _hoverCell, _points);
                            // 第一格上一帧已经盖过，从第 2 格开始补，避免重复入队。
                            for (int i = 1; i < _points.Count; i++)
                            {
                                EnqueueFootprint(_points[i], _activeBlock, _activeLiquid);
                                if (_pending.Count >= MaxStrokeCells) break;
                            }
                        }
                        else
                        {
                            EnqueueFootprint(_hoverCell, _activeBlock, _activeLiquid);
                        }
                        _lastBrushCell = _hoverCell;
                        _hasLastBrushCell = true;
                        if (_pending.Count >= MaxStrokeCells)
                        {
                            // 队列到顶：结束本笔（已入队的照样排空，撤销记录到已应用部分为止）。
                            NotifyStrokeLimit();
                            _dragging = false;
                            _hasLastBrushCell = false;
                            _strokeClosing = true;
                        }
                    }
                    else if (mode != TerraformMode.Brush && _hoverValid)
                    {
                        _shapeCursor = _hoverCell;
                    }
                    return;
                }

                // 按键已松开：结束这一笔。
                if (mode == TerraformMode.Brush)
                {
                    _dragging = false;
                    _hasLastBrushCell = false;
                    _strokeClosing = true;
                }
                else
                {
                    FinishShape(world, mode);
                }
                return;
            }

            // 上一笔还在排空 / 收尾：先不入队新笔。
            if (_stroke != null || _strokeClosing || _pending.Count > 0) return;
            if (!_hoverValid) return;

            int button;
            ushort block;
            bool liquid = _liquidMode;
            int selected = liquid ? _liquidId : _blockId;
            if (Input.GetMouseButtonDown(0))
            {
                button = 0;
                block = (ushort)selected;
            }
            else if (Input.GetMouseButtonDown(1))
            {
                button = 1;
                block = 0;   // 方块 = 空气（0）；液体 = 空（FluidManager 的 0 是空，不是水）
            }
            else
            {
                return;
            }

            if (!IsWritableTarget(world, block, liquid)) return;

            _activeButton = button;
            _activeBlock = block;
            _activeLiquid = liquid;
            _limitNotified = false;

            if (mode == TerraformMode.Brush)
            {
                BeginStroke();
                _dragging = true;
                _lastBrushCell = _hoverCell;
                _hasLastBrushCell = true;
                EnqueueFootprint(_hoverCell, _activeBlock, _activeLiquid);
                if (_pending.Count >= MaxStrokeCells)
                {
                    NotifyStrokeLimit();
                    _dragging = false;
                    _hasLastBrushCell = false;
                    _strokeClosing = true;
                }
            }
            else
            {
                _dragging = true;
                _anchor = _hoverCell;
                _shapeCursor = _hoverCell;
            }
        }

        /// <summary>直线 / 矩形松开：把图形展开为格子一次性入队，再按每帧预算排空。</summary>
        private void FinishShape(WorldGeneration world, TerraformMode mode)
        {
            _dragging = false;
            if (!IsWritableTarget(world, _activeBlock, _activeLiquid)) return;

            _shapeCells.Clear();
            _shapeSeen.Clear();
            Vector2Int cursor = _shapeCursor;

            if (mode == TerraformMode.Rect)
            {
                int minX = Mathf.Max(0, Mathf.Min(_anchor.x, cursor.x));
                int maxX = Mathf.Min(_width - 1, Mathf.Max(_anchor.x, cursor.x));
                int minY = Mathf.Max(0, Mathf.Min(_anchor.y, cursor.y));
                int maxY = Mathf.Min(_height - 1, Mathf.Max(_anchor.y, cursor.y));
                if (minX > maxX || minY > maxY) return;
                long count = (long)(maxX - minX + 1) * (maxY - minY + 1);
                if (count > MaxStrokeCells)
                {
                    NotifyAreaTooLarge();
                    return;
                }
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        _shapeCells.Add(new PendingCell { X = x, Y = y, Block = _activeBlock, Liquid = _activeLiquid, Record = true });
                    }
                }
            }
            else
            {
                _points.Clear();
                TerraformBrush.Line(_anchor, cursor, _points);
                int size = BrushSize;
                bool square = SquareShape;
                for (int p = 0; p < _points.Count; p++)
                {
                    _scratch.Clear();
                    TerraformBrush.Footprint(_points[p], size, square, _scratch);
                    for (int i = 0; i < _scratch.Count; i++)
                    {
                        int x = _scratch[i].x;
                        int y = _scratch[i].y;
                        if (x < 0 || y < 0 || x >= _width || y >= _height) continue;
                        if (!_shapeSeen.Add(TerraformBrush.Key(x, y))) continue;
                        if (_shapeCells.Count >= MaxStrokeCells)
                        {
                            NotifyAreaTooLarge();
                            _shapeCells.Clear();
                            return;
                        }
                        _shapeCells.Add(new PendingCell { X = x, Y = y, Block = _activeBlock, Liquid = _activeLiquid, Record = true });
                    }
                }
            }

            if (_shapeCells.Count == 0) return;

            BeginStroke();
            for (int i = 0; i < _shapeCells.Count; i++) _pending.Enqueue(_shapeCells[i]);
            _strokeClosing = true;
        }

        private void EnqueueFootprint(Vector2Int center, ushort block, bool liquid)
        {
            _scratch.Clear();
            TerraformBrush.Footprint(center, BrushSize, SquareShape, _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                int x = _scratch[i].x;
                int y = _scratch[i].y;
                if (x < 0 || y < 0 || x >= _width || y >= _height) continue;
                if (_pending.Count >= MaxStrokeCells) return;
                _pending.Enqueue(new PendingCell { X = x, Y = y, Block = block, Liquid = liquid, Record = true });
            }
        }

        // ───────────────────────── 队列排空与落盘（批量写）─────────────────────────

        private void DrainPending(WorldGeneration world)
        {
            if (_pending.Count == 0)
            {
                if (_strokeClosing) FinishStroke();
                return;
            }

            int width = (int)world.width;
            int height = (int)world.height;
            if (width < 2 || height < 2) return;

            int budget = Budget;
            int done = 0;
            bool full = false;
            _dirtyChunks.Clear();
            try
            {
                while (_pending.Count > 0 && done < budget)
                {
                    PendingCell cell = _pending.Dequeue();
                    if (cell.X < 0 || cell.Y < 0 || cell.X >= width || cell.Y >= height) continue;

                    if (cell.Liquid)
                    {
                        FluidManager fluids = FluidManager.main;
                        if (!IsWritableLiquid(world, fluids, cell.Block)) continue;
                        byte oldFluid = fluids.GetLiquid(cell.X, cell.Y);
                        byte newFluid = (byte)cell.Block;
                        if (oldFluid == newFluid) continue;
                        TerraformStroke fluidStroke = _stroke;
                        if (fluidStroke != null && cell.Record)
                        {
                            long fluidKey = TerraformBrush.Key(cell.X, cell.Y);
                            if (fluidStroke.FluidSeen.Add(fluidKey))
                            {
                                if (fluidStroke.FluidEdits.Count >= MaxStrokeCells)
                                {
                                    full = true;
                                    break;
                                }
                                fluidStroke.FluidEdits.Add(new TerraformFluidEdit
                                {
                                    X = cell.X,
                                    Y = cell.Y,
                                    Old = oldFluid,
                                    New = newFluid
                                });
                            }
                        }
                        // 只写 FluidManager.fluid（走游戏 SetLiquid：边界已由上方坐标校验，clamp 不改变结果）；
                        // 不碰方块、不刷 chunk、不清寻路缓存 —— 液体不影响寻路与 Tilemap。
                        WriteFluidRaw(fluids, cell.X, cell.Y, newFluid);
                        done++;
                        continue;
                    }

                    if (!IsWritableBlock(world, cell.Block)) continue;

                    Vector2Int pos = new Vector2Int(cell.X, cell.Y);
                    ushort old = world.GetBlock(pos);
                    if (old == cell.Block) continue;

                    TerraformStroke stroke = _stroke;
                    if (stroke != null && cell.Record)
                    {
                        long key = TerraformBrush.Key(cell.X, cell.Y);
                        if (!stroke.Seen.Contains(key))
                        {
                            if (stroke.Edits.Count >= MaxStrokeCells)
                            {
                                full = true;
                                break;
                            }
                            stroke.Seen.Add(key);
                            stroke.Edits.Add(new TerraformEdit
                            {
                                X = cell.X,
                                Y = cell.Y,
                                Old = old,
                                New = cell.Block
                            });
                        }
                    }

                    WriteBlock(world, cell.X, cell.Y, cell.Block, width, height);
                    done++;
                }
            }
            finally
            {
                FlushDirtyChunks(world);
            }

            if (full)
            {
                NotifyStrokeLimit();
                _pending.Clear();
                _dragging = false;
                _hasLastBrushCell = false;
            }

            if (_pending.Count == 0 && _strokeClosing) FinishStroke();
        }

        /// <summary>
        /// 写一格 worldBlocks：内点走 SetBlockNoUpdate（它把坐标 clamp 到 [0,width-2] / [0,height-2]，
        /// 内点不受影响且不触发 chunk 重写）；最后一行 / 最后一列退回 SetBlock（会立刻重写所在 chunk，
        /// 末尾统一 FlushDirtyChunks 再刷一次无副作用）。脏 chunk 记进 _dirtyChunks，由 FlushDirtyChunks 一次刷新。
        /// </summary>
        private void WriteBlock(WorldGeneration world, int x, int y, ushort block, int width, int height)
        {
            Vector2Int pos = new Vector2Int(x, y);
            if (x < width - 1 && y < height - 1) world.SetBlockNoUpdate(pos, block);
            else world.SetBlock(pos, block);

            int cs = ChunkSize;
            _dirtyChunks.Add(ChunkKey(x / cs, y / cs));

            // 寻路缓存失效（GamePathWorld.cs:158 DropAround 按格坐标 x±2 / y-8..y+2 清条目）。
            // 每格实际写入（含撤销/重做入队后排空的格子）后都调用一次；NoUpdate 不触发 SetBlockPostfix，
            // 所以必须在这里主动清。
            GamePathWorld.DropAround(x, y);
        }

        /// <summary>写一格液体：直接走 FluidManager.SetLiquid（内部 clamp 到世界范围后 fluid.Set）。值相同不写。</summary>
        private static void WriteFluidRaw(FluidManager fluids, int x, int y, byte value)
        {
            if (fluids == null) return;
            if (!ReferenceEquals(FluidManager.main, fluids)) return;
            byte[,] grid = fluids.fluid;
            if (grid == null) return;
            if (value > MaxLiquidId) return;
            if (x < 0 || y < 0 || x >= grid.GetLength(0) || y >= grid.GetLength(1)) return;
            if (fluids.GetLiquid(x, y) == value) return;
            fluids.SetLiquid(x, y, value);
        }

        /// <summary>每个脏 chunk 只调一次 WorldGeneration::UpdateChunk（重写整块 64×64 瓦片 + Invoke ChunkUpdated）。</summary>
        private void FlushDirtyChunks(WorldGeneration world)
        {
            if (_dirtyChunks.Count == 0) return;
            int cs = ChunkSize;
            int cw = (int)world.chunkWidth;
            int ch = (int)world.chunkHeight;
            try
            {
                foreach (long key in _dirtyChunks)
                {
                    int cx = (int)(key >> 32);
                    int cy = (int)(key & 0xffffffffL);
                    if (cx < 0 || cy < 0 || cx >= cw || cy >= ch) continue;
                    world.UpdateChunk(new Vector2Int(cx, cy));
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.UpdateChunk", e);
            }
            finally
            {
                _dirtyChunks.Clear();
            }
        }

        // ───────────────────────── 笔划收尾与历史 ─────────────────────────

        private void BeginStroke()
        {
            _stroke = new TerraformStroke();
            _strokeClosing = false;
        }

        private void FinishStroke()
        {
            TerraformStroke stroke = _stroke;
            _stroke = null;
            _strokeClosing = false;
            _hasLastBrushCell = false;
            if (stroke == null || stroke.TotalEdits == 0) return;

            _undo.Add(stroke);
            while (_undo.Count > UndoLimit) _undo.RemoveAt(0);
            _redo.Clear();
        }

        private void ClearHistory()
        {
            _undo.Clear();
            _redo.Clear();
        }

        private void DropPending()
        {
            _pending.Clear();
            _shapeCells.Clear();
            _shapeSeen.Clear();
            _dirtyChunks.Clear();
            _stroke = null;
            _strokeClosing = false;
            _dragging = false;
            _hasLastBrushCell = false;
            _previewCells.Clear();
            _previewSet.Clear();
        }

        /// <summary>GUI 抢占输入 / 离开游戏 / 世界重生成时中止当前拖拽；已入队且未应用的部分按预算继续排空。</summary>
        private void CancelDrag()
        {
            if (!_dragging) return;
            _dragging = false;
            _hasLastBrushCell = false;
            if (_stroke != null) _strokeClosing = true;
        }

        private void NotifyStrokeLimit()
        {
            if (_limitNotified) return;
            _limitNotified = true;
            Notifications.ShowInfo(L.K("terraform_stroke_limit"));
        }

        private void NotifyAreaTooLarge()
        {
            if (_limitNotified) return;
            _limitNotified = true;
            Notifications.ShowInfo(L.K("terraform_area_too_large"));
        }

        // ───────────────────────── 世界预览（OnGui，仅 Repaint）─────────────────────────

        public override void OnGui()
        {
            try
            {
                Event e = Event.current;
                if (e == null || e.type != EventType.Repaint) return;
                if (TerraformWindow.Instance.IsOpen) return;
                if (IsGuiBlocking()) return;
                if (!HudLayer.InGame) return;

                WorldGeneration world = WorldGeneration.world;
                Camera cam = Camera.main;
                if (world == null || cam == null || TilesLength(world) == 0) return;
                if (IsGameSideBusy()) return;

                int width = (int)world.width;
                int height = (int)world.height;
                if (width < 2 || height < 2) return;

                // 每帧现算（同帧缓存，见 TryPointerCell）：ScreenToWorldPoint 使用 Camera.main 当前的 orthographicSize（Fov 可能每帧在改）。
                bool hoverValid = TryPointerCell(world, cam, out Vector2Int cell);
                TerraformMode mode = Mode;
                bool shaping = _dragging && mode != TerraformMode.Brush;
                if (!hoverValid && !shaping) return;

                _previewCells.Clear();
                _previewSet.Clear();

                if (shaping)
                {
                    Vector2Int cursor = hoverValid ? cell : _shapeCursor;
                    if (mode == TerraformMode.Line)
                    {
                        _points.Clear();
                        TerraformBrush.Line(_anchor, cursor, _points);
                        int size = BrushSize;
                        bool square = SquareShape;
                        for (int p = 0; p < _points.Count && _previewCells.Count < PreviewLimit; p++)
                        {
                            _scratch.Clear();
                            TerraformBrush.Footprint(_points[p], size, square, _scratch);
                            for (int i = 0; i < _scratch.Count; i++) AddPreviewCell(_scratch[i], width, height);
                        }
                    }
                    else
                    {
                        _scratch.Clear();
                        TerraformBrush.Rect(_anchor, cursor, _scratch);
                        for (int i = 0; i < _scratch.Count && _previewCells.Count < PreviewLimit; i++)
                            AddPreviewCell(_scratch[i], width, height);
                    }
                }
                else
                {
                    _scratch.Clear();
                    TerraformBrush.Footprint(cell, BrushSize, SquareShape, _scratch);
                    for (int i = 0; i < _scratch.Count; i++) AddPreviewCell(_scratch[i], width, height);
                }

                if (_previewCells.Count == 0) return;

                // 预览颜色跟随当前绘制对象：拖拽中用按下时的快照，否则用面板当前选项。
                bool previewLiquid = _dragging ? _activeLiquid : _liquidMode;
                int previewTarget = _dragging ? (int)_activeBlock : (previewLiquid ? _liquidId : _blockId);
                Color color = previewTarget == 0 ? Theme.Disabled : (previewLiquid ? LiquidColor(previewTarget) : Theme.Accent);
                float edgeWidth = Mathf.Max(1f, Theme.OutlineWidth);

                BuildPreviewRuns();
                DrawPreviewRuns(world, cam, color, edgeWidth);

                // 悬停格单独叠一层更亮的填充（预览集合里已经有一层 0.14 的底色）。
                if (hoverValid)
                {
                    Rect hoverRect;
                    if (TryProjectCellSpan(world, cam, cell.x, cell.y, cell.x, cell.y, out hoverRect))
                        GD.Fill(hoverRect, Theme.WithAlpha(color, 0.26f));
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.Gui", e);
            }
        }

        private void AddPreviewCell(Vector2Int cell, int width, int height)
        {
            if (cell.x < 0 || cell.y < 0 || cell.x >= width || cell.y >= height) return;
            if (_previewCells.Count >= PreviewLimit) return;
            if (!_previewSet.Add(TerraformBrush.Key(cell.x, cell.y))) return;
            _previewCells.Add(cell);
        }

        /// <summary>
        /// 把 _previewCells 展开成三类合并用的「线段种子」：
        ///   · 填充：每格 (行 y, 列 x)；
        ///   · 水平外边界：格 (x, y) 的上边（Side = 1，y+1 邻居不在预览里）或下边（Side = 0，y-1 邻居不在预览里）；
        ///   · 垂直外边界：右边（Side = 1，x+1 邻居不在）或左边（Side = 0，x-1 邻居不在）。
        /// 世界 +y 朝上、IMGUI y 朝下（WorldProject.TryProject 已经翻过），所以 y+1 邻居共享的是「上边」。
        /// 旧实现把 y+1 缺邻居画在了 rect.yMax（下边），y-1 缺邻居画在 rect.y（上边），上下反了；
        /// 而且逐格画短段、不合并，看起来就是一圈断括号。
        /// </summary>
        private void BuildPreviewRuns()
        {
            _hEdges.Clear();
            _vEdges.Clear();
            _fillRuns.Clear();
            for (int i = 0; i < _previewCells.Count; i++)
            {
                Vector2Int c = _previewCells[i];
                _fillRuns.Add(new PreviewEdge { Fixed = c.y, Side = 0, Pos = c.x });
                if (!_previewSet.Contains(TerraformBrush.Key(c.x, c.y + 1)))
                    _hEdges.Add(new PreviewEdge { Fixed = c.y, Side = 1, Pos = c.x });
                if (!_previewSet.Contains(TerraformBrush.Key(c.x, c.y - 1)))
                    _hEdges.Add(new PreviewEdge { Fixed = c.y, Side = 0, Pos = c.x });
                if (!_previewSet.Contains(TerraformBrush.Key(c.x + 1, c.y)))
                    _vEdges.Add(new PreviewEdge { Fixed = c.x, Side = 1, Pos = c.y });
                if (!_previewSet.Contains(TerraformBrush.Key(c.x - 1, c.y)))
                    _vEdges.Add(new PreviewEdge { Fixed = c.x, Side = 0, Pos = c.y });
            }
        }

        private static int ComparePreviewEdge(PreviewEdge a, PreviewEdge b)
        {
            int c = a.Fixed.CompareTo(b.Fixed);
            if (c != 0) return c;
            c = a.Side.CompareTo(b.Side);
            if (c != 0) return c;
            return a.Pos.CompareTo(b.Pos);
        }

        private static int ComparePreviewFill(PreviewEdge a, PreviewEdge b)
        {
            int c = a.Fixed.CompareTo(b.Fixed);
            return c != 0 ? c : a.Pos.CompareTo(b.Pos);
        }

        /// <summary>绘制合并后的预览：先按行铺半透明填充段，再画合并后的外轮廓直线段。</summary>
        private void DrawPreviewRuns(WorldGeneration world, Camera cam, Color color, float edgeWidth)
        {
            float halfW = edgeWidth * 0.5f;
            float thickness = halfW * 2f;

            if (_fillRuns.Count > 0)
            {
                _fillRuns.Sort(FillOrder);
                Color fill = Theme.WithAlpha(color, 0.14f);
                int i = 0;
                while (i < _fillRuns.Count)
                {
                    int y = _fillRuns[i].Fixed;
                    int x0 = _fillRuns[i].Pos;
                    int x1 = x0;
                    int j = i + 1;
                    while (j < _fillRuns.Count && _fillRuns[j].Fixed == y && _fillRuns[j].Pos == x1 + 1)
                    {
                        x1 = _fillRuns[j].Pos;
                        j++;
                    }
                    Rect r;
                    if (TryProjectCellSpan(world, cam, x0, y, x1, y, out r)) GD.Fill(r, fill);
                    i = j;
                }
            }

            DrawEdgeRuns(world, cam, _hEdges, color, halfW, thickness, true);
            DrawEdgeRuns(world, cam, _vEdges, color, halfW, thickness, false);
        }

        /// <summary>
        /// 已排序的边界边 → 合并成连续直线段再画：
        ///   · horizontal：同 (Fixed = 行 y, Side) 且 Pos(x) 连续的一串格 = 一条水平线，从首格左边界到末格右边界；
        ///     Side = 1 → 上边界线（格心 y + 0.5），Side = 0 → 下边界线（格心 y - 0.5）；
        ///   · 垂直同理：Fixed = 列 x，Pos(y) 连续 → 从首格下边界到末格上边界，Side = 1 → 右边界线（x + 0.5）。
        /// 端点由 WorldProject.TryProject 每帧用当前 Camera.main 投影（含 orthographicSize，Fov 改后自动对齐）；
        /// 线段两端各外延半条线宽，拐角处水平线与垂直线重叠半个线宽，轮廓闭合不留缝。
        /// </summary>
        private static void DrawEdgeRuns(WorldGeneration world, Camera cam, List<PreviewEdge> edges, Color color, float halfW, float thickness, bool horizontal)
        {
            if (edges.Count == 0) return;
            edges.Sort(EdgeOrder);
            int i = 0;
            while (i < edges.Count)
            {
                PreviewEdge first = edges[i];
                int pos1 = first.Pos;
                int j = i + 1;
                while (j < edges.Count && edges[j].Fixed == first.Fixed && edges[j].Side == first.Side && edges[j].Pos == pos1 + 1)
                {
                    pos1 = edges[j].Pos;
                    j++;
                }

                float sideOffset = first.Side == 1 ? 0.5f : -0.5f;
                Vector2 a = default(Vector2), b = default(Vector2);
                bool ok;
                if (horizontal)
                {
                    ok = TryProjectCellOffset(world, cam, first.Pos, first.Fixed, -0.5f, sideOffset, out a)
                         && TryProjectCellOffset(world, cam, pos1, first.Fixed, 0.5f, sideOffset, out b);
                }
                else
                {
                    ok = TryProjectCellOffset(world, cam, first.Fixed, first.Pos, sideOffset, -0.5f, out a)
                         && TryProjectCellOffset(world, cam, first.Fixed, pos1, sideOffset, 0.5f, out b);
                }

                if (ok)
                {
                    float minX = Mathf.Min(a.x, b.x), maxX = Mathf.Max(a.x, b.x);
                    float minY = Mathf.Min(a.y, b.y), maxY = Mathf.Max(a.y, b.y);
                    if (horizontal)
                    {
                        float cy = (minY + maxY) * 0.5f;
                        GD.Fill(new Rect(minX - halfW, cy - halfW, (maxX - minX) + thickness, thickness), color);
                    }
                    else
                    {
                        float cx = (minX + maxX) * 0.5f;
                        GD.Fill(new Rect(cx - halfW, minY - halfW, thickness, (maxY - minY) + thickness), color);
                    }
                }
                i = j;
            }
        }

        /// <summary>格 (refX, refY) 的格心 + 格单位偏移 (offsetX, offsetY) → IMGUI 像素（一格 = 1 世界单位）。</summary>
        private static bool TryProjectCellOffset(WorldGeneration world, Camera cam, int refX, int refY, float offsetX, float offsetY, out Vector2 screen)
        {
            Vector2 center = world.BlockToWorldPos(new Vector2Int(refX, refY));
            return WorldProject.TryProject(cam, new Vector3(center.x + offsetX, center.y + offsetY, 0f), out screen);
        }

        /// <summary>格 [x0..x1] × [y0..y1] 并集的世界矩形 → IMGUI 像素矩形（对角两角投影取 min/max）。</summary>
        private static bool TryProjectCellSpan(WorldGeneration world, Camera cam, int x0, int y0, int x1, int y1, out Rect rect)
        {
            rect = default(Rect);
            Vector2 a, b;
            if (!TryProjectCellOffset(world, cam, x0, y0, -0.5f, -0.5f, out a)) return false;
            if (!TryProjectCellOffset(world, cam, x1, y1, 0.5f, 0.5f, out b)) return false;
            float minX = Mathf.Min(a.x, b.x), maxX = Mathf.Max(a.x, b.x);
            float minY = Mathf.Min(a.y, b.y), maxY = Mathf.Max(a.y, b.y);
            rect = new Rect(minX, minY, maxX - minX, maxY - minY);
            return true;
        }
    }

    /// <summary>
    /// 世界重生成（换层 / 跳层 / 读档）后，旧地形坐标与撤销记录没有任何意义：
    /// 清空历史与待应用队列（与 GamePathWorldPatches / BaritoneRegeneratePatch 同一种挂法）。
    /// </summary>
    [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class TerraformWorldResetPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            try { Terraform.HandleWorldRegenerated(); }
            catch (Exception e) { WorldLog.Once("Terraform.RegenerateWorld", e); }
        }
    }
}
