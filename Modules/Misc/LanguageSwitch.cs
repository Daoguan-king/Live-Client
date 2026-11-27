using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Render;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 切换语言：运行时切到任意游戏语言（下拉 + 应用按钮）。
    ///
    /// 枚举与调用姿势（MISC.md §5 已复核）：
    ///   Locale::GetAllLanguages() 走 Application.dataPath/Lang/*.json，每条 MiniLang::reference
    ///   = 文件名去扩展名，正是 Locale::ChangeLanguage 的入参；解析失败的文件原版会标 reference="error"，
    ///   这里连同空串一起过滤掉。
    ///   Locale::ChangeLanguage 内部 PlayerPrefs::SetString("locale") 后 SceneManager::LoadScene(当前场景)
    ///   —— 整场景重载是游戏自己的实现，模组不额外做任何事，因此 GUI 文案必须警告。
    ///   GetAllLanguages 要读 4 个 json + Newtonsoft 反序列化，只在首次启用时枚举一次。
    /// </summary>
    public sealed class LanguageSwitch : ModuleBase
    {
        internal static bool Active;

        private readonly EnumSetting _language;
        private readonly ActionSetting _apply;
        private readonly List<string> _references = new List<string>();

        private bool _loaded;

        public LanguageSwitch()
        {
            _language = Add(new EnumSetting("language", L.T("语言", "Language"), new[] { L.T("（启用后加载）", "(loads on enable)") }));
            _apply = Add(new ActionSetting("apply", () => L.T("切换（会重载场景）", "Apply (reloads scene)"), ApplyLanguage));
        }

        public override string Name => "LanguageSwitch";

        public override string DisplayName => L.T("切换语言", "Language switch");

        public override string Description => L.T(
            "运行时切换游戏语言。切换会让游戏重载当前场景（场景里的东西与模组缓存全部重建），" +
            "这是游戏自己的切换方式；语言文件与游戏版本不一致时原版会标记 Outdated。",
            "Switch the game language at runtime. The game reloads the current scene, which is the game's " +
            "own behaviour; language files built for another version are marked Outdated by the game.");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            EnsureLoaded();
        }

        public override void OnDisable() => Active = false;

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                List<MiniLang> langs = Locale.GetAllLanguages();
                List<string> names = new List<string>();
                if (langs != null)
                {
                    for (int i = 0; i < langs.Count; i++)
                    {
                        MiniLang lang = langs[i];
                        if (lang == null) continue;
                        string reference = lang.reference;
                        if (string.IsNullOrEmpty(reference) || reference == "error") continue;
                        names.Add(string.IsNullOrEmpty(lang.name) ? reference : lang.name);
                        _references.Add(reference);
                    }
                }

                _language.SetOptions(names.Count == 0
                    ? new[] { L.T("（无语言文件）", "(no language files)") }
                    : names.ToArray());

                if (names.Count == 0) MiscLog.Info("LanguageSwitch: Lang 目录里没有可用语言文件。");
                else MiscLog.Info("LanguageSwitch: 已加载 " + names.Count + " 个语言文件。");
            }
            catch (Exception e)
            {
                MiscLog.Once("LanguageSwitch.EnsureLoaded", e);
            }
        }

        private void ApplyLanguage()
        {
            if (!Active) return;

            int index = _language.Index;
            if (index < 0 || index >= _references.Count) return;

            try
            {
                string reference = _references[index];
                MiscLog.Info("LanguageSwitch: 切换语言 -> " + reference);
                EntityCache.Invalidate();
                Locale.ChangeLanguage(reference);
            }
            catch (Exception e)
            {
                MiscLog.Once("LanguageSwitch.Apply", e);
            }
        }
    }
}
