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

            List<string> output = new List<string>(4);
            try
            {
                Execute(args, output);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathCommands.Execute", e);
                output.Add(L.T("命令执行失败：", "command failed: ") + e.Message);
            }

            // 逐行落进游戏控制台：与旧的逐行日志同一形态（#help 的列表尤其需要多行）。
            for (int i = 0; i < output.Count; i++) Log(output[i]);

            // 无论成功失败都不交回游戏：交回去只会多一行 "<color=orange>Invalid command"。
            return false;
        }

        /// <summary>
        /// 面板内命令行的入口：切分规则与终端同一套（空白 + RemoveEmptyEntries），解析与执行也走同一个
        /// Execute，所以「面板里能跑什么」与「终端里 # 能跑什么」不会漂移。
        /// 面板允许省略开头的 #（终端里 # 是必须的：不带 # 的是游戏自己的命令，绝不能抢）。
        /// </summary>
        internal static bool TryExecuteLine(string line, out string message)
        {
            message = "";
            string[] args = Split(line);
            if (args.Length == 0)
            {
                message = L.T("命令为空", "empty command");
                return false;
            }

            if (args[0][0] != '#') args[0] = "#" + args[0];

            List<string> output = new List<string>(4);
            bool ok;
            try
            {
                ok = Execute(args, output);
            }
            catch (Exception e)
            {
                WorldLog.Once("PathCommands.TryExecuteLine", e);
                output.Add(L.T("命令执行失败：", "command failed: ") + e.Message);
                ok = false;
            }

            message = string.Join("\n", output);
            return ok;
        }

        /// <summary>
        /// 与 ConsoleScript::ExecuteCommand 的 Split(' ', RemoveEmptyEntries) 同一口径（PATHFINDING.md 2.7），
        /// 面板里额外吞掉 Tab —— 唯一区别只在「谁切分」，后面的解析完全共用。
        /// </summary>
        private static string[] Split(string line)
        {
            if (string.IsNullOrEmpty(line)) return new string[0];
            return line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// 唯一的解析点：args[0] 是 "#名字"（大小写不敏感），其余是参数；结果按行追加到 output。
        /// 返回值只表示「命令被识别并执行成功」，文案留在 output 里（终端逐行打印，面板整体显示）。
        /// </summary>
        private static bool Execute(string[] args, List<string> output)
        {
            string name = args[0].TrimStart('#').ToLowerInvariant();
            if (name.Length == 0)
            {
                output.Add(L.T("空命令名", "empty command name"));
                return false;
            }

            if (!Baritone.Active && name != "help" && name != "stop")
            {
                output.Add(L.T("寻路模块未启用：先在世界分类里打开「寻路」（Baritone）",
                               "pathfinder module is off: enable Pathfinder under World first"));
                return false;
            }

            switch (name)
            {
                case "goto": return Goto(args, output);
                case "top": return Row(true, output);
                case "bottom": return Row(false, output);
                case "item": return Item(args, output);
                case "entity": return Entity(args, output);
                case "stop": return Stop(output);
                case "help": return Help(output);
                case "cells": return Cells(args, output);
                default:
                    output.Add(L.T("未知命令 #", "unknown command #") + name + "，" + L.T("输入 #help 查看列表", "type #help"));
                    return false;
            }
        }

        private static bool Goto(string[] args, List<string> output)
        {
            if (args.Length < 3)
            {
                output.Add(L.T("参数不足：用法 #goto x y", "not enough arguments: #goto x y"));
                return false;
            }

            if (!int.TryParse(args[1], out int x) || !int.TryParse(args[2], out int y))
            {
                output.Add(L.T("#goto 需要两个整数：x y", "#goto needs two integers: x y"));
                return false;
            }

            if (!PathGoals.Cell(x, y, out string message)) { output.Add(message); return false; }
            output.Add(L.T("寻路目标：格 ", "path goal: cell ") + x + "," + y);
            return true;
        }

        private static bool Row(bool top, List<string> output)
        {
            // 与面板「顶部 / 底部」同一口径：沿玩家所在列找第一个站得住的端点格（不是世界边界那一行）。
            if (!PathGoals.Edge(top, out string message)) { output.Add(message); return false; }
            output.Add(L.T("寻路目标：", "path goal: ") + PathService.GoalLabel);
            return true;
        }

        private static bool Item(string[] args, List<string> output)
        {
            string fragment = Fragment(args);
            if (fragment.Length == 0)
            {
                output.Add(L.T("参数不足：用法 #item 名字片段", "not enough arguments: #item name fragment"));
                return false;
            }

            if (!PathGoals.Item(fragment, out string label, out string message)) { output.Add(message); return false; }
            output.Add(L.T("寻路目标：", "path goal: ") + label);
            if (Baritone.FollowEnabled)
                output.Add(L.T("跟随已开启：到达后自动切到同类里最近的下一个（#stop 结束）",
                               "follow on: after arriving, switch to the nearest next one (#stop ends)"));
            return true;
        }

        private static bool Entity(string[] args, List<string> output)
        {
            string fragment = Fragment(args);
            if (fragment.Length == 0)
            {
                output.Add(L.T("参数不足：用法 #entity 名字片段", "not enough arguments: #entity name fragment"));
                return false;
            }

            if (!PathGoals.Entity(fragment, out string label, out string message)) { output.Add(message); return false; }
            output.Add(L.T("寻路目标：", "path goal: ") + label);
            if (Baritone.FollowEnabled)
                output.Add(L.T("跟随已开启：到达后自动切到同类里最近的下一个（#stop 结束）",
                               "follow on: after arriving, switch to the nearest next one (#stop ends)"));
            return true;
        }

        private static bool Stop(List<string> output)
        {
            Baritone.FollowCancel();
            PathService.Stop();
            output.Add(L.T("寻路已停止", "pathfinding stopped"));
            return true;
        }

        /// <summary>
        /// #cells [半径]：把玩家周围 (2r+1)² 格的判据摊成一张 ASCII 图打进日志（默认 r=12）。
        /// 这是给"明明能走却算不出来/还在挖"用的现场取证：一眼能看出挡住的是实心墙、放不下的碰撞箱、
        /// 还是悬空无落脚。图例：@ 你 / # 可挖实心 / X 不可挖实心 / ! 危险 / x 放不下 / . 站得住 / 空格 可通过但悬空。
        /// </summary>
        private static bool Cells(string[] args, List<string> output)
        {
            int radius = 12;
            if (args.Length > 1 && int.TryParse(args[1], out int parsed)) radius = parsed;
            radius = Mathf.Clamp(radius, 4, 40);

            IPathWorld world = PathWorldSeam.World;
            if (world == null) { output.Add(L.T("世界未就绪", "world not ready")); return false; }
            if (!PathWorldSeam.TryPlayerCell(out Vector2Int from))
            {
                output.Add(L.T("找不到玩家位置", "player not found"));
                return false;
            }

            DumpCells(from, radius);
            output.Add(L.T("已把半径 ", "dumped radius ") + radius + L.T(" 格的判据图写进日志（图例见 #help）",
                " cells to the log (legend in #help)"));
            return true;
        }

        /// <summary>判据图的真正实现：调用方给起点格与半径，逐行写进日志。诊断与 #cells 共用同一份。</summary>
        internal static void DumpCells(Vector2Int from, int radius)
        {
            IPathWorld world = PathWorldSeam.World;
            if (world == null) return;

            for (int y = from.y + radius; y >= from.y - radius; y--)
            {
                var line = new System.Text.StringBuilder(radius * 2 + 8);
                line.Append("[Path] cells y=").Append(y).Append(' ');
                for (int x = from.x - radius; x <= from.x + radius; x++)
                {
                    if (x == from.x && y == from.y) { line.Append('@'); continue; }
                    if (world.KindOf(x, y) == CellKind.Solid)
                    {
                        line.Append(world.IsBreakable(x, y) ? '#' : 'X');
                        continue;
                    }
                    if (world.DangerAt(x, y) > 0.01f) { line.Append('!'); continue; }
                    if (!world.Fits(x, y, out _)) { line.Append('x'); continue; }
                    line.Append(world.HasFooting(x, y) ? '.' : ' ');
                }
                WorldLog.Info(line.ToString());
            }
        }

        private static bool Help(List<string> output)
        {
            output.Add(L.T("寻路命令（名字不区分大小写）：", "pathfinding commands (case-insensitive):"));
            output.Add("  #goto x y        " + L.T("走到格 (x, y)", "go to cell (x, y)"));
            output.Add("  #top            " + L.T("走到本层顶部", "go to the top row"));
            output.Add("  #bottom         " + L.T("走到本层底部", "go to the bottom row"));
            output.Add("  #item 名字片段   " + L.T("走到最近的匹配物品旁（到达后跟随下一个）", "go next to the nearest matching item (then follow)"));
            output.Add("  #entity 名字片段 " + L.T("走到最近的匹配生物旁（到达后跟随下一个）", "go next to the nearest matching creature (then follow)"));
            output.Add("  #stop           " + L.T("停止当前寻路 / 跟随", "stop the current search / follow"));
            output.Add("  #help           " + L.T("显示这份列表", "show this list"));
            output.Add("  #cells [半径]   " + L.T("把周围判据图打进日志（@ 你 / # 可挖 / X 不可挖 / ! 危险 / x 放不下 / . 可站 / 空格 悬空）",
                "dump nearby cell criteria to the log (@ you / # breakable / X not / ! danger / x no-fit / . standable / blank airborne)"));
            return true;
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

            Baritone.FollowCancel();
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

            Baritone.FollowCancel();
            PathService.SetGoal(new GoalRow(y), L.T("行 ", "row ") + y);
            message = "";
            return true;
        }

        /// <summary>
        /// 顶部 / 底部：行选取交给 PathService.TryPickEdgeRow（整行判据，不再要求玩家所在列可站），
        /// 目标登记成 GoalRow —— 整行都是目标，A* 在行内任意一格「放得下且站得住」就算到达
        /// （Baritone 的 GoalYLevel 同义）。世界上下缘本身通常是实心岩石，所以行是往里扫出来的。
        /// </summary>
        internal static bool Edge(bool top, out string message)
        {
            if (!PathService.TryPickEdgeRow(top, out int row, out message)) return false;

            Baritone.FollowCancel();
            PathService.SetGoal(new GoalRow(row),
                (top ? L.T("顶部第 ", "top row ") : L.T("底部第 ", "bottom row ")) + row + L.T(" 行", ""));
            message = "";
            return true;
        }

        /// <summary>
        /// 已解析到格的候选：首次选择与跟随切换共用同一份数据。
        /// Transform 用来判「目标对象还在不在」，Id 给去重当键，Rank 只对物品有意义。
        /// </summary>
        internal struct PathTarget
        {
            internal Transform Transform;
            internal string Label;
            internal Vector2Int Cell;
            internal int Id;
            internal float DistanceSq;
        }

        /// <summary>
        /// 物品 id 或名字片段 → 最近且未到过的匹配实例。
        /// 同名多实例时按「匹配等级 → 距离 → 实例 id」挑第一个（等级表见 ItemRank），
        /// 这样面板传的库内 id 永远优先于手输片段的模糊命中。
        /// </summary>
        internal static bool Item(string token, out string label, out string message)
        {
            label = "";
            message = L.T("缺少物品名", "missing item name");
            if (string.IsNullOrEmpty(token)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 _))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (!NearestItem(token, null, null, out PathTarget target))
            {
                message = L.T("附近没有匹配的物品：", "no matching item nearby: ") + token;
                return false;
            }

            PathService.SetGoal(new GoalNear(target.Cell.x, target.Cell.y, Baritone.FollowRadius), target.Label);
            Baritone.FollowItem(token, target.Label, target.Transform, target.Cell);
            label = target.Label;
            message = "";
            return true;
        }

        /// <summary>同类物品里的下一个候选：跳过到过的实例 id 与到过的格（同一格上的多个实例算一个停靠点）。</summary>
        internal static bool NearestItem(string token, HashSet<int> skipIds, HashSet<Vector2Int> skipCells,
            out PathTarget target)
        {
            target = default(PathTarget);
            if (string.IsNullOrEmpty(token)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 origin)) return false;

            EntityCache.Ensure();
            List<Entity> items = EntityCache.Items;
            if (items == null) return false;

            int bestRank = int.MaxValue;
            bool hit = false;
            for (int i = 0; i < items.Count; i++)
            {
                Transform t = items[i].Transform;
                if (t == null) continue;

                int rank = ItemRank(items[i], t, token);
                if (rank < 0 || rank > bestRank) continue;

                int id = t.GetInstanceID();
                if (skipIds != null && skipIds.Contains(id)) continue;

                Vector2Int cell;
                try { cell = PathWorldSeam.CellOf(t.position); }
                catch (Exception e) { WorldLog.Once("PathGoals.CellOf", e); continue; }
                if (skipCells != null && skipCells.Contains(cell)) continue;

                float distance = ((Vector2)t.position - origin).sqrMagnitude;
                if (hit && rank == bestRank)
                {
                    if (distance > target.DistanceSq) continue;
                    if (distance == target.DistanceSq && id >= target.Id) continue;
                }

                target.Transform = t;
                target.Label = items[i].Label;
                target.Cell = cell;
                target.Id = id;
                target.DistanceSq = distance;
                bestRank = rank;
                hit = true;
            }
            return hit;
        }

        /// <summary>
        /// 物品匹配等级（越小越优先）：0 = Item::id 精确，1 = prefab 名精确（面板传的就是库里的 id），
        /// 2 = 显示名子串，3 = id 子串，4 = prefab 子串；-1 = 不匹配。
        /// </summary>
        private static int ItemRank(Entity entity, Transform t, string token)
        {
            Item item = null;
            try { item = t.GetComponent<Item>(); }
            catch (Exception e) { WorldLog.Once("PathGoals.Item", e); }

            string prefab = StripClone(t.gameObject.name);
            if (item != null && string.Equals(item.id, token, StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(prefab, token, StringComparison.OrdinalIgnoreCase)) return 1;
            if (Contains(entity.Label, token)) return 2;
            if (item != null && Contains(item.id, token)) return 3;
            if (Contains(prefab, token)) return 4;
            return -1;
        }

        /// <summary>名字片段 → 最近的生物/敌对实例（合成标签与 ESP 显示同一份，玩家自己永远不算候选）。</summary>
        internal static bool Entity(string fragment, out string label, out string message)
        {
            label = "";
            message = L.T("缺少名字片段", "missing name fragment");
            if (string.IsNullOrEmpty(fragment)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 _))
            {
                message = L.T("世界未就绪", "world not ready");
                return false;
            }

            if (!NearestEntity(fragment, null, null, out PathTarget target))
            {
                message = L.T("附近没有匹配的生物：", "no matching creature nearby: ") + fragment;
                return false;
            }

            PathService.SetGoal(new GoalNear(target.Cell.x, target.Cell.y, Baritone.FollowRadius), target.Label);
            Baritone.FollowEntity(fragment, target.Label, target.Transform, target.Cell);
            label = target.Label;
            message = "";
            return true;
        }

        /// <summary>同类生物里的下一个候选：Bodies 与 Hostiles 一起比，按距离升序、距离相同按实例 id。</summary>
        internal static bool NearestEntity(string fragment, HashSet<int> skipIds, HashSet<Vector2Int> skipCells,
            out PathTarget target)
        {
            target = default(PathTarget);
            if (string.IsNullOrEmpty(fragment)) return false;
            if (!PathWorldSeam.TryPlayerFoot(out Vector2 origin)) return false;

            EntityCache.Ensure();
            EntityCache.EnsureHostiles();
            int bestId = int.MaxValue;
            bool hit = false;
            Consider(EntityCache.Bodies, fragment, origin, skipIds, skipCells, ref target, ref bestId, ref hit);
            Consider(EntityCache.Hostiles, fragment, origin, skipIds, skipCells, ref target, ref bestId, ref hit);
            return hit;
        }

        private static void Consider(List<Entity> source, string fragment, Vector2 origin,
            HashSet<int> skipIds, HashSet<Vector2Int> skipCells,
            ref PathTarget target, ref int bestId, ref bool hit)
        {
            if (source == null) return;
            Body self = EntityCache.PlayerBody;
            for (int i = 0; i < source.Count; i++)
            {
                Transform t = source[i].Transform;
                string label = source[i].Label;
                if (t == null || string.IsNullOrEmpty(label)) continue;
                if (self != null && ReferenceEquals(source[i].Body, self)) continue;
                if (!Contains(label, fragment)) continue;

                int id = t.GetInstanceID();
                if (skipIds != null && skipIds.Contains(id)) continue;

                Vector2Int cell;
                try { cell = PathWorldSeam.CellOf(t.position); }
                catch (Exception e) { WorldLog.Once("PathGoals.CellOf", e); continue; }
                if (skipCells != null && skipCells.Contains(cell)) continue;

                float distance = ((Vector2)t.position - origin).sqrMagnitude;
                if (hit)
                {
                    if (distance > target.DistanceSq) continue;
                    if (distance == target.DistanceSq && id >= bestId) continue;
                }

                target.Transform = t;
                target.Label = label;
                target.Cell = cell;
                target.Id = id;
                target.DistanceSq = distance;
                bestId = id;
                hit = true;
            }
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
