using System;
using System.Collections.Generic;
using Live.Core;
using Live.Modules.Render;
using UnityEngine;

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
        private float _retryAt;
        private int _attempt;

        public LanguageSwitch()
        {
            _language = Add(new EnumSetting("language", L.K("languageswitch_language"), new[] { L.K("languageswitch_loads_on_enable") }));
            _apply = Add(new ActionSetting("apply", () => L.K("languageswitch_apply_reloads_scene"), ApplyLanguage));
        }

        public override string Name => "LanguageSwitch";

        public override string DisplayName => L.K("languageswitch");

        public override string Description => L.K("tooltip_languageswitch");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            EnsureLoaded();
        }

        public override void OnDisable() => Active = false;

        public override void OnUpdate()
        {
            if (Active) EnsureLoaded();
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            if (Time.unscaledTime < _retryAt) return;

            try
            {
                List<MiniLang> langs = Locale.GetAllLanguages();
                List<string> names = new List<string>();
                List<string> references = new List<string>();
                if (langs != null)
                {
                    for (int i = 0; i < langs.Count; i++)
                    {
                        MiniLang lang = langs[i];
                        if (lang == null) continue;
                        string reference = lang.reference;
                        if (string.IsNullOrEmpty(reference) || reference == "error") continue;
                        names.Add(string.IsNullOrEmpty(lang.name) ? reference : lang.name);
                        references.Add(reference);
                    }
                }

                _references.Clear();
                _references.AddRange(references);
                _language.SetOptions(names.Count == 0
                    ? new[] { L.K("languageswitch_no_language_files") }
                    : names.ToArray());

                _loaded = true;
                _attempt = 0;
                _retryAt = 0f;
                if (names.Count == 0) MiscLog.Info("LanguageSwitch: Lang 目录里没有可用语言文件。");
                else MiscLog.Info("LanguageSwitch: 已加载 " + names.Count + " 个语言文件。");
            }
            catch (Exception e)
            {
                _attempt++;
                _retryAt = Time.unscaledTime + 5f;
                if (_attempt == 1) MiscLog.Once("LanguageSwitch.EnsureLoaded", e);
                if (_attempt >= 5 && (_attempt == 5 || _attempt % 10 == 0))
                    LivePlugin.Log?.LogWarning("[Misc] LanguageSwitch 加载语言列表连续失败 " + _attempt + " 次，5 秒后继续重试: " + e.Message);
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
