using System.Collections.Generic;

namespace Live.Core
{
    public sealed class ModuleCategory
    {
        public string Id { get; }
        public int Order { get; }
        public string DisplayName => L.T(ChineseName, Id);

        private string ChineseName { get; }

        private ModuleCategory(string id, string chineseName, int order)
        {
            Id = id;
            ChineseName = chineseName;
            Order = order;
        }

        public static readonly ModuleCategory Combat   = new ModuleCategory("Combat",   "战斗", 0);
        public static readonly ModuleCategory Player   = new ModuleCategory("Player",   "玩家", 1);
        public static readonly ModuleCategory Medical  = new ModuleCategory("Medical",  "医疗", 2);
        public static readonly ModuleCategory Movement = new ModuleCategory("Movement", "移动", 3);
        public static readonly ModuleCategory Render   = new ModuleCategory("Render",   "视觉", 4);
        public static readonly ModuleCategory World    = new ModuleCategory("World",    "世界", 5);
        public static readonly ModuleCategory Misc     = new ModuleCategory("Misc",     "杂项", 6);
        public static readonly ModuleCategory Fun      = new ModuleCategory("Fun",      "好玩", 7);
        public static readonly ModuleCategory Custom   = new ModuleCategory("Custom",   "宏", 8);

        public static readonly IReadOnlyList<ModuleCategory> All = new[]
        {
            Combat, Player, Medical, Movement, Render, World, Misc, Fun, Custom
        };

        public override string ToString() => Id;
    }
}
