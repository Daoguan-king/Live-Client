using System;
using System.Collections.Generic;
using System.Globalization;
using Live.Core;
using Live.GUI.Hud;
using Live.Modules.Medical;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 药物效果 HUD（由 DrugEffects 模块在 OnEnable 时注册、OnDisable 时注销）：
    /// 常驻显示 CoUtils.activeOps 里当前生效的计时效果 —— 每行「id + 剩余秒数（0.1 精度）+ 进度条（剩余 / 上限）」，
    /// 冻结项用强调色并在秒数后加「冻结」标记。没有任何效果时整块隐藏。
    ///
    /// 摆放：位置存 DrugEffects 模块的设置 posX / posY（0–100%，1 位小数，标签复用 statushud_position_x/y）。
    /// 百分比 = 面板左缘 / 屏宽、上缘 / 屏高；CurrentRect 换算成像素并钳进屏幕，右缘保留 12*Scale 边距、
    /// 左缘 8*Scale、上下 4*Scale；默认 posX=100（贴右）/ posY=12（屏高 12%）—— 与旧版右上角摆放同观感。
    ///
    /// 拖动：同 StatusHud / Radar —— 只在 HudLayer.EditMode（ClickGUI 可见 = 可编辑 HUD）时生效，
    /// 起拖前过 HudLayer.PointerOverClickGui 门禁（不抢 ClickGUI 窗口的点击），按住与否轮询
    /// Input.GetMouseButton(0)（MouseDrag/MouseUp 事件在本游戏里不可靠），整块 HUD 面板矩形为拖动范围；
    /// 拖动时写模块设置（SliderSetting.Changed 触发配置自动保存），不 RequestInput、不拦游戏输入。
    /// 非 EditMode 时本元素不消费任何鼠标/键盘事件。
    /// 绘制只在 Repaint 趟进行；与 StatusHud 一样遵守 HudLayer.HideOutsideGame / InGame。
    /// 数据每趟 Repaint 从 CoUtils.activeOps 重新做只读快照，不缓存行：切场景 activeOps 被 CancelAll 清空后自动变空隐藏。
    /// </summary>
    internal sealed class DrugEffectsHud : IHudElement
    {
        private static readonly ModuleLog Log = new ModuleLog("[DrugEffectsHud]");

        private readonly List<DrugEffects.EffectInfo> _rows = new List<DrugEffects.EffectInfo>();

        private bool _dragging;
        private Vector2 _dragOffset;

        /// <summary>注册期间恒可见；Draw 内部按「有无效果 / 是否在游戏内」决定画不画。</summary>
        public bool Visible => true;

        public void Draw()
        {
            DrugEffects module = DrugEffects.Instance;
            if (module == null) return;

            try
            {
                // 冻结维持也在这里补一次：模块 OnUpdate 与绘制趟同帧先后不定，双保险让显示与游戏状态一致。
                module.ApplyFreeze();
                if (HudLayer.HideOutsideGame && !HudLayer.InGame)
                {
                    _dragging = false;
                    return;
                }

                module.Snapshot(_rows);
                if (_rows.Count == 0)
                {
                    _dragging = false;
                    return;
                }

                float scale = Theme.Scale;
                int fontSize = Mathf.Max(6, Mathf.RoundToInt(11f * scale));
                GUIStyle left = GuiStyles.Get(TextAnchor.MiddleLeft, fontSize);
                GUIStyle right = GuiStyles.Get(TextAnchor.MiddleRight, fontSize);

                float rowH = Mathf.Max(Theme.RowHeight * 0.9f, GuiStyles.LineHeightFor(fontSize) + Theme.TextInset * 2f);
                float pad = 4f * scale;
                float gap = 6f * scale;
                float slack = Mathf.Ceil(2f * Mathf.Max(1f, scale));

                string title = L.Kf("fx_hud_title", _rows.Count);
                float titleW = GD.Measure(title, left).x;
                float labelW = 0f;
                float valueW = 0f;
                for (int i = 0; i < _rows.Count; i++)
                {
                    labelW = Mathf.Max(labelW, GD.Measure(_rows[i].Id ?? string.Empty, left).x);
                    valueW = Mathf.Max(valueW, GD.Measure(ValueText(_rows[i]), right).x);
                }

                // 列宽上限：id 太长时由 GD.Text 的省略号截断，不让面板横跨大半个屏幕。
                float contentW = Mathf.Min(Mathf.Max(titleW, labelW + gap + valueW), 300f * scale);
                float width = pad * 2f + contentW + slack;
                float height = pad * 2f + rowH * (_rows.Count + 1);

                Rect panel = CurrentRect(module, width, height);

                // 拖动走全部事件趟（MouseDown 等事件不在 Repaint 趟）；绘制只在 Repaint 趟。
                HandleDrag(module, panel);
                Event current = Event.current;
                if (current != null && current.type != EventType.Repaint) return;

                GD.Fill(panel, Theme.WithAlpha(Theme.Background, Mathf.Clamp(Theme.Opacity, 0.55f, 1f)));
                GD.Border(panel, Theme.WindowOutline, Mathf.Max(1f, Theme.OutlineWidth));

                GD.Text(new Rect(panel.x + pad, panel.y + pad, Mathf.Max(0f, width - pad * 2f), rowH),
                    title, left, Theme.Accent);

                for (int i = 0; i < _rows.Count; i++)
                {
                    DrugEffects.EffectInfo info = _rows[i];
                    Rect row = new Rect(panel.x + pad, panel.y + pad + rowH * (i + 1),
                        Mathf.Max(0f, width - pad * 2f), rowH);

                    float remaining = Mathf.Max(0f, info.Remaining);
                    float fraction = info.Max > 0f ? Mathf.Clamp01(remaining / info.Max) : 0f;
                    GD.Fill(row, Theme.WithAlpha(Theme.Background, 0.45f));
                    if (fraction > 0f)
                        GD.Fill(new Rect(row.x, row.y, row.width * fraction, row.height),
                            Theme.WithAlpha(info.Frozen ? Theme.Accent : Theme.Enabled, 0.28f));

                    string value = ValueText(info);
                    float valueBox = Mathf.Min(row.width * 0.6f, valueW + slack);
                    float labelBox = Mathf.Max(0f, row.width - valueBox - gap);
                    GD.Text(new Rect(row.x, row.y, labelBox, rowH), info.Id ?? string.Empty, left,
                        info.Frozen ? Theme.Accent : Theme.TextDim);
                    GD.Text(new Rect(row.xMax - valueBox, row.y, valueBox, rowH), value, right,
                        info.Frozen ? Theme.Accent : Theme.Text);
                }
            }
            catch (Exception e)
            {
                _dragging = false;
                Log.Once("DrugEffectsHud.Draw", e);
            }
        }

        /// <summary>
        /// 百分比 → 像素。posX = 左缘 / 屏宽、posY = 上缘 / 屏高；钳进屏幕并保留边距
        /// （右 12*Scale、左 8*Scale、上下 4*Scale，沿用旧版右上角摆放的留白），面板不会超出屏幕。
        /// </summary>
        private static Rect CurrentRect(DrugEffects module, float width, float height)
        {
            float screenWidth = Mathf.Max(1f, Screen.width);
            float screenHeight = Mathf.Max(1f, Screen.height);
            float scale = Theme.Scale;

            SliderSetting px = module.HudPosX;
            SliderSetting py = module.HudPosY;
            float posX = px != null ? px.ValueF : 100f;
            float posY = py != null ? py.ValueF : 12f;

            float maxX = Mathf.Max(0f, screenWidth - width - 12f * scale);
            float minX = Mathf.Min(8f * scale, maxX);
            float x = Mathf.Clamp(posX * 0.01f * screenWidth, minX, maxX);

            float maxY = Mathf.Max(0f, screenHeight - height - 4f * scale);
            float minY = Mathf.Min(4f * scale, maxY);
            float y = Mathf.Clamp(posY * 0.01f * screenHeight, minY, maxY);

            return new Rect(Mathf.Round(x), Mathf.Round(y), width, height);
        }

        /// <summary>
        /// 整块面板拖动（同 StatusHud.HandleDrag）：只在 HudLayer.EditMode 时接受；
        /// 起拖防穿透 —— 指针落在画在 HUD 之上的 ClickGUI 窗口上时这一下属于它，HUD 不起拖、不消费事件
        /// （已在拖拽中的帧不受限，拖到 ClickGUI 窗口上方仍跟手，松手正常结束）。
        /// 位置按屏幕百分比写回 DrugEffects 的 posX / posY 设置（Changed → 自动保存）。
        /// </summary>
        private void HandleDrag(DrugEffects module, Rect rect)
        {
            if (!HudLayer.EditMode)
            {
                _dragging = false;
                return;
            }

            Event current = Event.current;
            if (current == null) return;

            Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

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

            SliderSetting px = module.HudPosX;
            SliderSetting py = module.HudPosY;
            if (px == null || py == null) return;

            Vector2 position = mouse - _dragOffset;
            px.Value = Mathf.Clamp(position.x / Mathf.Max(1f, Screen.width) * 100f, 0f, 100f);
            py.Value = Mathf.Clamp(position.y / Mathf.Max(1f, Screen.height) * 100f, 0f, 100f);
        }

        private static string ValueText(DrugEffects.EffectInfo info)
        {
            string text = Mathf.Max(0f, info.Remaining).ToString("0.0", CultureInfo.InvariantCulture) + "s";
            if (info.Frozen) text += " " + L.K("fx_frozen_tag");
            return text;
        }
    }
}
