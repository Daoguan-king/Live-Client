using System;
using Live.Core;
using Live.GUI;
using GD = Live.GUI.Draw;
using Live.GUI.Hud;
using UnityEngine;

namespace Live.Modules.Render
{
    /// <summary>
    /// 雷达（Wurst Radar 语义）：默认 96×96 逻辑像素方形窗口（「尺寸」滑条可放大），中央三角箭头表示朝向，
    /// 实体按 sqrt(dx²+dz²)·(半宽/range) 映射成 1×1 像素点，越界丢弃。
    /// 绘制挂在 Live.GUI.Hud.HudLayer（由 Plugin.OnGUI 调用 Render），位置用两个百分比 SliderSetting
    /// 持久化（ConfigStore 按模块 section 自动落盘），拖动时回写百分比。
    /// 扫描全部走 EntityCache，OnUpdate 只做缓存保鲜，绝不每帧 FindObjectsOfType。
    /// </summary>
    public sealed class Radar : ModuleBase, IHudElement
    {
        private const float SizeBase = 96f;
        private const float ArrowWidthBase = 9f;
        private const float ArrowHeightBase = 7f;

        private readonly SliderSetting _range;
        private readonly SliderSetting _posX;
        private readonly SliderSetting _posY;
        private readonly SliderSetting _size;
        private readonly BoolSetting _items;
        private readonly ColorSetting _itemColor;
        private readonly BoolSetting _bodies;
        private readonly ColorSetting _bodyColor;
        private readonly BoolSetting _traps;
        private readonly ColorSetting _trapColor;
        private readonly BoolSetting _players;
        private readonly ColorSetting _playerColor;
        private readonly BoolSetting _containers;
        private readonly ColorSetting _containerColor;

        private bool _dragging;
        private Vector2 _dragOffset;

        /// <summary>鼠标靠近时整体淡出（与状态栏/注射剂量 HUD 同一实现）。</summary>
        private readonly HudFade _fade = new HudFade();

        public Radar()
        {
            _range = Add(new SliderSetting("range", L.K("radar_range"), 40.0, 1.0, 100.0, 0, " m"));
            _posX = Add(new SliderSetting("posX", L.K("radar_position_x"), 1.5, 0.0, 100.0, 1, "%"));
            _posY = Add(new SliderSetting("posY", L.K("radar_position_y"), 12.0, 0.0, 100.0, 1, "%"));
            // 下限取 SizeBase：默认值 96 必须落在区间内，否则首帧就会被钳到 120 改变既有布局。
            _size = Add(new SliderSetting("size", L.K("radar_size"), (double)SizeBase, (double)SizeBase, 520.0, 0, ""));

            _items = Add(new BoolSetting("items", L.K("radar_items"), true));
            _itemColor = Add(new ColorSetting("itemColor", L.K("radar_item_color"), Theme.Hex("#FFD24A")));

            _bodies = Add(new BoolSetting("bodies", L.K("radar_creatures"), true));
            _bodyColor = Add(new ColorSetting("bodyColor", L.K("radar_creature_color"), Theme.Hex("#FF5A5A")));

            _traps = Add(new BoolSetting("traps", L.K("radar_traps"), true));
            _trapColor = Add(new ColorSetting("trapColor", L.K("radar_trap_color"), Theme.Hex("#FF9F43")));

            _players = Add(new BoolSetting("players", L.K("radar_players_self"), false));
            _playerColor = Add(new ColorSetting("playerColor", L.K("radar_player_color"), Theme.Hex("#00D9FF")));

            _containers = Add(new BoolSetting("containers", L.K("radar_containers"), false));
            _containerColor = Add(new ColorSetting("containerColor", L.K("radar_container_color"), Theme.Hex("#C08BFF")));
        }

        public override string Name => "Radar";

        public override string DisplayName => L.K("radar");

        public override string Description => L.K("tooltip_radar");

        public override ModuleCategory Category => ModuleCategory.Render;

        /// <summary>非游戏界面（主菜单 / 暂停 / 世界生成中 / 无玩家）不绘制，见 InGame()。</summary>
        public bool Visible => Enabled && InGame();

        public override void OnEnable()
        {
            EntityCache.Acquire();
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            _dragging = false;
            HudLayer.Unregister(this);
            EntityCache.Release();
        }

        public override void OnUpdate()
        {
            try { EntityCache.Ensure(); }
            catch (Exception e) { RenderLog.Once("Radar.OnUpdate", e); }
        }

        public void Draw()
        {
            try { RenderRadar(); }
            catch (Exception e) { RenderLog.Once("Radar.Draw", e); }
        }

        private void RenderRadar()
        {
            if (!InGame()) return;

            Body player = EntityCache.PlayerBody;
            if (player == null) return;

            float logical = Mathf.Max(SizeBase, _size.ValueF);
            float size = logical * Theme.Scale;
            // 点与箭头随尺寸温和放大（sqrt 曲线），避免大雷达里 1px 点被稀释成噪声。
            float zoom = Mathf.Clamp(Mathf.Sqrt(logical / SizeBase), 1f, 2.2f);
            Rect rect = CurrentRect(size);
            // M25：HandleDrag 必须在所有事件趟处理（拖拽依赖 MouseDown/MouseUp），所以放在 Repaint 门控之前。
            HandleDrag(rect);

            Event current = Event.current;
            if (current != null && current.type != EventType.Repaint) return;

            float fade = _fade.Update(rect);

            GD.Fill(rect, HudFade.Dim(Theme.WithAlpha(Theme.Background, Theme.Opacity), fade));
            GD.Border(rect, HudFade.Dim(Theme.WithAlpha(Theme.Accent, 0.5f), fade), Mathf.Max(1f, Theme.OutlineWidth));

            Vector2 origin = player.transform.position;
            float range = Mathf.Max(1f, _range.ValueF);
            float half = size * 0.5f;
            float scale = half / range;
            Vector2 center = new Vector2(rect.x + half, rect.y + half);

            if (_items.Value)
            {
                // 携带中的物品仍留在 Item.allItems 里（拾取只是 SetParent），雷达不该把它当世界物品画。
                ItemNames.RefreshCarried();
                Plot(EntityCache.Items, _itemColor.Value, rect, center, origin, scale, range, zoom, fade, true);
            }
            if (_bodies.Value)
            {
                Plot(EntityCache.Bodies, _bodyColor.Value, rect, center, origin, scale, range, zoom, fade);
                // 守卫与「暗影爬行者」这类生物没有 Body，走 EntityCache 的非 Body 层（同一 0.5s 快照）。
                Plot(EntityCache.Hostiles, _bodyColor.Value, rect, center, origin, scale, range, zoom, fade);
            }
            if (_traps.Value) Plot(EntityCache.Traps, _trapColor.Value, rect, center, origin, scale, range, zoom, fade);
            if (_containers.Value) Plot(EntityCache.Containers, _containerColor.Value, rect, center, origin, scale, range, zoom, fade);

            // M26：旧实现在下面无条件再画一条白色箭头，几何与着色箭头完全相同，把它整条盖住 ⇒「玩家（本体）」开关
            // 形同虚设。合成一条：开着用玩家色，关着画默认白色（保持默认外观不变）。
            Color arrowColor = _players.Value ? _playerColor.Value : Theme.WithAlpha(Theme.Text, 1f);
            DrawArrow(center, player.isRight, HudFade.Dim(arrowColor, fade), zoom);
        }

        /// <summary>
        /// 「当前是否在游戏内」。三条判据都能取证，不用 Time.timeScale（暂停与菜单都可能是 0，不能区分场景）：
        ///   · WorldGeneration.world（public static，Awake 里 stsfld 自己）非空，且 worldExists
        ///     （get_worldExists IL_0000-001f：chunks != null &amp;&amp; chunks.Length &gt; 0 &amp;&amp; !instantiatingWorld）；
        ///   · world.generatingWorld 为真 = 正在 RegenerateWorld / 生成，画出来只会叠在加载画面上；
        ///   · PauseHandler.paused（get_paused IL_0000-0018：main != null &amp;&amp; main.isPaused）= 暂停菜单；
        ///   · 玩家本体 PlayerCamera.main.body 存在（主菜单 / 读档 / 过场为 null）。
        /// </summary>
        private static bool InGame()
        {
            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists || world.generatingWorld) return false;
            if (PauseHandler.paused) return false;
            return EntityCache.PlayerBody != null;
        }

        private void Plot(System.Collections.Generic.List<Entity> list, Color color, Rect rect, Vector2 center, Vector2 origin, float scale, float range, float zoom, float fade, bool skipCarried = false)
        {
            float rangeSqr = range * range;
            float dot = Mathf.Max(1f, Theme.Scale * zoom);
            float dotHalf = dot * 0.5f;

            for (int i = 0; i < list.Count; i++)
            {
                Transform t = list[i].Transform;
                if (t == null) continue;
                if (skipCarried && ItemNames.Carried(t)) continue;

                Vector2 p = t.position;
                float dx = p.x - origin.x;
                float dz = p.y - origin.y;
                float distSqr = dx * dx + dz * dz;
                if (distSqr > rangeSqr) continue;

                // M26 顺带：Atan2 + Cos/Sin + Sqrt 恒等于 center + (dx, -dz) * scale，去掉冗余三角运算。
                Vector2 screen = new Vector2(center.x + dx * scale, center.y - dz * scale);
                if (!rect.Contains(screen)) continue;

                GD.Fill(new Rect(screen.x - dotHalf, screen.y - dotHalf, dot, dot), HudFade.Dim(color, fade));
            }
        }

        private static void DrawArrow(Vector2 center, bool right, Color color, float zoom)
        {
            int height = Mathf.Max(3, Mathf.RoundToInt(ArrowHeightBase * Theme.Scale * zoom));
            float width = Mathf.Max(3f, ArrowWidthBase * Theme.Scale * zoom);
            float halfHeight = height * 0.5f;

            for (int i = 0; i < height; i++)
            {
                float t = 1f - Mathf.Abs(i - halfHeight) / Mathf.Max(1f, halfHeight);
                float length = Mathf.Max(1f, width * t);
                float x = right ? center.x : center.x - length;
                GD.Fill(new Rect(x, center.y - halfHeight + i, length, 1f), color);
            }
        }

        private Rect CurrentRect(float size)
        {
            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);

            float x = Mathf.Clamp((float)(_posX.Value * 0.01) * screenWidth, 0f, Mathf.Max(0f, screenWidth - size));
            float y = Mathf.Clamp((float)(_posY.Value * 0.01) * screenHeight, 0f, Mathf.Max(0f, screenHeight - size));
            return new Rect(x, y, size, size);
        }

        private void HandleDrag(Rect rect)
        {
            Event current = Event.current;
            if (current == null) return;
            if (!HudLayer.EditMode) { _dragging = false; return; }

            Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            // 起拖防穿透：指针落在画在 HUD 之上的 ClickGUI 窗口上时，这一下属于 ClickGUI，HUD 不起拖、不消费事件。
            // 已在拖拽中的帧不受限（拖到 ClickGUI 窗口上方仍跟手，松手正常结束）。
            if (!_dragging && current.type == EventType.MouseDown && current.button == 0 && rect.Contains(mouse)
                && HudLayer.PointerOverClickGui(mouse))
                return;

            if (current.type == EventType.MouseDown && current.button == 0 && rect.Contains(mouse))
            {
                _dragging = true;
                _dragOffset = mouse - new Vector2(rect.x, rect.y);
            }

            if (!_dragging) return;
            if (!Input.GetMouseButton(0))
            {
                _dragging = false;
                return;
            }

            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);
            Vector2 position = mouse - _dragOffset;

            _posX.Value = Mathf.Clamp(position.x / screenWidth * 100f, 0f, 100f);
            _posY.Value = Mathf.Clamp(position.y / screenHeight * 100f, 0f, 100f);
        }
    }
}