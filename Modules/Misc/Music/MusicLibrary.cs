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
    /// 收 .wav / .ogg / .mp3 / .flac。FLAC 由 FlacDecoder 解码（Unity AudioType 没有 FLAC）。
    ///
    /// 取证依据：游戏自己的 MP3Menu::&lt;LoadAllMusic&gt;d__5::MoveNext 只放行
    /// ".mp3" / ".wav" / ".ogg"，并且逐个用 UnityWebRequestMultimedia.GetAudioClip("file://"+file,
    /// AudioType.UNKNOWN) + DownloadHandlerAudioClip.GetContent 读取（见报告）。
    /// 因此 wav/ogg/mp3 与游戏保持同一份清单；FLAC 额外由本模块自解码，游戏原生不支持。
    ///
    /// 递归扫描：真实曲库会按专辑/歌手建子目录（实测 MusicFree 48 个顶层 + 39 个嵌套，
    /// CloudMusic 642 个顶层 + 120 个嵌套；只扫一层会丢掉 159 首歌）。
    /// 代价是打开/刷新时可能遍历很多目录，因此有 MaxTracks=5000 与 MaxDepth=8 两道闸，
    /// 并跳过 $RECYCLE.BIN / System Volume Information / .git / node_modules 这类无关目录。
    /// </summary>
    internal sealed class MusicLibrary
    {
        internal static readonly string[] Extensions = { ".wav", ".ogg", ".mp3", ".flac" };

        private const int MaxTracks = 5000;
        private const int MaxDepth = 8;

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

                HashSet<string> seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                HashSet<string> visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Stack<KeyValuePair<string, int>> pending = new Stack<KeyValuePair<string, int>>();
                pending.Push(new KeyValuePair<string, int>(Folder, 0));

                while (pending.Count > 0 && Tracks.Count < MaxTracks)
                {
                    KeyValuePair<string, int> item = pending.Pop();
                    string directory = item.Key;
                    int depth = item.Value;
                    if (!visitedDirs.Add(directory)) continue;

                    string[] files;
                    try
                    {
                        files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly);
                    }
                    catch (Exception)
                    {
                        continue;   // 单个子目录没权限不能拖垮整个库
                    }

                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length && Tracks.Count < MaxTracks; i++)
                    {
                        string ext = Path.GetExtension(files[i]);
                        if (!IsSupported(ext)) continue;
                        if (!seenFiles.Add(files[i])) continue;

                        Tracks.Add(new MusicTrack
                        {
                            Path = files[i],
                            Title = Path.GetFileNameWithoutExtension(files[i]),
                            Extension = ext.ToLowerInvariant()
                        });
                    }

                    if (depth >= MaxDepth) continue;

                    string[] directories;
                    try
                    {
                        directories = Directory.GetDirectories(directory);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    Array.Sort(directories, StringComparer.OrdinalIgnoreCase);
                    for (int i = directories.Length - 1; i >= 0; i--)
                    {
                        string name = Path.GetFileName(directories[i]);
                        if (IsSkippedDirectory(name)) continue;
                        pending.Push(new KeyValuePair<string, int>(directories[i], depth + 1));
                    }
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

        private static bool IsSkippedDirectory(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (name[0] == '.') return true;   // .git / .cache ...
            if (string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(name, "node_modules", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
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
