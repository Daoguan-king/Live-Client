using System;
using System.IO;
using System.Reflection;
using Live.Modules.Player;
using UnityEngine;
using GD = Live.GUI.Draw;

namespace Live.GUI
{
    /// <summary>
    /// 人生修改器「人体图」的剪影贴图 —— 与存档修改器（SaveEditor）用的是同一张图：
    /// 游戏 sharedassets1.assets 里解包出来的 Texture2D experimentBody（228×228，黑身体 + 白描边 + 透明底）。
    /// 作为嵌入资源编进 Live.dll（Live/Assets/experimentBody.png，清单资源名 Live.Assets.experimentBody.png），
    /// 运行时从资源流读字节 → Texture2D.LoadImage，只加载一次；不碰游戏的对象/UI 层级，游戏更新也不受影响。
    /// 读不到/解码失败时返回 null，调用方退回手画方块剪影。
    /// </summary>
    internal static class BodyArt
    {
        private const string ResourceName = "Live.Assets.experimentBody.png";

        private static Texture2D _texture;
        private static bool _tried;

        internal static Texture2D Texture
        {
            get
            {
                if (_tried) return _texture;
                _tried = true;
                try
                {
                    Assembly self = typeof(BodyArt).Assembly;
                    using (Stream stream = self.GetManifestResourceStream(ResourceName))
                    {
                        if (stream == null)
                        {
                            PlayerLog.Once("LifeEditor.bodyart.missing", new InvalidOperationException("嵌入资源缺失: " + ResourceName));
                            return null;
                        }
                        using (MemoryStream buffer = new MemoryStream())
                        {
                            stream.CopyTo(buffer);
                            byte[] bytes = buffer.ToArray();
                            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                            {
                                name = "Live.BodyArt.experimentBody",
                                filterMode = FilterMode.Point,
                                wrapMode = TextureWrapMode.Clamp,
                                hideFlags = HideFlags.HideAndDontSave
                            };
                            if (!tex.LoadImage(bytes, true))
                            {
                                PlayerLog.Once("LifeEditor.bodyart.decode", new InvalidOperationException("Texture2D.LoadImage 失败"));
                                UnityEngine.Object.Destroy(tex);
                                return null;
                            }
                            _texture = tex;
                        }
                    }
                }
                catch (Exception e)
                {
                    PlayerLog.Once("LifeEditor.bodyart.load", e);
                    _texture = null;
                }
                return _texture;
            }
        }

        /// <summary>
        /// 把剪影按贴图原比例（228×228）等比缩放摆进 map 的正中，art 返回实际摆放的矩形；贴图不可用时返回 false。
        /// 热点百分比按 art 折算，所以不会因图块矩形的长宽而拉伸/错位。
        /// 直接画在窗口深色底上（同存档修改器：黑身体 + 白描边，透明处露出窗口底色），不垫浅色方块。
        /// </summary>
        internal static bool TryDraw(Rect map, out Rect art)
        {
            art = map;
            Texture2D tex = Texture;
            if (tex == null || map.width <= 0f || map.height <= 0f) return false;
            float sw = tex.width, sh = tex.height;
            if (sw <= 0f || sh <= 0f) return false;
            float k = Mathf.Min(map.width / sw, map.height / sh);
            float w = sw * k, h = sh * k;
            art = new Rect(map.x + (map.width - w) * 0.5f, map.y + (map.height - h) * 0.5f, w, h);
            GD.Texture(art, tex, Color.white);
            return true;
        }
    }
}
