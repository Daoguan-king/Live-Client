using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Live.Core;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.World.Path
{
    /// <summary>
    /// 终端 # 命令：ConsoleScript::TryExecuteCommand(String[], Boolean) 的 Prefix（PATHFINDING.md 2.7 方案 A）。
    ///
    /// 为什么补这个点而不是 ExecuteCommand：Update（控制台敲回车）、RunCommandString（自定义绑定）、
    /// ExecuteCommand（公开 API / 终端机 / PreRunScript）三条入口都汇到 TryExecuteCommand，
    /// 在这里拦是唯一不漏「手打命令」的做法；且截在 SearchExact 之前，不会先打一行红字 Invalid command。
    ///
    /// 只吃 args[0] 以 '#' 开头的命令，其余原样放行（return true）。方法本身是 void，
    /// 所以没有 __result 可写 —— 返回 false 就是「原方法不再执行」。
    /// </summary>
    [HarmonyPatch(typeof(ConsoleScript))]
    internal static class PathCommands
    {
        [HarmonyPatch("TryExecuteCommand")]
        [HarmonyPrefix]
        private static bool Prefix(string[] args, bool addToLog)
        {
            if (args == null || args.Length == 0) return true;
            string head = args[0];
            if (string.IsNullOrEmpty(head) || head[0] != '#') return true;

            try
            {
                Handle(args);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathCommands.Handle", e);
                Log(L.T("命令执行失败：", "command failed: ") + e.Message);
            }

            // 无论成功失败都不交回游戏：交回去只会多一行 "<color=orange>Invalid command"。
            return false;
        }

        private static void Handle(string[] args)
        {
            // 名字不区分大小写（游戏自己的命令是精确匹配，这里明确放宽，并在反馈里写清楚）。
            string name = args[0].Substring(1).ToLowerInvariant();
            if (!Baritone.Active && name != "help" && name != "stop")
            {
                Log(L.T("寻路模块未启用：先在世界分类里打开「寻路」（Baritone）", 
                       "pathfinder module is off: enable Pathfinder under World first"));
                return;
            }

            switch (name)
            {
                case "goto": Goto(args); return;
                case "top": Row(true); return;
                case "bottom": Row(false); return;
                case "item": Item(args); return;
                case "entity": Entity(args); return;
                case "stop": Stop(); return;
                case "help": Help(); return;
                default:
                    Log(L.T("未知命令 #", "unknown command #") + name + "，" + L.T("输入 #help 查看列表", "type #help"));
                    return;
            }
        }

        private static void Goto(string[] args)
        {
            if (args.Length < 3)
            {
                Log(L.T("参数不足：用法 #goto x y", "not enough arguments: #goto x y"));
                return;
            }

            if (!int.TryParse(args[1], out int x) || !int.TryParse(args[2], out int y))
            {
                Log(L.T("#goto 需要两个整数：x y", "#goto needs two integers: x y"));
                return;
            }

            if (!PathGoals.Cell(x, y, out string message)) { Log(message); return; }
            Log(L.T("寻路目标：格 ", "path goal: cell ") + x + "," + y);
        }

        private static void Row(bool top)
        {
            // 与面板「顶部 / 底部」同一口径：沿玩家所在列找第一个站得住的端点格（不是世界边界那一行）。
            if (!PathGoals.Edge(top, out string message)) { Log(message); return; }
            Log(L.T("寻路目标：", "path goal: ") + PathService.GoalLabel);
        }

        private static void Item(string[] args)
        {
            string fragment = Fragment(args);
            if (fragment.Length == 0)
            {
                Log(L.T("参数不足：用法 #item 名字片段", "not enough arguments: #item name fragment"));
                return;
            }

            if (!PathGoals.Item(fragment, out string label, out string message)) { Log(message); return; }
            Log(L.T("寻路目标：", "path goal: ") + label);
        }

        private static void Entity(string[] args)
        {
            string fragment = Fragment(args);
            if (fragment.Length == 0)
            {
                Log(L.T("参数不足：用法 #entity 名字片段", "not enough arguments: #entity name fragment"));
                return;
            }

            if (!PathGoals.Entity(fragment, out string label, out string message)) { Log(message); return; }
            Log(L.T("寻路目标：", "path goal: ") + label);
        }

        private static void Stop()
        {
            PathService.Stop();
            Log(L.T("寻路已停止", "pathfinding stopped"));
        }

        private static void Help()
        {
            Log(L.T("寻路命令（名字不区分大小写）：", "pathfinding commands (case-insensitive):"));
            Log("  #goto x y        " + L.T("走到格 (x, y)", "go to cell (x, y)"));
            Log("  #top            " + L.T("走到本层顶部", "go to the top row"));
            Log("  #bottom         " + L.T("走到本层底部", "go to the bottom row"));
            Log("  #item 名字片段   " + L.T("走到最近的匹配物品旁", "go next to the nearest matching item"));
            Log("  #entity 名字片段 " + L.T("走到最近的匹配生物旁", "go next to the nearest matching creature"));
            Log("  #stop           " + L.T("停止当前寻路", "stop the current search"));
            Log("  #help           " + L.T("显示这份列表", "show this list"));
        }

        /// <summary>args[1..] 重新拼成片段：物品/生物的名字里有空格（"dirty water"、"guard (Clone)"）。</summary>
        private static string Fragment(string[] args)
        {
            if (args.Length < 2) return "";
            return string.Join(" ", args, 1, args.Length - 1).Trim();
        }

        // ───────────────────────── 日志 ─────────────────────────

        private static MethodInfo _logToConsole;
        private static bool _logResolved;

        /// <summary>
        /// 用游戏自己的控制台记一行：LogToConsole 是 private，反射一次并缓存；取不到就退回模组日志
        /// （WorldLog.Info → BepInEx），绝不静默吞掉反馈。
        /// </summary>
        internal static void Log(string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            try
            {
                ConsoleScript console = ConsoleScript.instance;
                if (console != null)
                {
                    if (!_logResolved)
                    {
                        _logResolved = true;
                        _logToConsole = typeof(ConsoleScript).GetMethod("LogToConsole",
                            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                            null, new[] { typeof(string) }, null);
                        if (_logToConsole == null)
                            WorldLog.Info("[Path] 取不到 ConsoleScript.LogToConsole，退回模组日志");
                    }

                    if (_logToConsole != null)
                    {
                        _logToConsole.Invoke(console, new object[] { message });
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                WorldLog.Once("PathCommands.Log", e);
            }

            WorldLog.Info("[Path] " + message);
        }
    }

    /// <summary>
    /// 目标登记的唯一入口：面板（PathNav）与终端命令共用，越界 / 世界未就绪 / 找不到实例的文案只有一份。
    /// 越界必须显式拒绝 —— WorldGeneration.GetBlock 会静默 clamp，越界格看起来会「可走」。
    /// </summary>
    internal static class PathGoals
    {
        /// <summary>精确格目标（#goto / XY 页）。</summary>
        internal static bool Cell(int x, int y, out string message)
        {
            if (!PathWorldSeam.TryBounds(out int minX, out int maxX, out int minY, out int maxY))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (x < minX || x > maxX || y < minY || y > maxY)
            {
                message = L.T("坐标超出世界范围：x ", "out of world: x ") + minX + ".." + maxX
                        + L.T("，y ", ", y ") + minY + ".." + maxY;
                return false;
            }

            PathService.SetGoal(new GoalCell(x, y), L.T("格 ", "cell ") + x + "," + y);
            message = "";
            return true;
        }

        /// <summary>整行目标（#top / #bottom / 面板的两个行按钮）。</summary>
        internal static bool Row(int y, out string message)
        {
            if (!PathWorldSeam.TryBounds(out int minX, out int maxX, out int minY, out int maxY))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (y < minY || y > maxY)
            {
                message = L.T("行超出世界范围：y ", "row out of world: y ") + minY + ".." + maxY;
                return false;
            }

            PathService.SetGoal(new GoalRow(y), L.T("行 ", "row ") + y);
            message = "";
            return true;
        }

        /// <summary>
        /// 顶部 / 底部：世界的上下缘本身通常是实心岩石，直接拿 maxY-1 当目标会永远「无路径」。
        /// 这里沿玩家所在列从边缘往里找第一个「放得下且有落脚面」的格，作为真正能站上去的端点；
        /// 找不到（整列都是岩石）就明确失败，而不是给一个永远到不了的行目标。
        /// </summary>
        internal static bool Edge(bool top, out string message)
        {
            if (!PathWorldSeam.TryBounds(out int minX, out int maxX, out int minY, out int maxY))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (!PathWorldSeam.TryPlayerCell(out Vector2Int from))
            {
                message = L.T("找不到玩家位置", "player not found");
                return false;
            }

            IPathWorld world = PathWorldSeam.World;
            int x = Mathf.Clamp(from.x, minX, maxX);
            int y = top ? maxY - 1 : minY + 1;
            int step = top ? -1 : 1;
            int guard = 0;
            int found = int.MinValue;
            while (y >= minY && y <= maxY && guard++ < 4096)
            {
                if (world.KindOf(x, y) != CellKind.Solid && world.Fits(x, y, out _) && world.HasFooting(x, y))
                {
                    found = y;
                    break;
                }
                y += step;
            }

            if (found == int.MinValue)
            {
                message = L.T("这一列没有可站立的端点（整列都是岩石？）", "no standable edge cell in this column");
                return false;
            }

            PathService.SetGoal(new GoalCell(x, found),
                (top ? L.T("顶部 ", "top ") : L.T("底部 ", "bottom ")) + x + "," + found);
            message = "";
            return true;
        }

        /// <summary>已解析到格坐标的实例（面板点列表时用）：GoalNear(cell, 1)。</summary>
        internal static bool Near(Vector2Int cell, string label, out string resolved, out string message)
        {
            resolved = label ?? "";
            if (!PathWorldSeam.TryBounds(out int minX, out int maxX, out int minY, out int maxY))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (cell.x < minX || cell.x > maxX || cell.y < minY || cell.y > maxY)
            {
                message = L.T("目标实例在世界边界外", "target instance is outside the world");
                return false;
            }

            PathService.SetGoal(new GoalNear(cell.x, cell.y, 1), resolved);
            message = "";
            return true;
        }

        /// <summary>
        /// 物品 id 或名字片段 → 最近的匹配实例 → GoalNear(cell, 1)。
        /// 先按 Item::id / prefab 名精确命中（面板传的就是库里的 id），没有再退化成标签子串（#item 手输）。
        /// </summary>
        internal static bool Item(string token, out string label, out string message)
        {
            label = "";
            message = L.T("缺少物品名", "missing item name");
            if (string.IsNullOrEmpty(token)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 origin))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            EntityCache.Ensure();
            List<Entity> items = EntityCache.Items;
            int bestRank = int.MaxValue;
            float bestDistance = float.MaxValue;
            Vector2Int bestCell = default(Vector2Int);
            string bestLabel = "";

            for (int i = 0; i < items.Count; i++)
            {
                Transform t = items[i].Transform;
                if (t == null) continue;

                Item item = null;
                try { item = t.GetComponent<Item>(); }
                catch (Exception e) { WorldLog.Once("PathGoals.Item", e); }

                string prefab = StripClone(t.gameObject.name);
                int rank;
                if (item != null && string.Equals(item.id, token, StringComparison.OrdinalIgnoreCase)) rank = 0;
                else if (string.Equals(prefab, token, StringComparison.OrdinalIgnoreCase)) rank = 1;
                else if (Contains(items[i].Label, token)) rank = 2;
                else if (item != null && Contains(item.id, token)) rank = 3;
                else if (Contains(prefab, token)) rank = 4;
                else continue;

                float distance = ((Vector2)t.position - origin).sqrMagnitude;
                if (rank > bestRank || (rank == bestRank && distance >= bestDistance)) continue;

                Vector2Int cell;
                try { cell = PathWorldSeam.CellOf(t.position); }
                catch (Exception e) { WorldLog.Once("PathGoals.CellOf", e); continue; }

                bestRank = rank;
                bestDistance = distance;
                bestCell = cell;
                bestLabel = items[i].Label;
            }

            if (bestRank == int.MaxValue)
            {
                message = L.T("附近没有匹配的物品：", "no matching item nearby: ") + token;
                return false;
            }

            PathService.SetGoal(new GoalNear(bestCell.x, bestCell.y, 1), bestLabel);
            label = bestLabel;
            message = "";
            return true;
        }

        /// <summary>名字片段 → 最近的生物/敌对实例（合成标签与 ESP 显示同一份）。</summary>
        internal static bool Entity(string fragment, out string label, out string message)
        {
            label = "";
            message = L.T("缺少名字片段", "missing name fragment");
            if (string.IsNullOrEmpty(fragment)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 origin))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            EntityCache.Ensure();
            float best = float.MaxValue;
            Vector2Int cell = default(Vector2Int);
            string bestLabel = "";
            bool found = Nearest(EntityCache.Bodies, fragment, origin, ref best, ref cell, ref bestLabel);
            if (Nearest(EntityCache.Hostiles, fragment, origin, ref best, ref cell, ref bestLabel)) found = true;

            if (!found)
            {
                message = L.T("附近没有匹配的生物：", "no matching creature nearby: ") + fragment;
                return false;
            }

            PathService.SetGoal(new GoalNear(cell.x, cell.y, 1), bestLabel);
            label = bestLabel;
            message = "";
            return true;
        }

        private static bool Nearest(List<Entity> source, string fragment, Vector2 origin,
            ref float best, ref Vector2Int cell, ref string label)
        {
            bool hit = false;
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                string candidate = source[i].Label;
                if (t == null || string.IsNullOrEmpty(candidate) || !Contains(candidate, fragment)) continue;

                float distance = ((Vector2)t.position - origin).sqrMagnitude;
                if (hit && distance >= best) continue;

                Vector2Int candidateCell;
                try { candidateCell = PathWorldSeam.CellOf(t.position); }
                catch (Exception e) { WorldLog.Once("PathGoals.CellOf", e); continue; }

                best = distance;
                cell = candidateCell;
                label = candidate;
                hit = true;
            }
            return hit;
        }

        /// <summary>空片段一律不算命中（string.IndexOf("") == 0 会把全部实例都算成命中）。</summary>
        private static bool Contains(string text, string fragment)
            => !string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(fragment)
               && text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>prefab 名去掉 Unity 的实例后缀 " (Clone)"。</summary>
        private static string StripClone(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            const string spaced = " (Clone)";
            if (name.EndsWith(spaced, StringComparison.Ordinal)) return name.Substring(0, name.Length - spaced.Length);
            const string bare = "(Clone)";
            return name.EndsWith(bare, StringComparison.Ordinal)
                ? name.Substring(0, name.Length - bare.Length).TrimEnd()
                : name;
        }
    }
}
