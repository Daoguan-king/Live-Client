using Live.Core;
using UnityEngine;

namespace Live.GUI
{
    /// <summary>
    /// 模块行（Wurst 的 ClickGui 模块条目）：启用=Theme.Enabled 文字 + Enabled@0.25 行底，
    /// 未启用=Theme.Text，悬停浅色高亮；右侧绿/红方块指示开关，再右侧箭头展开设置。
    /// 点击行走 ModuleManager.Toggle，保证 StateChanged 与持久化生效。
    /// 行内所有偏移都由行高/Theme.Padding 派生，随 Theme.Scale 同步缩放。
    /// </summary>
    internal static class ModuleRow
    {
        internal static void Render(GuiContext ctx, ModuleBase module, Rect row, Vector2 localMouse, bool interactive)
        {
            if (module == null) return;

            float rh = row.height;
            // 显示运行态：故障模块（Faulted）保留用户意图 Enabled=true 但已停跑，不画成绿色。
            bool enabled = module.Running;
            bool hover = interactive && row.Contains(localMouse);

            ModuleTooltips.Hover(module, row, hover);

            if (enabled) Draw.Fill(row, Theme.WithAlpha(Theme.Enabled, 0.25f));
            if (hover) Draw.Fill(row, Theme.WithAlpha(Color.white, 0.1f));

            float icon = Mathf.Max(Theme.OutlineWidth, rh * 0.66f);
            float gap = Mathf.Max(Theme.OutlineWidth, rh * 0.12f);
            Rect arrowRect = new Rect(row.xMax - icon - gap, row.y + (rh - icon) * 0.5f, icon, icon);
            Rect toggleRect = new Rect(arrowRect.x - icon - gap, row.y + (rh - icon) * 0.5f, icon, icon);

            string label = string.IsNullOrEmpty(module.DisplayName) ? module.Name : module.DisplayName;
            float labelWidth = Mathf.Max(0f, row.width - icon * 2f - gap * 2f - Theme.Padding * 4f);
            Draw.Text(new Rect(row.x + Theme.Padding * 2f, row.y, labelWidth, rh),
                label, GuiStyles.Left, enabled ? Theme.Enabled : Theme.Text);

            Draw.Fill(toggleRect, enabled ? Theme.Enabled : Theme.Disabled);
            Draw.Border(toggleRect, Theme.WithAlpha(Color.black, 0.55f), Theme.OutlineWidth);
            Draw.Arrow(arrowRect, ctx.IsExpanded(module.Name), Theme.WithAlpha(Theme.Text, 0.9f));

            Event e = ctx.E;
            if (!interactive || ctx.MouseConsumed) return;
            if (e.type != EventType.MouseDown) return;
            if (e.button != 0 && e.button != 1) return;
            if (!row.Contains(localMouse)) return;

            ctx.MouseConsumed = true;
            e.Use();

            if (e.button == 1 || arrowRect.Contains(localMouse))
            {
                ctx.ToggleExpanded(module.Name);
                return;
            }

            ctx.Modules.Toggle(module);
        }
    }
}
