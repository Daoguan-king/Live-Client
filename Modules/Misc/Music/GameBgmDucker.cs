using UnityEngine;

namespace Live.Modules.Misc.Music
{
    /// <summary>
    /// 游戏 BGM 压低器。
    ///
    /// 取证（Assembly-CSharp，2026-12-15 版）：
    ///   · MusicManager.Start：Settings.Get&lt;SettingFloat&gt;("musicvolume") -&gt; origVolume，
    ///     "dronevolume" -&gt; droneVolume（IL_0017 / IL_002c）。
    ///   · MusicManager.Update IL_06fe–076c：source.volume = origVolume * ...；
    ///     IL_05c5 / IL_08dd / IL_0912：droneSources / critSource / critSourceUnc 使用 droneVolume；
    ///     AscentMusic / EscapeMusic 协程也读取 origVolume。
    /// 所以临时缩放这两个字段即可覆盖游戏自己的 BGM 与音乐层，不碰 AudioListener / 音效音量。
    /// 每帧在 LateUpdate 施加，兼容游戏 Update 里重新计算 source.volume，也兼容设置菜单改写字段。
    /// </summary>
    internal sealed class GameBgmDucker
    {
        private MusicManager _manager;
        private bool _applied;
        private float _baseOrig;
        private float _baseDrone;
        private float _appliedOrig;
        private float _appliedDrone;

        internal void Apply(bool ducking, float factor)
        {
            factor = Mathf.Clamp01(factor);
            MusicManager manager = MusicManager.main;
            if (manager == null)
            {
                _manager = null;
                _applied = false;
                return;
            }

            if (!ReferenceEquals(manager, _manager))
            {
                if (_manager != null && _applied)
                {
                    if (Mathf.Abs(_manager.origVolume - _appliedOrig) <= 0.0001f)
                        _manager.origVolume = _baseOrig;
                    if (Mathf.Abs(_manager.droneVolume - _appliedDrone) <= 0.0001f)
                        _manager.droneVolume = _baseDrone;
                }
                _manager = manager;
                _applied = false;
            }

            if (!ducking)
            {
                Restore();
                return;
            }

            if (!_applied)
            {
                _baseOrig = manager.origVolume;
                _baseDrone = manager.droneVolume;
                _applied = true;
            }
            else
            {
                // 游戏设置菜单可能改写这两个字段；检测到外部改动就把新值当作基准。
                if (Mathf.Abs(manager.origVolume - _appliedOrig) > 0.0001f) _baseOrig = manager.origVolume;
                if (Mathf.Abs(manager.droneVolume - _appliedDrone) > 0.0001f) _baseDrone = manager.droneVolume;
            }

            float orig = Mathf.Max(0f, _baseOrig * factor);
            float drone = Mathf.Max(0f, _baseDrone * factor);
            if (Mathf.Abs(manager.origVolume - orig) > 0.000001f) manager.origVolume = orig;
            if (Mathf.Abs(manager.droneVolume - drone) > 0.000001f) manager.droneVolume = drone;
            _appliedOrig = orig;
            _appliedDrone = drone;
        }

        internal void Restore()
        {
            MusicManager manager = _manager;
            if (manager == null)
            {
                _manager = null;
                _applied = false;
                return;
            }

            if (_applied)
            {
                if (Mathf.Abs(manager.origVolume - _appliedOrig) <= 0.0001f)
                    manager.origVolume = _baseOrig;
                if (Mathf.Abs(manager.droneVolume - _appliedDrone) <= 0.0001f)
                    manager.droneVolume = _baseDrone;
            }
            _applied = false;
            _manager = null;
        }
    }

    /// <summary>挂在音响自建的常驻 GameObject 上，保证在所有 Update 之后施加压低。</summary>
    public sealed class BgmDuckLateUpdate : MonoBehaviour
    {
        internal SoundPlayer Player;

        private void LateUpdate()
        {
            if (Player != null) Player.ApplyBgmDucking();
        }
    }
}
