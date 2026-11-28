using System;
using System.Collections.Generic;
using System.Reflection;
using Live.Core;
using UnityEngine;

namespace Live.Modules.Misc
{
    /// <summary>
    /// 音响：播放任意游戏音效（下拉选音效名 + 按钮）。
    ///
    /// 枚举与播放姿势（MISC.md §4 已复核）：
    ///   · 静态清单在程序集里不存在（只有 20 条硬编码 "Sounds/..." 字面量），只能运行时
    ///     Resources.LoadAll("Sounds") —— 游戏自己的 MP3Menu::UpdateList 就是这么枚举音频的。
    ///   · 播放走 Sound::Play 的 AudioClip 重载（public static，自己 new GameObject + AudioSource，
    ///     不依赖任何实例）；绝不能用 String 重载 + clip.name —— name 会丢掉子目录前缀。
    ///   · 枚举结果一次性缓存，只在首次启用时 LoadAll，绝不每帧 / 每次点击重载。
    ///
    /// 为什么用反射：AudioClip / AudioSource 在 UnityEngine.AudioModule 里，而 Live.csproj 没有引用该
    /// 程序集（已用同引用集的探针工程复现 CS1069/CS0012：「类型已转发到程序集 UnityEngine.AudioModule」）。
    /// csproj 不在本模块边界内，因此这里从 typeof(Sound) 的方法签名取 AudioClip 类型，用
    /// Resources.LoadAll(path, Type) 拿资源，再用 MethodInfo 调 AudioClip 重载 —— 编译期完全不出现
    /// 这两个类型。
    /// </summary>
    public sealed class SoundPlayer : ModuleBase
    {
        /// <summary>MISC.md §4 里证实的子目录；"Sounds" 若已递归则靠引用去重，不重复播放列表。</summary>
        private static readonly string[] Folders = { "Sounds", "Sounds/music" };

        internal static bool Active;

        private readonly EnumSetting _clip;
        private readonly ActionSetting _play;
        private readonly List<UnityEngine.Object> _clips = new List<UnityEngine.Object>();

        private MethodInfo _playMethod;
        private bool _loaded;

        public SoundPlayer()
        {
            _clip = Add(new EnumSetting("clip", L.T("音效", "Sound"), new[] { L.T("（启用后加载）", "(loads on enable)") }));
            _play = Add(new ActionSetting("play", PlayText, PlaySelected));
        }

        public override string Name => "SoundPlayer";

        public override string DisplayName => L.T("音响", "Sound Player");

        public override string Description => L.T(
            "在玩家位置播放任意游戏音效（二维播放，无距离衰减）。音效列表在首次启用时枚举，之后只读缓存。",
            "Play any game sound at the player's position (2D, no falloff). The list is enumerated once on first enable.");

        public override ModuleCategory Category => ModuleCategory.Misc;

        public override void OnEnable()
        {
            Active = true;
            EnsureLoaded();
        }

        public override void OnDisable() => Active = false;

        private string PlayText()
        {
            if (!_loaded) return L.T("播放", "Play");
            return _clips.Count == 0 ? L.T("无音效（见日志）", "No sounds (see log)") : L.T("播放", "Play");
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                _playMethod = FindClipPlay();
                if (_playMethod == null)
                {
                    MiscLog.Info("SoundPlayer: 找不到 Sound.Play(AudioClip, ...) 重载，模块不可用。");
                    return;
                }

                Type clipType = _playMethod.GetParameters()[0].ParameterType;
                List<UnityEngine.Object> found = new List<UnityEngine.Object>();
                HashSet<int> seen = new HashSet<int>();
                for (int i = 0; i < Folders.Length; i++) AddClips(found, seen, clipType, Folders[i]);

                found.Sort((a, b) => string.Compare(a == null ? "" : a.name, b == null ? "" : b.name,
                    StringComparison.OrdinalIgnoreCase));

                List<string> names = new List<string>(found.Count);
                HashSet<string> usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < found.Count; i++)
                {
                    UnityEngine.Object clip = found[i];
                    if (clip == null) continue;
                    string name = clip.name;
                    if (string.IsNullOrEmpty(name) || !usedNames.Add(name)) continue;
                    names.Add(name);
                    _clips.Add(clip);
                }

                _clip.SetOptions(names.Count == 0
                    ? new[] { L.T("（无音效）", "(none)") }
                    : names.ToArray());

                if (names.Count == 0) MiscLog.Info("SoundPlayer: Resources.LoadAll 未返回任何 AudioClip（音效可能不在 Resources 里）。");
                else MiscLog.Info("SoundPlayer: 已加载 " + names.Count + " 个音效。");
            }
            catch (Exception e)
            {
                MiscLog.Once("SoundPlayer.EnsureLoaded", e);
            }
        }

        private static void AddClips(List<UnityEngine.Object> into, HashSet<int> seen, Type clipType, string path)
        {
            UnityEngine.Object[] loaded = Resources.LoadAll(path, clipType);
            if (loaded == null) return;
            for (int i = 0; i < loaded.Length; i++)
            {
                UnityEngine.Object clip = loaded[i];
                if (clip == null) continue;
                if (seen.Add(clip.GetInstanceID())) into.Add(clip);
            }
        }

        private static MethodInfo FindClipPlay()
        {
            MethodInfo[] methods = typeof(Sound).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "Play") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != 9) continue;
                if (ps[0].ParameterType.Name != "AudioClip") continue;
                return m;
            }
            return null;
        }

        private void PlaySelected()
        {
            if (!Active) return;
            if (_playMethod == null || _clips.Count == 0)
            {
                MiscLog.Info("SoundPlayer: 没有可播放的音效。");
                return;
            }

            int index = _clip.Index;
            if (index < 0 || index >= _clips.Count) return;

            try
            {
                PlayerCamera cam = PlayerCamera.main;
                Body body = cam == null ? null : cam.body;
                Vector2 pos = body == null ? Vector2.zero : (Vector2)body.transform.position;

                // twoDimensional=true（无距离衰减）、pitchShift=false（音高不变）、follow=null（MISC.md §4：传已销毁对象会抛异常）。
                Invoke(_clips[index], pos);
            }
            catch (Exception e)
            {
                MiscLog.Once("SoundPlayer.Play", e);
            }
        }

        private void Invoke(UnityEngine.Object clip, Vector2 pos)
        {
            try
            {
                _playMethod.Invoke(null, new object[] { clip, pos, true, false, null, 1f, 1f, false, false });
            }
            catch (TargetInvocationException e)
            {
                MiscLog.Once("SoundPlayer.Invoke", e.InnerException ?? e);
            }
        }
    }
}
