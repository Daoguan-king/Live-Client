using System;
using System.Collections.Generic;
using System.IO;

namespace Live.Modules.Misc.Music
{
    /// <summary>一首本地曲目：Path 永远是绝对路径，Title 只是文件名（去扩展名）。</summary>
    internal sealed class MusicTrack
    {
        internal string Path;
        internal string Title;
        internal string Extension;
    }

    /// <summary>
    /// 本地音乐库：扫描一个目录（默认 %USERPROFILE%\Music\LiveMusic，可在模块设置里改），
    /// 只收 .wav / .ogg / .mp3。纯 C#，不引用 UnityEngine，便于离线测试。
    ///
    /// 取证依据：游戏自己的 MP3Menu::&lt;LoadAllMusic&gt;d__5::MoveNext 只放行
    /// ".mp3" / ".wav" / ".ogg"，并且逐个用 UnityWebRequestMultimedia.GetAudioClip("file://"+file,
    /// AudioType.UNKNOWN) + DownloadHandlerAudioClip.GetContent 读取（见报告）。
    /// 因此这里与游戏保持同一份扩展名清单；扩展名之外的文件不列出、不尝试解码。
    ///
    /// 只扫一层目录：递归扫整个音乐库会在打开窗口时阻塞主线程，且用户目录里常见
    /// 成千上万个无关文件。需要子目录时把文件挪到库根目录即可。
    /// </summary>
    internal sealed class MusicLibrary
    {
        internal static readonly string[] Extensions = { ".wav", ".ogg", ".mp3" };

        internal readonly List<MusicTrack> Tracks = new List<MusicTrack>();

        /// <summary>上一次扫描实际使用的目录（绝对路径）；空库时仍是用户输入值。</summary>
        internal string Folder { get; private set; }

        internal bool FolderExists { get; private set; }

        internal string ScanError { get; private set; }

        internal static string DefaultFolder
        {
            get
            {
                try
                {
                    string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                    if (string.IsNullOrEmpty(music))
                    {
                        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        if (!string.IsNullOrEmpty(profile)) music = Path.Combine(profile, "Music");
                    }
                    return Path.Combine(string.IsNullOrEmpty(music) ? "." : music, "LiveMusic");
                }
                catch (Exception)
                {
                    return "LiveMusic";
                }
            }
        }

        /// <summary>把用户输入（可含 %USERPROFILE%）规整成绝对路径；失败时原样返回去空白结果。</summary>
        internal static string NormalizeFolder(string folder)
        {
            string value = folder == null ? string.Empty : folder.Trim();
            if (value.Length == 0) value = DefaultFolder;

            try
            {
                value = Environment.ExpandEnvironmentVariables(value);
                return Path.GetFullPath(value);
            }
            catch (Exception)
            {
                return value;
            }
        }

        /// <summary>重扫目录。任何 IO/权限异常都收敛成 ScanError，绝不让异常冒到模块 OnUpdate。</summary>
        internal int Scan(string folder)
        {
            Folder = NormalizeFolder(folder);
            Tracks.Clear();
            FolderExists = false;
            ScanError = null;

            try
            {
                if (!Directory.Exists(Folder))
                {
                    return 0;
                }

                FolderExists = true;
                string[] files = Directory.GetFiles(Folder, "*", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    string ext = Path.GetExtension(files[i]);
                    if (!IsSupported(ext)) continue;
                    if (!seen.Add(files[i])) continue;

                    Tracks.Add(new MusicTrack
                    {
                        Path = files[i],
                        Title = Path.GetFileNameWithoutExtension(files[i]),
                        Extension = ext.ToLowerInvariant()
                    });
                }

                Tracks.Sort((a, b) =>
                {
                    int byTitle = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
                    return byTitle != 0 ? byTitle : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch (Exception exception)
            {
                ScanError = exception.GetType().Name + ": " + exception.Message;
                Tracks.Clear();
            }

            return Tracks.Count;
        }

        internal static bool IsSupported(string extension)
        {
            if (string.IsNullOrEmpty(extension)) return false;
            for (int i = 0; i < Extensions.Length; i++)
                if (string.Equals(extension, Extensions[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal int IndexOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return -1;
            for (int i = 0; i < Tracks.Count; i++)
                if (string.Equals(Tracks[i].Path, path, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }
}
