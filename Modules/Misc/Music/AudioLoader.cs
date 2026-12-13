using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace Live.Modules.Misc.Music
{
    /// <summary>
    /// 把一个本地音频文件解码成 AudioClip 的异步请求。
    ///
    /// 为什么用反射：UnityEngine.Networking.UnityWebRequest* 在
    /// UnityEngine.UnityWebRequestModule / UnityEngine.UnityWebRequestAudioModule 里，而 Live.csproj
    /// 只引用了 UnityEngine.{CoreModule,AudioModule,IMGUIModule,...}（csproj 不在本模块边界内，不能加引用）。
    /// 直接写 using UnityEngine.Networking 会得到 CS1069「类型已转发到程序集」。因此这里只反射取
    ///   UnityWebRequestMultimedia.GetAudioClip(string, AudioType)
    ///   UnityWebRequest.SendWebRequest / isDone / result / error / Dispose
    ///   DownloadHandlerAudioClip.GetContent(UnityWebRequest)
    /// AudioClip / AudioType 本身在已引用的 UnityEngine.AudioModule / CoreModule 里，可以编译期使用。
    ///
    /// 取证依据（游戏自己的本地音乐菜单）：MP3Menu/&lt;LoadAllMusic&gt;d__5::MoveNext 用
    /// "file://" + file、AudioType.UNKNOWN、SendWebRequest、DownloadHandlerAudioClip.GetContent
    /// 读取 .mp3/.wav/.ogg。我们走同一条路径，因此这三种格式的支持与游戏本体一致；
    /// .flac 不由本类处理（Unity AudioType 没有 FLAC），见 MusicClipRequest + FlacDecoder。
    /// streamAudio 属性存在时会在 SendWebRequest 前设为 true，让 Unity 边下边解，
    /// 避免 GetContent 在一次主线程调用里解码整首；请求会随 streaming AudioClip 一起保留到释放。
    /// </summary>
    internal sealed class AudioLoadRequest
    {
        private static bool _initTried;
        private static bool _available;
        private static string _initError;

        private static Type _webRequestType;
        private static MethodInfo _getAudioClip;
        private static MethodInfo _send;
        private static MethodInfo _dispose;
        private static MethodInfo _getContent;
        private static PropertyInfo _isDone;
        private static PropertyInfo _result;
        private static PropertyInfo _error;
        private static PropertyInfo _downloadHandler;
        private static PropertyInfo _streamAudio;
        private static string _streamInitError;

        private object _request;

        internal AudioClip Clip;
        internal string Error;
        internal bool Done;
        internal bool Streaming;
        internal string StreamStatus;
        internal long ContentMs;

        internal static bool Available
        {
            get
            {
                EnsureInit();
                return _available;
            }
        }

        internal static string InitError
        {
            get
            {
                EnsureInit();
                return _initError;
            }
        }

        internal static bool StreamAudioAvailable
        {
            get
            {
                EnsureInit();
                return _streamAudio != null && _streamAudio.CanWrite;
            }
        }

        internal static string StreamInitError
        {
            get
            {
                EnsureInit();
                return _streamInitError;
            }
        }

        internal static AudioLoadRequest Begin(string filePath)
        {
            EnsureInit();
            if (!_available)
            {
                AudioLoadRequest failed = new AudioLoadRequest();
                failed.Done = true;
                failed.Error = _initError;
                return failed;
            }

            AudioLoadRequest load = new AudioLoadRequest();
            try
            {
                string uri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
                object request = _getAudioClip.Invoke(null, new object[] { uri, AudioType.UNKNOWN });
                if (request == null)
                {
                    load.Done = true;
                    load.Error = "GetAudioClip returned null";
                    return load;
                }

                load._request = request;
                load.TryEnableStreaming(request);
                _send.Invoke(request, null);
            }
            catch (Exception exception)
            {
                load.Done = true;
                load.Error = Unwrap(exception).Message;
                load.Dispose();
            }
            return load;
        }

        /// <summary>每帧调一次；完成/失败后 Done 为 true，Clip 或 Error 至少有一个非空。</summary>
        internal void Poll()
        {
            if (Done || _request == null) return;

            try
            {
                if (!(bool)_isDone.GetValue(_request, null)) return;
                Done = true;

                int result = Convert.ToInt32(_result.GetValue(_request, null));
                if (result != 1)
                {
                    string message = _error.GetValue(_request, null) as string;
                    Error = string.IsNullOrEmpty(message) ? "result=" + result : message;
                    Dispose();
                    return;
                }

                Stopwatch content = Stopwatch.StartNew();
                Clip = _getContent.Invoke(null, new object[] { _request }) as AudioClip;
                ContentMs = content.ElapsedMilliseconds;
                if (Clip == null) Error = "GetContent returned null";
            }
            catch (Exception exception)
            {
                Done = true;
                Error = Unwrap(exception).Message;
            }
            finally
            {
                // streamAudio=true 的 AudioClip 需要 handler/request 继续存活；
                // 由 MusicClipRequest.NativeOwner 接管，在 clip 释放时再 Dispose。
                if (Done && !Streaming) Dispose();
            }
        }

        internal void Cancel()
        {
            Done = true;
            Dispose();
        }

        internal void DisposeNow()
        {
            Dispose();
        }

        private void TryEnableStreaming(object request)
        {
            StreamStatus = "streamAudio=unavailable";
            if (_downloadHandler == null || _streamAudio == null || !_streamAudio.CanWrite)
            {
                if (!string.IsNullOrEmpty(_streamInitError)) StreamStatus = _streamInitError;
                return;
            }

            try
            {
                object handler = _downloadHandler.GetValue(request, null);
                if (handler == null)
                {
                    StreamStatus = "streamAudio=no downloadHandler";
                    return;
                }

                _streamAudio.SetValue(handler, true, null);
                Streaming = true;
                StreamStatus = "streamAudio=true";
            }
            catch (Exception exception)
            {
                StreamStatus = "streamAudio failed: " + Unwrap(exception).Message;
            }
        }

        private void Dispose()
        {
            object request = _request;
            _request = null;
            if (request == null) return;

            try
            {
                if (_dispose != null) _dispose.Invoke(request, null);
            }
            catch (Exception)
            {
                // 请求释放失败没有补救动作：不要把一条已完成的加载变成异常。
            }
        }

        private static Exception Unwrap(Exception exception)
        {
            TargetInvocationException invocation = exception as TargetInvocationException;
            return invocation != null && invocation.InnerException != null ? invocation.InnerException : exception;
        }

        private static void EnsureInit()
        {
            if (_initTried) return;
            _initTried = true;

            try
            {
                _webRequestType = ResolveType("UnityEngine.Networking.UnityWebRequest",
                    "UnityEngine.UnityWebRequestModule");
                Type multimedia = ResolveType("UnityEngine.Networking.UnityWebRequestMultimedia",
                    "UnityEngine.UnityWebRequestAudioModule");
                Type audioHandler = ResolveType("UnityEngine.Networking.DownloadHandlerAudioClip",
                    "UnityEngine.UnityWebRequestAudioModule");

                if (_webRequestType == null || multimedia == null || audioHandler == null)
                {
                    _initError = "UnityWebRequest audio modules not found";
                    return;
                }

                MethodInfo[] methods = multimedia.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo method = methods[i];
                    if (method.Name != "GetAudioClip") continue;
                    ParameterInfo[] parameters = method.GetParameters();
                    if (parameters.Length != 2) continue;
                    if (parameters[0].ParameterType != typeof(string)) continue;
                    _getAudioClip = method;
                    break;
                }

                _send = _webRequestType.GetMethod("SendWebRequest", Type.EmptyTypes);
                _dispose = _webRequestType.GetMethod("Dispose", Type.EmptyTypes);
                _isDone = _webRequestType.GetProperty("isDone");
                _result = _webRequestType.GetProperty("result");
                _error = _webRequestType.GetProperty("error");
                _downloadHandler = _webRequestType.GetProperty("downloadHandler");
                _streamAudio = audioHandler.GetProperty("streamAudio");
                if (_streamAudio == null)
                    _streamInitError = "streamAudio=property not found on DownloadHandlerAudioClip";

                _getContent = audioHandler.GetMethod("GetContent", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { _webRequestType }, null);

                if (_getAudioClip == null || _send == null || _isDone == null || _result == null
                    || _error == null || _getContent == null)
                {
                    _initError = "UnityWebRequest audio API signature mismatch";
                    return;
                }

                _available = true;
            }
            catch (Exception exception)
            {
                _initError = Unwrap(exception).Message;
            }
        }

        private static Type ResolveType(string fullName, string assemblyName)
        {
            try
            {
                Type type = Type.GetType(fullName + ", " + assemblyName, false);
                if (type != null) return type;

                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    type = loaded[i].GetType(fullName, false);
                    if (type != null) return type;
                }

                return Assembly.Load(assemblyName).GetType(fullName, false);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
