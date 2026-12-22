using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using Live.Core;
using Live.GUI;
using Live.GUI.Hud;
using Live.Modules.Render;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 矿透：把玩家自定义的方块类型（非实体）在屏幕上描出轮廓 + 名字，屏幕外的目标在屏幕边缘画
    /// 方向箭头 + 距离，箭头样式与查找（Search）完全一致——两者共用 <see cref="HudArrow"/>，不复制第二份。
    ///
    /// 方块数据来源（AsmScan 复核，见报告）：
    ///   · WorldGeneration（public MonoBehaviour，public static WorldGeneration world，Awake 里 stsfld 自己）；
    ///     F private UInt16[,] worldBlocks 是方块 id 网格，公开读口是
    ///     `public UInt16 GetBlock(Vector2Int pos)`（内部 Math.Clamp 到 [0,width-1]/[0,height-1]，不会越界抛异常）
    ///     和 `public UInt16 GetBlock(Vector2Int)` / `GetBlock(Vector2)`；
    ///   · id → 名字/分组全部走 <see cref="BlockTable"/> 这一张表（唯一副本，带来源注释与自检，见那个类）：
    ///     id → Locale key 来自 `WorldGeneration::GetBlockInfo(UInt16)` 的 43 路 switch，名字字段是
    ///     `F public String BlockInfo::name`（= Locale::GetOther(key) 的返回值，和 PlayerCamera::HandleBlockHover
    ///     给方块 tooltip 用的是同一条路径）；分组是模组自己的 11 组，也只在 BlockTable 里写一次。
    ///     世界就绪后 BlockTable 会用真名与表逐条比对，不一致只记一条日志并把该 id 标成「未命名 #id」。
    ///   · 坐标换算直接用游戏自己的两个函数（IL 已核对）：`WorldToBlockPos(Vector2)` = (int)(x+halfWidth),
    ///     (int)(y+halfHeight)；`BlockToWorldPos(Vector2Int)` = (bx-halfWidth+0.5, by-halfHeight+0.5)，
    ///     即 BlockToWorldPos 返回的是方块**中心**，一格 = 1 世界单位（游戏自己的 hoverSquare 就是这么摆的：
    ///     Set_position(BlockToWorldPos(...)) + localScale = Vector3.one）。
    ///
    /// 性能：绝不每帧扫世界。命中集合按 0.5s（= EntityCache.RefreshInterval）重建一次，另外三种情况立即失效：
    /// 目标集合/半径改了、WorldGeneration 实例换了（换图/读档）、RegenerateWorld postfix 触发。
    /// 扫描范围是玩家周围 radius 格（默认 32，上限 64）与 [0,width-1]×[0,height-1] 的交集。
    /// </summary>
    public sealed class Xray : ModuleBase, IHudElement
    {
        private const float RebuildInterval = 0.5f;
        private const int ScanIdLimit = BlockTable.ScanLimit;
        private const int MaxHits = 512;
        private const int LabelFontBase = 10;
        private const float LabelWidthBase = 150f;

        internal static bool Active;
        private static bool _dirty = true;

        private struct Hit
        {
            public Vector2 World;
            public ushort Id;
            public float SqrDist;
        }

        private static readonly Comparison<Hit> ByNear = (a, b) => a.SqrDist.CompareTo(b.SqrDist);

        private readonly PickerWindow _window;
        private readonly ActionSetting _clear;
        private readonly TextSetting _targets;
        private readonly SliderSetting _radius;
        private readonly ColorSetting _color;
        private readonly SliderSetting _arrowLimit;
        private readonly BoolSetting _showNames;

        private readonly HashSet<int> _targetSet = new HashSet<int>();
        private readonly List<Hit> _hits = new List<Hit>();
        private readonly List<HudArrow.Hit> _arrows = new List<HudArrow.Hit>();

        private string _builtTargets;
        private float _builtRadius = float.NaN;
        private float _nextRebuild = float.NegativeInfinity;

        private GUIStyle _labelStyle;
        private float _lineWidth;
        private float _labelWidth;
        private float _labelHeight;

        public Xray()
        {
            // 目标方块改在 PickerWindow 里维护（分类 = BlockTable 的 11 组，添加/行尾 × 增删）。
            // 旧的 pickCategory / pickBlock 两级下拉不再写入，配置里已有的值原样保留。
            _targets = Add(new TextSetting("targets", L.K("xray_target_block_ids"), "34,35"));
            _targets.Visible = () => false; // 纯存储：id 以逗号分隔落盘，界面由选择器窗口维护
            _window = new PickerWindow("Xray", new BlockSource(this));
            Add(new ActionSetting("panel", PanelText, OpenPanel));
            _clear = Add(new ActionSetting("clear", ClearText, ClearTargets));
            _radius = Add(new SliderSetting("radius", L.K("xray_radius_blocks"), 32.0, 4.0, 64.0, 0));
            _color = Add(new ColorSetting("color", L.K("xray_outline_color"), Theme.Hex("#FF6BD6")));
            _arrowLimit = Add(new SliderSetting("arrowLimit", L.K("xray_offscreen_arrows"), 8.0, 1.0, 32.0, 0));
            _showNames = Add(new BoolSetting("showNames", L.K("xray_show_block_names"), true));
        }

        public override string Name => "Xray";

        public override string DisplayName => L.K("xray");

        public override string Description => L.K("tooltip_xray");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            _dirty = true;
            HudLayer.Register(this);
        }

        public override void OnDisable()
        {
            Active = false;
            HudLayer.Unregister(this);
            _window.Close();
            _hits.Clear();
            _arrows.Clear();
        }

        public override void OnUpdate()
        {
            if (!Active) return;
            try
            {
                Rebuild();
            }
            catch (Exception e) { MiscLog.Once("Xray.OnUpdate", e); }
        }

        public bool Visible => Active && _hits.Count > 0;

        internal static void Invalidate() => _dirty = true;

        // ───────────────────────── 目标选择面板（分类 = BlockTable 的 11 组）─────────────────────────

        /// <summary>设置弹层里的入口：显示当前目标数（先把 targets 解析一遍，模块关着也准）。</summary>
        private string PanelText()
        {
            ParseTargets(_targets.Value);
            return L.K("xray_target_block_ids") + "（" + _targetSet.Count + "）";
        }

        private void OpenPanel() => _window.Toggle();

        private string ClearText()
            => L.K("xray_clear") + " (" + _targetSet.Count + ")";

        private void ClearTargets()
        {
            _targetSet.Clear();
            _targets.Value = string.Empty; // Changed → 自动落盘；下一拍 Rebuild 按字符串比对重新解析
            _dirty = true;
        }

        private void ParseTargets(string raw)
        {
            _targetSet.Clear();
            if (string.IsNullOrEmpty(raw)) return;
            string[] parts = raw.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i].Trim(), out int id)) continue;
                if (id <= 0 || id >= ScanIdLimit) continue;
                _targetSet.Add(id);
            }
        }

        // ───────────────────────── 命中集合（0.5s 冷却 + 失效位）─────────────────────────

        private void Rebuild()
        {
            BlockTable.Refresh();

            string raw = _targets.Value;
            if (!string.Equals(raw, _builtTargets, StringComparison.Ordinal))
            {
                _builtTargets = raw;
                ParseTargets(raw);
                _dirty = true;
            }

            float radius = _radius.ValueF;
            if (!Mathf.Approximately(radius, _builtRadius))
            {
                _builtRadius = radius;
                _dirty = true;
            }

            float now = Time.unscaledTime;
            if (!_dirty && now < _nextRebuild) return;
            _nextRebuild = now + RebuildInterval;
            _dirty = false;

            _hits.Clear();
            if (_targetSet.Count == 0) return;

            WorldGeneration world = WorldGeneration.world;
            if (world == null || !world.worldExists || world.generatingWorld) return;

            Body player = EntityCache.PlayerBody;
            if (player == null) return;
            Vector2 playerPos = player.transform.position;
            Vector2Int center = world.WorldToBlockPos(playerPos);

            int r = Mathf.Max(1, Mathf.RoundToInt(radius));
            int x0 = Mathf.Max(0, center.x - r);
            int x1 = Mathf.Min((int)world.width - 1, center.x + r);
            int y0 = Mathf.Max(0, center.y - r);
            int y1 = Mathf.Min((int)world.height - 1, center.y + r);

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    ushort id = world.GetBlock(new Vector2Int(x, y));
                    if (!_targetSet.Contains(id)) continue;

                    Vector2 world2d = world.BlockToWorldPos(new Vector2Int(x, y));
                    Vector2 delta = world2d - playerPos;
                    _hits.Add(new Hit { World = world2d, Id = id, SqrDist = delta.sqrMagnitude });
                }
            }

            if (_hits.Count > MaxHits)
            {
                _hits.Sort(ByNear);
                _hits.RemoveRange(MaxHits, _hits.Count - MaxHits);
            }
        }

        // ───────────────────────── 绘制 ─────────────────────────

        public void Draw()
        {
            if (!Active || _hits.Count == 0) return;
            BlockTable.Refresh();

            Camera cam = Camera.main;
            if (cam == null) return;

            float scale = Theme.Scale;
            _lineWidth = Mathf.Max(1f, scale);
            _labelWidth = LabelWidthBase * scale;
            int font = Mathf.Max(6, Mathf.RoundToInt(LabelFontBase * scale));
            _labelStyle = GuiStyles.Get(TextAnchor.MiddleCenter, font);
            _labelHeight = GuiStyles.LineHeightFor(font);

            Color color = _color.Value;
            bool names = _showNames.Value;
            int screenWidth = Screen.width;
            int screenHeight = Screen.height;
            Vector2 screenCenter = new Vector2(screenWidth * 0.5f, screenHeight * 0.5f);
            int limit = (int)Math.Round(_arrowLimit.Value);

            Body player = EntityCache.PlayerBody;
            Vector3 origin = player != null ? player.transform.position : cam.transform.position;

            _arrows.Clear();

            for (int i = 0; i < _hits.Count; i++)
            {
                Hit hit = _hits[i];
                Vector3 world = hit.World;
                if (!WorldProject.TryProject(cam, world, out Vector2 screen))
                {
                    PushArrow(cam, hit, origin);
                    continue;
                }

                // BlockToWorldPos 给的是方块中心，一格 = 1 世界单位 ⇒ 半格 = 0.5；中心 + (0.5,0) 的投影差量
                // （像素长度，正交相机下两轴同尺度且与相机旋转无关）现在在 WorldProject.HalfCellPixels。
                float half = WorldProject.HalfCellPixels(cam, world);

                Rect rect = new Rect(screen.x - half, screen.y - half, half * 2f, half * 2f);
                if (rect.xMax < 0f || rect.xMin > screenWidth || rect.yMax < 0f || rect.yMin > screenHeight)
                {
                    PushArrow(cam, hit, origin);
                    continue;
                }

                global::Live.GUI.Draw.Border(rect, color, _lineWidth);
                if (names && half >= 4f * scale)
                {
                    global::Live.GUI.Draw.Text(
                        new Rect(rect.center.x - _labelWidth * 0.5f, rect.yMax + 1f, _labelWidth, _labelHeight),
                        BlockTable.Name(hit.Id),
                        _labelStyle,
                        color);
                }
            }

            if (_arrows.Count > limit)
            {
                _arrows.Sort(HudArrow.ByDistance);
                _arrows.RemoveRange(limit, _arrows.Count - limit);
            }

            for (int i = 0; i < _arrows.Count; i++)
                HudArrow.Draw(_arrows[i], screenCenter, color, _labelStyle, _labelWidth, _labelHeight);
        }

        private void PushArrow(Camera cam, Hit hit, Vector3 origin)
        {
            Vector3 world = hit.World;
            _arrows.Add(new HudArrow.Hit
            {
                Dir = WorldProject.ArrowDirection(cam, world),
                Distance = Vector3.Distance(origin, world),
                Label = BlockTable.Name(hit.Id)
            });
        }

        /// <summary>世界重建后立刻丢弃旧命中（世界数组被换掉，旧坐标会指到新地形上）。</summary>
        [HarmonyPatch(typeof(WorldGeneration), "RegenerateWorld")]
        internal static class RegenerateWorldPatch
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (!Active) return;
                _dirty = true;
            }
        }

        // ───────────────────────── 数据源（分类 = BlockTable 的 11 组）─────────────────────────

        /// <summary>
        /// 目标方块的数据源：候选 = BlockTable 的 11 组，已添加列表 = 隐藏的 targets（逗号串，
        /// 默认 "34,35" 与写入格式完全不变）。名单型：没有耐久 / 数量 / 放置，「确认」显示「完成」并关窗。
        /// </summary>
        private sealed class BlockSource : PickerListSource
        {
            private const int MaxEntries = 400;

            private readonly Xray _owner;

            internal BlockSource(Xray owner)
                : base(() => owner._targets.Value,
                       raw =>
                       {
                           owner._targets.Value = raw; // Changed → 自动落盘
                           _dirty = true;              // 下一拍 Rebuild 按字符串比对重新解析
                       })
            {
                _owner = owner;
            }

            public override string Title => L.K("xray_target_block_ids");

            /// <summary>方块名表版本（世界/语言/自检结果变化时 +1）与界面语言的混合。</summary>
            public override int Revision
            {
                get
                {
                    BlockTable.Refresh();
                    return (BlockTable.Version * 397) ^ (int)L.Language;
                }
            }

            public override IReadOnlyList<PickerCategory> Categories
            {
                get
                {
                    BlockTable.Refresh();
                    List<PickerCategory> list = new List<PickerCategory>(BlockTable.GroupCount);
                    for (int group = 0; group < BlockTable.GroupCount; group++)
                    {
                        int[] ids = BlockTable.IdsOfGroup(group);
                        if (ids == null || ids.Length == 0) continue;
                        list.Add(new PickerCategory { Id = GroupId(group), Display = BlockTable.GroupLabel(group) });
                    }
                    return list;
                }
            }

            public override void Search(string query, string category, List<PickerEntry> results)
            {
                if (results == null) return;

                BlockTable.Refresh();
                string q = query == null ? string.Empty : query.Trim();

                for (int group = 0; group < BlockTable.GroupCount && results.Count < MaxEntries; group++)
                {
                    if (!string.IsNullOrEmpty(category) &&
                        !string.Equals(GroupId(group), category, StringComparison.Ordinal)) continue;

                    int[] ids = BlockTable.IdsOfGroup(group);
                    if (ids == null) continue;

                    for (int i = 0; i < ids.Length && results.Count < MaxEntries; i++)
                    {
                        string id = ids[i].ToString(CultureInfo.InvariantCulture);
                        string display = BlockTable.Label(ids[i]);
                        if (q.Length > 0 && !Matches(id, display, q)) continue;
                        results.Add(new PickerEntry { Id = id, Display = display });
                    }
                }
            }

            private static bool Matches(string id, string display, string query)
            {
                if (display != null && display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return id != null && id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            public override string[] Details(string id)
            {
                BlockTable.Refresh();
                List<string> lines = new List<string>(4);
                lines.Add(DisplayOf(id));
                lines.Add(L.K("picker_detail_id") + "：" + (id ?? string.Empty));

                int blockId;
                if (int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out blockId))
                {
                    for (int group = 0; group < BlockTable.GroupCount; group++)
                    {
                        int[] ids = BlockTable.IdsOfGroup(group);
                        if (ids == null) continue;
                        for (int i = 0; i < ids.Length; i++)
                        {
                            if (ids[i] != blockId) continue;
                            lines.Add(L.K("picker_detail_category") + "：" + BlockTable.GroupLabel(group));
                            return lines.ToArray();
                        }
                    }
                }

                return lines.ToArray();
            }

            protected override string DisplayOf(string id)
            {
                int blockId;
                return int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out blockId)
                    ? BlockTable.Label(blockId)
                    : (id ?? string.Empty);
            }

            /// <summary>分类 id 用组序号（落盘稳定），显示名才是本地化的组名。</summary>
            private static string GroupId(int group) => "g" + group.ToString(CultureInfo.InvariantCulture);
        }
    }
}
