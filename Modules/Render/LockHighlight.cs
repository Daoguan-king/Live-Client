using System;
using System.Collections.Generic;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.Modules.Render
{
    /// <summary>
    /// 可撬锁高亮。AsmScan 已核实程序集里没有 Lock / Padlock / Lockpick 类型（types 搜 'Lock|Padlock' 只命中
    /// LockpingMinigame / ItemLock），真正挂在建筑上的开锁入口只有一个：
    ///   Openable（MonoBehaviour）{ public bool instantOpen; public bool isKeypad;
    ///                              public float lockpickAnglePrecision; private string code; public void OnUse(); }
    ///   OnUse() 的 IL：instantOpen → 直接 GetComponent&lt;BuildingEntity&gt;().health = 0；isKeypad → KeypadMinigame；否则撬锁。
    /// 所以高亮目标 = Openable 组件，标签按其 isKeypad / instantOpen 分类。
    ///
    /// 小游戏读数（可选）取游戏自己的当前小游戏对象 MinigameBase.main.currentMinigame：
    ///   LockpingMinigame { lockProgress; correctAngle; anglePrecision; pickLevel; }
    ///   KeypadMinigame  { match; current; }
    /// 缓存：FindObjectsOfType&lt;Openable&gt;() 每 0.5s 一次，WorldGeneration.RegenerateWorld 时失效
    /// （沿用 EntityCache 的范式；不复用 EntityCache 是因为 Entity 结构体只保留 Transform，拿不到组件字段）。
    /// </summary>
    public sealed class LockHighlight : ModuleBase
    {
        private const float RefreshInterval = 0.5f;

        private static readonly List<Openable> _openables = new List<Openable>();

        private readonly ColorSetting _color;
        private readonly SliderSetting _distance;
        private readonly BoolSetting _labels;
        private readonly BoolSetting _readout;
        private readonly BoolSetting _sector;

        private static float _nextRefresh;

        public LockHighlight()
        {
            _color = Add(new ColorSetting("color", L.T("高亮颜色", "Highlight color"), Theme.Hex("#FFD200")));
            _distance = Add(new SliderSetting("distance", L.T("最远距离", "Max distance"), 40.0, 5.0, 120.0, 0, " m"));
            _labels = Add(new BoolSetting("labels", L.T("显示类型文字", "Show type label"), true));
            _readout = Add(new BoolSetting("readout", L.T("开锁小游戏读数", "Lock minigame readout"), true));
            _sector = Add(new BoolSetting("sector", L.T("有效角度扇形", "Valid-angle band"), true));
        }

        public override string Name => "LockHighlight";

        public override string DisplayName => L.T("开锁高亮", "Lock Highlight");

        public override string Description => L.T(
            "高亮场景里的 Openable（撬锁点 / 密码锁 / 可直接开启），可选显示开锁小游戏进度与密码。",
            "Highlights scene Openables (lockpick / keypad / instant), with an optional readout of the lock minigame state.");

        public override ModuleCategory Category => ModuleCategory.Render;

        internal static void Invalidate() => _nextRefresh = 0f;

        public override void OnEnable()
        {
            _openables.Clear();
            _nextRefresh = 0f;
        }

        public override void OnDisable() => _openables.Clear();

        public override void OnUpdate()
        {
            try
            {
                if (Time.unscaledTime < _nextRefresh) return;
                _nextRefresh = Time.unscaledTime + RefreshInterval;

                _openables.Clear();
                Openable[] found = UnityEngine.Object.FindObjectsOfType<Openable>();
                for (int i = 0; i < found.Length; i++)
                    if (found[i] != null) _openables.Add(found[i]);
            }
            catch (Exception e)
            {
                RenderLog.Once("LockHighlight.Update", e);
            }
        }

        public override void OnGui()
        {
            try
            {
                Camera camera = Camera.main;
                if (camera == null) return;

                DrawMarkers(camera);
                DrawMinigame();
            }
            catch (Exception e)
            {
                RenderLog.Once("LockHighlight.Gui", e);
            }
        }

        private void DrawMarkers(Camera camera)
        {
            if (_openables.Count == 0) return;

            Body player = EntityCache.PlayerBody;
            Vector3 origin = player != null ? player.transform.position : Vector3.zero;
            float maxSqr = _distance.ValueF * _distance.ValueF;

            Color color = _color.Value;
            float scale = Theme.Scale;
            float box = 6f * scale;
            int fontSize = Mathf.Max(8, Mathf.RoundToInt(11f * scale));
            GUIStyle style = GuiStyles.Get(TextAnchor.MiddleCenter, fontSize);

            for (int i = 0; i < _openables.Count; i++)
            {
                Openable target = _openables[i];
                if (target == null) continue;

                Vector3 world = target.transform.position;
                if (player != null && (world - origin).sqrMagnitude > maxSqr) continue;

                // 改前：逐字同 WorldProject.TryProject（z<=0 跳过、GUI y 翻转），这处本来就不做屏幕边界判定。
                if (!WorldProject.TryProject(camera, world, out Vector2 screen)) continue;

                float x = screen.x;
                float y = screen.y;

                GD.Fill(new Rect(x - box, y - box, box * 2f, box * 2f), Theme.WithAlpha(color, 0.18f));
                GD.Border(new Rect(x - box, y - box, box * 2f, box * 2f), color, Mathf.Max(1f, 1.5f * scale));

                if (!_labels.Value) continue;

                string label = target.instantOpen
                    ? L.T("可直接开启", "Openable")
                    : target.isKeypad ? L.T("密码锁", "Keypad lock") : L.T("撬锁", "Lockpick");

                float width = Mathf.Max(GD.Measure(label, style).x, 30f * scale);
                Rect textRect = new Rect(x - width * 0.5f, y + box + 2f * scale, width, style.fontSize + 4f);
                GD.Fill(textRect, Theme.WithAlpha(Theme.Background, 0.55f));
                GD.Text(textRect, label, style, color);
            }
        }

        private void DrawMinigame()
        {
            MinigameBase host = MinigameBase.main;
            if (host == null) return;

            Minigame current = host.currentMinigame;
            if (current == null) return;

            string text = null;
            if (current is LockpingMinigame pick)
            {
                DrawSector(host, pick);
                text = string.Format(
                    "{0}  {1:0}%  {2} {3:0.0}{4}  Lv{5}",
                    L.T("撬锁进度", "Lockpick"),
                    pick.lockProgress * 100f,
                    L.T("有效范围", "Valid range"),
                    pick.anglePrecision * 2f,
                    L.T(" 度", " deg"),
                    pick.pickLevel);
            }
            else if (current is KeypadMinigame pad)
                text = string.Format("{0}  {1} / {2}", L.T("密码", "Code"), pad.match, pad.current);

            if (!_readout.Value || string.IsNullOrEmpty(text)) return;

            float scale = Theme.Scale;
            int fontSize = Mathf.Max(8, Mathf.RoundToInt(12f * scale));
            GUIStyle style = GuiStyles.Get(TextAnchor.MiddleCenter, fontSize);
            Vector2 size = GD.Measure(text, style);
            Rect rect = new Rect((Screen.width - size.x) * 0.5f - 8f * scale, 8f * scale, size.x + 16f * scale, size.y + 6f * scale);
            GD.Fill(rect, Theme.WithAlpha(Theme.Background, 0.7f));
            GD.Border(rect, Theme.Accent, Mathf.Max(1f, scale));
            GD.Text(rect, text, style, Theme.Text);
        }

        /// <summary>
        /// 在开锁环带里画出「有效角度 = correctAngle ± anglePrecision」的弧带与当前指针。
        /// 量纲核实（AsmScan）：HandAngle = VectorToAngle(handPos)；handPos = (mouse - minigameScreen.position) / uiScale
        /// （MinigameBase::GetMousePos）；手牌 RectTransform.anchoredPosition = handPos（UpdateHandVisuals）；
        /// LockpingMinigame::Update 里 lockRect.anchoredPosition = Vector2.zero，点击判定要求 195 &lt; HandDistance &lt; 247，
        /// 所以环带圆心 = minigameScreen 中心，半径 195..247 画布单位（×uiScale 得像素），角度基准 y 向上、0..180。
        /// 画法：每根 GD.Ray 是一段**径向**棒（径向长 = outer-inner = 52 画布单位，切向厚 = 一个弧步），
        /// 按弧长步进连续调用拼成环带；旧实现把径向长当成切向长，环带因此退化成贴圆的一条细线。
        /// </summary>
        private void DrawSector(MinigameBase host, LockpingMinigame pick)
        {
            if (!_sector.Value) return;
            if (host.minigameScreen == null) return;

            float uiScale = 1f;
            try
            {
                if (PlayerCamera.main != null) uiScale = PlayerCamera.uiScale;
            }
            catch (Exception)
            {
                uiScale = 1f;
            }
            if (uiScale <= 0f || float.IsNaN(uiScale) || float.IsInfinity(uiScale)) uiScale = 1f;

            // minigameScreen.position 是画布单位且 y 向上，IMGUI 的 y 向下，这里一次翻转。
            // 注意：这不是 Camera.WorldToScreenPoint 投影（画布坐标不在世界空间），所以不能换成 WorldProject。
            Vector3 origin = host.minigameScreen.transform.position;
            Vector2 pivot = new Vector2(origin.x, Screen.height - origin.y);

            float inner = 195f * uiScale;
            float outer = 247f * uiScale;
            if (outer <= inner + 1f) return;

            float half = Mathf.Clamp(Mathf.Abs(pick.anglePrecision), 0f, 90f);
            float edgeWidth = Mathf.Max(1.5f, 2f * uiScale);
            Color band = Theme.WithAlpha(Theme.Enabled, 0.45f);
            Color edge = _color.Value;

            if (half > 0.01f)
            {
                // 0.5° 一段把角域画成弧带；段数封顶 240，极端精度也不会把 OnGUI 拖慢。
                float span = half * 2f;
                float step = Mathf.Min(0.5f, Mathf.Max(0.1f, span / 240f));
                float thickness = Mathf.Max(edgeWidth, outer * Mathf.Deg2Rad * step * 1.3f);
                int count = Mathf.Min(240, Mathf.Max(1, Mathf.CeilToInt(span / step)));

                for (int i = 0; i <= count; i++)
                    GD.Ray(pivot, pick.correctAngle - half + span * i / count, inner, outer, thickness, band);
            }

            // 扇带的两个端面 = 径向线段（GD.Ray 修好后才是径向，旧实现画成切向横线）。
            GD.Ray(pivot, pick.correctAngle - half, inner, outer, edgeWidth, edge);
            GD.Ray(pivot, pick.correctAngle + half, inner, outer, edgeWidth, edge);

            // 扇带中点（correctAngle）的定位刻度 = 用户要的「中线垂直线」：沿半径方向（与弧线垂直）、
            // 横穿内径..外径，两端各多露 8 画布单位，好让它在弧带里一眼可辨；用 Theme.Enabled 亮绿，
            // 与用户色（默认 #FFD200 的手牌指针）区分开。
            float tickWidth = Mathf.Max(2f, 2f * uiScale);
            GD.Ray(pivot, pick.correctAngle, inner - 8f * uiScale, outer + 8f * uiScale, tickWidth,
                Theme.WithAlpha(Theme.Enabled, 0.95f));

            // 指针用游戏自己的手牌位置换算，量纲与 HandAngle 完全一致（数学角，y 向上、逆时针为正）。
            Vector2 hand = host.handPos;
            if (hand.sqrMagnitude <= 0.0001f) return;
            float pointer = LockpingMinigame.VectorToAngle(hand.normalized);
            GD.Ray(pivot, pointer, inner - 8f * uiScale, outer + 8f * uiScale,
                Mathf.Max(2f, 2.5f * uiScale), Theme.WithAlpha(edge, 0.95f));
        }

    }

    [HarmonyLib.HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
    internal static class LockHighlightInvalidatePatch
    {
        [HarmonyLib.HarmonyPostfix]
        private static void Postfix() => LockHighlight.Invalidate();
    }
}
