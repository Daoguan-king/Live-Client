using System;
using System.Collections.Generic;
using System.Text;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 方块 id 的唯一权威表：id → 本地化 key、中英文名、透视分组。矿透（Xray）的 id 数字与 11 组分组
    /// 全部来自这里，别处不再出现第二份。
    ///
    /// 数据来源（复核方法写在这里，不要靠记忆改数字）：
    ///   · id → 本地化 key：`WorldGeneration::GetBlockInfo(UInt16)` 的 43 路 switch
    ///     （IL_0001 switch 43 个目标；每个分支 = newobj BlockInfo → ldstr "&lt;key&gt;" → call Locale::GetOther
    ///     → stfld BlockInfo::name，再填 health/hitsound/stepsound/sleep 后 ret）。复核命令：
    ///       $env:ASM='&lt;游戏&gt;\CasualtiesUnknown_Data\Managed\Assembly-CSharp.dll'
    ///       Tools/AsmScan/bin/Release/net8.0/AsmScan.exe il 'WorldGeneration::GetBlockInfo' 4000
    ///     43 个紧跟 Locale::GetOther 的 ldstr 按出现顺序就是 id 0..42（0 = air，1 = lightrock … 42 = indestructiblealloy）。
    ///   · 中英文名：游戏自带 CasualtiesUnknown_Data/Lang/zh-CN.json 与 EN.json 的 other.&lt;key&gt;
    ///     （BlockInfo::name 就是 Locale::GetOther(key) 的返回值，装备/方块 tooltip 走的同一条路）。
    ///   · 分组：游戏没有分组字段，这 11 组是模组按 wiki 的岩层/矿物/植物习惯分出来的；组内按 id 升序。
    ///
    /// 自检（id 重排怎么发现）：世界就绪后第一次取名字时，把游戏的 `GetBlockInfo(id).name` 与
    /// `Locale.GetOther(row.Key)`（当前游戏语言的期望译文，与 BlockInfo.name 同源）逐条比对；
    /// 取不到译文时退回表里的 Zh/En。不相等 = 游戏改了 id 顺序（名字会整体错位，旧代码只会显示错名字、不报错）；此时
    ///   · 只记一条日志（附前几条「id key → 实际名字」差异，以及表外的 43..63 新 id）；
    ///   · 把该 id 标成 drift，界面下拉框/按钮显示「未命名 #id」，不显示错误的名字。
    /// 比对只在世界实例/游戏语言变化时做一次，每帧只做两次引用比较与一次字符串比较，不扫世界。
    ///
    /// 显示名与自检分开：Name/Label/GroupLabel 按我们的界面语言 L.Language 取表内 Zh/En（L.T），
    /// 切界面语言当场生效、不需要重载场景或切游戏语言；游戏 Locale 只用于上面的自检（ExpectedName）。
    /// </summary>
    internal static class BlockTable
    {
        /// <summary>扫 id 的上限（与旧 Xray 一致）：游戏当前到 42，留出余量给表外新 id 的检测。</summary>
        internal const int ScanLimit = 64;

        /// <summary>表内最大 id（42 = indestructiblealloy）。</summary>
        internal const int MaxId = 42;

        private const int NoGroup = -1;
        private const int Ores = 0;
        private const int Rock = 1;
        private const int DeepRock = 2;
        private const int Hazard = 3;
        private const int Soil = 4;
        private const int Ice = 5;
        private const int Plant = 6;
        private const int Fungus = 7;
        private const int Building = 8;
        private const int Material = 9;
        private const int Debris = 10;

        internal sealed class Row
        {
            internal int Id;
            internal string Key;
            internal string Zh;
            internal string En;
            internal int Group;
        }

        internal sealed class Group
        {
            internal string Zh;
            internal string En;
            internal int[] Ids;
        }

        /// <summary>分组顺序 = 下拉框里的顺序；Ids 在静态构造里由 Rows 的 Group 字段汇总（分组只写一次）。</summary>
        private static readonly Group[] Groups =
        {
            new Group { Zh = "矿物", En = "Ores" },
            new Group { Zh = "常见岩层", En = "Rock" },
            new Group { Zh = "深层岩层", En = "Deep rock" },
            new Group { Zh = "危险方块", En = "Hazard" },
            new Group { Zh = "沙土", En = "Soil" },
            new Group { Zh = "冰雪", En = "Ice" },
            new Group { Zh = "植物", En = "Plant" },
            new Group { Zh = "菌类", En = "Fungus" },
            new Group { Zh = "建材", En = "Building" },
            new Group { Zh = "材质", En = "Material" },
            new Group { Zh = "杂物", En = "Debris" }
        };

        /// <summary>id 升序（索引即 id 的查找顺序由 _byId 承担），key 与名字见类注释的复核方法。</summary>
        private static readonly Row[] Rows =
        {
            new Row { Id = 0, Key = "air", Zh = "空气", En = "Air", Group = NoGroup },
            new Row { Id = 1, Key = "lightrock", Zh = "轻质岩", En = "Light rock", Group = Rock },
            new Row { Id = 2, Key = "gravel", Zh = "砾石", En = "Gravel", Group = Rock },
            new Row { Id = 3, Key = "scrappile", Zh = "废料堆", En = "Scrap pile", Group = Debris },
            new Row { Id = 4, Key = "trashpile", Zh = "垃圾堆", En = "Trash pile", Group = Debris },
            new Row { Id = 5, Key = "concretetile", Zh = "混凝土块", En = "Concrete tile", Group = Building },
            new Row { Id = 6, Key = "steeltile", Zh = "钢块", En = "Steel tile", Group = Building },
            new Row { Id = 7, Key = "glass", Zh = "玻璃", En = "Glass", Group = Material },
            new Row { Id = 8, Key = "rubber", Zh = "橡胶", En = "Rubber", Group = Material },
            new Row { Id = 9, Key = "plastic", Zh = "塑料", En = "Plastic", Group = Material },
            new Row { Id = 10, Key = "heatresistantalloy", Zh = "耐热合金", En = "Heat-resistant alloy", Group = Material },
            new Row { Id = 11, Key = "wood", Zh = "木材", En = "Wood", Group = Building },
            new Row { Id = 12, Key = "sand", Zh = "沙子", En = "Sand", Group = Soil },
            new Row { Id = 13, Key = "sandstone", Zh = "砂岩", En = "Sandstone", Group = Rock },
            new Row { Id = 14, Key = "infinirock", Zh = "无限岩", En = "Infinirock", Group = DeepRock },
            new Row { Id = 15, Key = "clay", Zh = "黏土", En = "Clay", Group = Soil },
            new Row { Id = 16, Key = "soil", Zh = "土壤", En = "Soil", Group = Soil },
            new Row { Id = 17, Key = "granite", Zh = "花岗岩", En = "Granite", Group = Rock },
            new Row { Id = 18, Key = "marble", Zh = "大理岩", En = "Marble", Group = Rock },
            new Row { Id = 19, Key = "limestone", Zh = "石灰岩", En = "Limestone", Group = Rock },
            new Row { Id = 20, Key = "bricks", Zh = "砖块", En = "Bricks", Group = Building },
            new Row { Id = 21, Key = "scaffolding", Zh = "脚手架", En = "Scaffolding", Group = Building },
            new Row { Id = 22, Key = "toxirock", Zh = "辐蚀岩", En = "Toxirock", Group = Hazard },
            new Row { Id = 23, Key = "grass", Zh = "青翠植被", En = "Verdure", Group = Plant },
            new Row { Id = 24, Key = "log", Zh = "原木", En = "Log", Group = Plant },
            new Row { Id = 25, Key = "leaves", Zh = "树叶", En = "Leaves", Group = Plant },
            new Row { Id = 26, Key = "snow", Zh = "雪", En = "Snow", Group = Ice },
            new Row { Id = 27, Key = "ice", Zh = "冰", En = "Ice", Group = Ice },
            new Row { Id = 28, Key = "thinice", Zh = "薄冰", En = "Thin ice", Group = Ice },
            new Row { Id = 29, Key = "powdersnow", Zh = "粉雪", En = "Powder snow", Group = Ice },
            new Row { Id = 30, Key = "heavyrock", Zh = "重质岩", En = "Heavy rock", Group = DeepRock },
            new Row { Id = 31, Key = "fungus", Zh = "菌丝体", En = "Fungus", Group = Fungus },
            new Row { Id = 32, Key = "mushroombody", Zh = "蘑菇", En = "Mushroom", Group = Fungus },
            new Row { Id = 33, Key = "mushroomcap", Zh = "蘑菇", En = "Mushroom", Group = Fungus },
            new Row { Id = 34, Key = "copper", Zh = "锈铜矿", En = "Copper", Group = Ores },
            new Row { Id = 35, Key = "ilmenite", Zh = "钛铁矿", En = "Ilmenite", Group = Ores },
            new Row { Id = 36, Key = "heatedrock", Zh = "炽热岩", En = "Heated rock", Group = Hazard },
            new Row { Id = 37, Key = "obsidian", Zh = "黑曜石", En = "Obsidian", Group = DeepRock },
            new Row { Id = 38, Key = "gabbro", Zh = "辉长岩", En = "Gabbro", Group = DeepRock },
            new Row { Id = 39, Key = "mantle", Zh = "地幔", En = "Mantle", Group = DeepRock },
            new Row { Id = 40, Key = "crimsongrass", Zh = "猩红草", En = "Crimson grass", Group = Plant },
            new Row { Id = 41, Key = "mush", Zh = "软糊块", En = "Mush", Group = Fungus },
            new Row { Id = 42, Key = "indestructiblealloy", Zh = "不坏合金", En = "Indestructible alloy", Group = Hazard }
        };

        // id → 表行（O(1)，越界/表外 = null）；重名方块（32/33 都是「蘑菇」）在下拉框里补 id 区分。
        private static readonly Row[] _byId;
        private static readonly bool[] _duplicate;

        // 游戏语言下的原始名快照：世界实例 / 游戏语言变了才重建一次（只用于自检与 drift，不用于界面显示；
        // 界面显示由 Name() 按 L.Language 当场从表内 Zh/En 取，因此 _names 不需要按界面语言失效）。
        private static string[] _names;
        private static bool[] _drift;
        private static WorldGeneration _world;
        private static string _lang;
        private static int _version;
        private static bool _ready;
        private static float _retryAt;
        private static int _attempt;
        private static string[] _unnamed;
        private static L.Lang _unnamedLanguage;

        static BlockTable()
        {
            _byId = new Row[ScanLimit];
            for (int i = 0; i < Rows.Length; i++)
            {
                Row row = Rows[i];
                if (row.Id < 0 || row.Id >= ScanLimit) continue;
                _byId[row.Id] = row;
            }

            List<int>[] buckets = new List<int>[Groups.Length];
            for (int i = 0; i < buckets.Length; i++) buckets[i] = new List<int>();
            for (int i = 0; i < Rows.Length; i++)
            {
                Row row = Rows[i];
                if (row.Group < 0 || row.Group >= Groups.Length) continue;
                buckets[row.Group].Add(row.Id);
            }
            for (int i = 0; i < Groups.Length; i++) Groups[i].Ids = buckets[i].ToArray();

            _duplicate = new bool[ScanLimit];
            for (int i = 0; i < Rows.Length; i++)
            {
                for (int j = i + 1; j < Rows.Length; j++)
                {
                    if (!string.Equals(Rows[i].Zh, Rows[j].Zh, StringComparison.Ordinal)
                        && !string.Equals(Rows[i].En, Rows[j].En, StringComparison.Ordinal)) continue;
                    _duplicate[Rows[i].Id] = true;
                    _duplicate[Rows[j].Id] = true;
                }
            }
        }

        /// <summary>名字表版本号：世界/语言/自检结果变化一次就加一，下拉框据此重建。</summary>
        internal static int Version => _version;

        internal static int GroupCount => Groups.Length;

        internal static bool Has(int id) => id >= 0 && id < ScanLimit && _byId[id] != null;

        internal static string GroupLabel(int group)
            => group >= 0 && group < Groups.Length ? L.T(Groups[group].Zh, Groups[group].En) : null;

        internal static int[] IdsOfGroup(int group)
            => group >= 0 && group < Groups.Length ? Groups[group].Ids : null;

        /// <summary>该 id 是否被自检判为「与表不符」（id 重排 / 表外新 id）。</summary>
        internal static bool Drifted(int id) => _drift != null && id >= 0 && id < ScanLimit && _drift[id];

        /// <summary>
        /// 世界就绪后刷新名字表并自检；世界为空时清空缓存。返回值 = 是否拿到至少一个真名。
        /// 每帧调用是安全的：世界实例与语言都没变时只做两次引用比较。
        /// </summary>
        internal static bool Refresh()
        {
            WorldGeneration world = WorldGeneration.world;
            if (world == null)
            {
                if (_names == null) return false;
                _names = null;
                _drift = null;
                _world = null;
                _lang = null;
                _ready = false;
                _version++;
                return false;
            }

            string lang = Locale.currentLangName;
            if (_names != null && ReferenceEquals(_world, world) && string.Equals(_lang, lang, StringComparison.Ordinal))
                return _ready;
            if (Time.unscaledTime < _retryAt) return false;

            try
            {
                Build(world, lang);
                _attempt = 0;
                _retryAt = 0f;
            }
            catch (Exception e)
            {
                _attempt++;
                _retryAt = Time.unscaledTime + 5f;
                _names = null;
                _drift = null;
                _world = null;
                _lang = null;
                _ready = false;
                _version++;
                if (_attempt == 1) MiscLog.Once("BlockTable.Build", e);
                if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                    LivePlugin.Log?.LogWarning("[Misc] BlockTable 自检连续失败 " + _attempt + " 次，5 秒后继续重试: " + e.Message);
            }
            return _ready;
        }

        /// <summary>
        /// 表里的显示名：按界面语言 L.Language 取表内 row.Zh / row.En（L.T 每次现读语言，切语言立即生效）；
        /// drift / 表外 / 表里没有的 id 退回「未命名 #id」。游戏 Locale 的 BlockInfo.name 只参与自检，不参与显示。
        /// </summary>
        internal static string Name(int id)
        {
            if (id < 0 || id >= ScanLimit) return Unnamed(id);
            if (Drifted(id)) return Unnamed(id);
            Row row = _byId[id];
            return row == null ? Unnamed(id) : L.T(row.Zh, row.En);
        }

        /// <summary>下拉框用的标签：未命名/drift 已经带 #id，重名方块再补 #id 以便区分。</summary>
        internal static string Label(int id)
        {
            string name = Name(id);
            if (id < 0 || id >= ScanLimit) return name;
            Row row = _byId[id];
            if (row == null || Drifted(id)) return name;
            return _duplicate[id] ? name + " #" + id : name;
        }

        private static string Unnamed(int id)
        {
            if (id < 0 || id >= ScanLimit) return L.T("未命名 #" + id, "unnamed #" + id);
            if (_unnamed == null || _unnamedLanguage != L.Language)
            {
                _unnamed = new string[ScanLimit];
                _unnamedLanguage = L.Language;
            }
            string cached = _unnamed[id];
            if (cached == null)
            {
                cached = L.T("未命名 #" + id, "unnamed #" + id);
                _unnamed[id] = cached;
            }
            return cached;
        }

        /// <summary>当前游戏语言下该 key 的期望译文；取不到（null/空/回退成 key）时返回 null。</summary>
        private static string ExpectedName(Row row)
        {
            if (row == null || string.IsNullOrEmpty(row.Key)) return null;
            try
            {
                string expected = Locale.GetOther(row.Key);
                if (string.IsNullOrEmpty(expected)) return null;
                expected = expected.Trim();
                if (expected.Length == 0 || string.Equals(expected, row.Key, StringComparison.Ordinal)) return null;
                return expected;
            }
            catch (Exception e)
            {
                MiscLog.Once("BlockTable.GetOther", e);
                return null;
            }
        }

        private static void Build(WorldGeneration world, string lang)
        {
            string[] names = new string[ScanLimit];
            bool[] drift = new bool[ScanLimit];
            int known = 0;
            List<string> issues = new List<string>();

            for (int id = 0; id < ScanLimit; id++)
            {
                BlockInfo info;
                try { info = world.GetBlockInfo((ushort)id); }
                catch (Exception e) { throw new InvalidOperationException("BlockTable.GetBlockInfo #" + id, e); }

                Row row = _byId[id];
                if (info == null)
                {
                    if (row == null) continue;
                    drift[id] = true;
                    issues.Add("#" + id + " " + row.Key + " → <null>");
                    continue;
                }

                string actual = info.name == null ? string.Empty : info.name.Trim();
                if (row == null)
                {
                    drift[id] = true;
                    issues.Add("#" + id + " 表外 → " + (actual.Length == 0 ? "<empty>" : actual));
                    names[id] = actual;
                    continue;
                }

                names[id] = actual;
                if (actual.Length == 0)
                {
                    drift[id] = true;
                    issues.Add("#" + id + " " + row.Key + " → <empty>");
                }
                else
                {
                    string expected = ExpectedName(row);
                    bool matches = expected != null
                        ? string.Equals(actual, expected, StringComparison.Ordinal)
                        : string.Equals(actual, row.Zh, StringComparison.Ordinal)
                          || string.Equals(actual, row.En, StringComparison.Ordinal);
                    if (!matches)
                    {
                        drift[id] = true;
                        issues.Add("#" + id + " " + row.Key + " → " + actual
                                   + (expected != null ? "（期望 " + expected + "）" : ""));
                    }
                    else known++;
                }
            }

            // _names 只是游戏语言快照（自检用），界面显示走 Name() → 表内 Zh/En，按 L.Language 现取。
            _names = names;
            _drift = drift;
            _world = world;
            _lang = lang;
            _ready = known > 0;
            _version++;

            if (issues.Count == 0)
            {
                MiscLog.Info("方块表自检通过：" + known + " 个 id 与 BlockInfo.name 一致"
                             + " (block table verified, " + known + " ids match)");
                return;
            }

            // 只记一条：数量 + 前 8 条差异，界面侧已经把这些 id 标成「未命名 #id」。
            int limit = Math.Min(issues.Count, 8);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append("；");
                sb.Append(issues[i]);
            }
            MiscLog.Info("方块表自检发现 " + issues.Count + " 处与游戏不一致（id 可能重排，界面已标注「未命名 #id」）："
                         + sb + (issues.Count > limit ? " …" : ""));
        }
    }
}
