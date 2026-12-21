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

        // ── 当前选中的方块 id（默认 1 轻质岩；0 = 空气，可用于手动选空气）──
        private int _blockId = 1;

        // ── 世界身份 ──
        private WorldGeneration _world;

        // ── 交互状态 ──
        private bool _dragging;
        private int _activeButton;
        private ushort _activeBlock;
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
            internal ushort Block;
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

        public Terraform()
        {
            Instance = this;
            Add(new ActionSetting("open", () => L.K("terraform_open"), () => TerraformWindow.Instance.Toggle()));
            _size = Add(new SliderSetting("brush_size", L.K("terraform_brush_size"), 2.0, MinBrushSize, MaxBrushSize, 0));
            _shape = Add(new EnumSetting("shape", L.K("terraform_shape"),
                new[] { L.K("terraform_shape_circle"), L.K("terraform_shape_square") }));
            _mode = Add(new EnumSetting("mode", L.K("terraform_mode"),
                new[] { L.K("terraform_mode_brush"), L.K("terraform_mode_line"), L.K("terraform_mode_rect") }));
            _budget = Add(new SliderSetting("max_cells", L.K("terraform_max_cells"), 128.0, MinBudget, MaxBudget, 0));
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

        /// <summary>指针是否悬在游戏自己的 UI（EventSystem 的 UI 层）上：与 PlayerCamera::HandleAttacks IL_000d 同一个判据。</summary>
        private static bool IsPointerOverGameUi()
        {
            try { return UIUtil.IsPointerOverUIElement(); }
            catch (Exception e) { WorldLog.Once("Terraform.UiProbe", e); return false; }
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
                if (IsPointerOverGameUi()) return false;

                Vector3 point = cam.ScreenToWorldPoint(Input.mousePosition);
                Vector2Int cell = world.WorldToBlockPos(new Vector2(point.x, point.y));
                return cell.x >= 0 && cell.y >= 0 && cell.x < width && cell.y < height;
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

        private static FieldInfo _tilesField;
        private static WorldGeneration _tilesWorld;
        private static int _tilesLength = -1;

        /// <summary>
        /// WorldGeneration.tiles（TileBase[]）的长度：csproj 没引用 UnityEngine.TilemapModule，
        /// 不能在编译期碰 TileBase 类型，所以用反射读一次并缓存（世界实例变了才重读）。
        /// 返回 -1 表示读不到（按未知处理，仍由 GetBlockInfo 兜底）；0 表示数组为空（世界不可写）。
        /// UpdateChunk 里是 tiles[worldBlocks.Get(...)]，长度不足会让整块 chunk 刷新抛 IndexOutOfRange。
        /// </summary>
        private static int TilesLength(WorldGeneration world)
        {
            if (ReferenceEquals(world, _tilesWorld)) return _tilesLength;
            _tilesWorld = world;
            _tilesLength = -1;
            if (world == null) return _tilesLength;
            try
            {
                if (_tilesField == null)
                    _tilesField = typeof(WorldGeneration).GetField("tiles", BindingFlags.Instance | BindingFlags.Public);
                object value = _tilesField == null ? null : _tilesField.GetValue(world);
                Array array = value as Array;
                if (array != null) _tilesLength = array.Length;
            }
            catch (Exception e)
            {
                WorldLog.Once("Terraform.Tiles", e);
                _tilesLength = -1;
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
            Vector3 worldPoint = cam.ScreenToWorldPoint(Input.mousePosition);
            Vector2Int cell = world.WorldToBlockPos(new Vector2(worldPoint.x, worldPoint.y));
            _hoverCell = cell;
            _hoverValid = cell.x >= 0 && cell.y >= 0 && cell.x < _width && cell.y < _height
                          && !IsPointerOverGameUi();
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

        private void ApplyHistory(WorldGeneration world, TerraformStroke stroke, bool undo)
        {
            if (stroke == null) return;
            int width = (int)world.width;
            int height = (int)world.height;
            _dirtyChunks.Clear();
            try
            {
                for (int i = 0; i < stroke.Edits.Count; i++)
                {
                    TerraformEdit edit = stroke.Edits[i];
                    WriteRaw(world, edit.X, edit.Y, undo ? edit.Old : edit.New, width, height);
                }
            }
            finally
            {
                FlushDirtyChunks(world);
            }
        }

        // ───────────────────────── 鼠标输入 ─────────────────────────

        private void HandleMouse(WorldGeneration world)
        {
            TerraformMode mode = Mode;

            // 吸管：中键取鼠标下方方块 id（只接受游戏认可、可写的 id）。
            if (!_dragging && _pending.Count == 0 && _stroke == null
                && Input.GetMouseButtonDown(2) && _hoverValid)
            {
                ushort under = world.GetBlock(_hoverCell);
                if (IsWritableBlock(world, under))
                {
                    SetBlockId(under);
                    Notifications.ShowInfo(L.Kf("terraform_picked", BlockTable.Label(under)));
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
                                EnqueueFootprint(_points[i], _activeBlock);
                                if (_pending.Count >= MaxStrokeCells) break;
                            }
                        }
                        else
                        {
                            EnqueueFootprint(_hoverCell, _activeBlock);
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
            if (Input.GetMouseButtonDown(0))
            {
                button = 0;
                block = (ushort)_blockId;
            }
            else if (Input.GetMouseButtonDown(1))
            {
                button = 1;
                block = 0;
            }
            else
            {
                return;
            }

            if (!IsWritableBlock(world, block)) return;

            _activeButton = button;
            _activeBlock = block;
            _limitNotified = false;

            if (mode == TerraformMode.Brush)
            {
                BeginStroke();
                _dragging = true;
                _lastBrushCell = _hoverCell;
                _hasLastBrushCell = true;
                EnqueueFootprint(_hoverCell, _activeBlock);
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
            if (!IsWritableBlock(world, _activeBlock)) return;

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
                        _shapeCells.Add(new PendingCell { X = x, Y = y, Block = _activeBlock });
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
                        _shapeCells.Add(new PendingCell { X = x, Y = y, Block = _activeBlock });
                    }
                }
            }

            if (_shapeCells.Count == 0) return;

            BeginStroke();
            for (int i = 0; i < _shapeCells.Count; i++) _pending.Enqueue(_shapeCells[i]);
            _strokeClosing = true;
        }

        private void EnqueueFootprint(Vector2Int center, ushort block)
        {
            _scratch.Clear();
            TerraformBrush.Footprint(center, BrushSize, SquareShape, _scratch);
            for (int i = 0; i < _scratch.Count; i++)
            {
                int x = _scratch[i].x;
                int y = _scratch[i].y;
                if (x < 0 || y < 0 || x >= _width || y >= _height) continue;
                if (_pending.Count >= MaxStrokeCells) return;
                _pending.Enqueue(new PendingCell { X = x, Y = y, Block = block });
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
                    if (!IsWritableBlock(world, cell.Block)) continue;

                    Vector2Int pos = new Vector2Int(cell.X, cell.Y);
                    ushort old = world.GetBlock(pos);
                    if (old == cell.Block) continue;

                    TerraformStroke stroke = _stroke;
                    if (stroke != null)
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
            // 每格实际写入（含撤销/重做走的 WriteRaw→WriteBlock）后都调用一次；NoUpdate 不触发 SetBlockPostfix，
            // 所以必须在这里主动清。
            GamePathWorld.DropAround(x, y);
        }

        private void WriteRaw(WorldGeneration world, int x, int y, ushort block, int width, int height)
        {
            if (x < 0 || y < 0 || x >= width || y >= height) return;
            if (!IsWritableBlock(world, block)) return;
            Vector2Int pos = new Vector2Int(x, y);
            if (world.GetBlock(pos) == block) return;
            WriteBlock(world, x, y, block, width, height);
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
            if (stroke == null || stroke.Edits.Count == 0) return;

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

                // 每帧现算：ScreenToWorldPoint 使用 Camera.main 当前的 orthographicSize（Fov 可能每帧在改）。
                Vector3 worldPoint = cam.ScreenToWorldPoint(Input.mousePosition);
                Vector2Int cell = world.WorldToBlockPos(new Vector2(worldPoint.x, worldPoint.y));
                bool hoverValid = cell.x >= 0 && cell.y >= 0 && cell.x < width && cell.y < height
                                  && !IsPointerOverGameUi();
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

                ushort previewBlock = _dragging ? _activeBlock : (ushort)_blockId;
                Color color = previewBlock == 0 ? Theme.Disabled : Theme.Accent;
                float edgeWidth = Mathf.Max(1f, Theme.OutlineWidth);

                for (int i = 0; i < _previewCells.Count; i++)
                {
                    Vector2Int c = _previewCells[i];
                    Vector2 center = world.BlockToWorldPos(c);
                    Vector3 center3 = new Vector3(center.x, center.y, 0f);
                    Vector2 screen;
                    if (!WorldProject.TryProject(cam, center3, out screen)) continue;
                    float half = WorldProject.HalfCellPixels(cam, center3);
                    Rect rect = new Rect(screen.x - half, screen.y - half, half * 2f, half * 2f);

                    if (c.x == cell.x && c.y == cell.y)
                        GD.Fill(rect, Theme.WithAlpha(color, 0.22f));

                    // 只画并集的外边界：邻居也在预览里就不画那条边。
                    if (!_previewSet.Contains(TerraformBrush.Key(c.x + 1, c.y)))
                        GD.Fill(new Rect(rect.xMax - edgeWidth, rect.y, edgeWidth, rect.height), color);
                    if (!_previewSet.Contains(TerraformBrush.Key(c.x - 1, c.y)))
                        GD.Fill(new Rect(rect.x, rect.y, edgeWidth, rect.height), color);
                    if (!_previewSet.Contains(TerraformBrush.Key(c.x, c.y + 1)))
                        GD.Fill(new Rect(rect.x, rect.yMax - edgeWidth, rect.width, edgeWidth), color);
                    if (!_previewSet.Contains(TerraformBrush.Key(c.x, c.y - 1)))
                        GD.Fill(new Rect(rect.x, rect.y, rect.width, edgeWidth), color);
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
