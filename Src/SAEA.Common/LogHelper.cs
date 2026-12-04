/****************************************************************************
 * 
  ____    _    _____    _      ____             _        _   
 / ___|  / \  | ____|  / \    / ___|  ___   ___| | _____| |_ 
 \___ \ / _ \ |  _|   / _ \   \___ \ / _ \ / __| |/ / _ \ __|
  ___) / ___ \| |___ / ___ \   ___) | (_) | (__|   <  __/ |_ 
 |____/_/   \_\_____/_/   \_\ |____/ \___/ \___|_|\_\___|\__|
                                                              
 
*Copyright (c) yswenli All Rights Reserved.
*CLR版本： netstandard2.0
*机器名称：WENLI-PC
*公司名称：yswenli
*命名空间：SAEA.Common
*文件名： LogHelper
*版本号： v26.4.23.1
*唯一标识：a4bb0af5-73b7-4ba9-ad53-85e3f16ad4a4
*当前的用户域：WENLI-PC
*创建人： yswenli
*电子邮箱：yswenli@outlook.com
*创建时间：2019/03/12 17:05:14
*描述：LogHelper帮助类
*
*=====================================================================
*修改标记
*修改时间：2026/12/4 15:10:00
*修改人： yswenli
*版本号： v26.11.28.1
*描述：新增 DebugEnabled 全局开关；日志改为 FIFO 队列并在入队时记录时间戳；Debug 只入队一次，消除重复控制台输出
*
*****************************************************************************/
using SAEA.Common.IO;
using SAEA.Common.Serialization;
using SAEA.Common.Threading;

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace SAEA.Common
{
    /// <summary>
    /// 生成日志
    /// </summary>
    public static class LogHelper
    {
        static string _logPath;

        static ConcurrentQueue<LogItem> _cache;

        static int _debugEnabled = 1;

        static long _maxFileSize = 10 * 1024 * 1024;
        static int _maxLogFileCount = 10;
        static bool _fileSizeLimitEnabled = false;

        /// <summary>
        /// 全局 Debug 日志开关，默认开启
        /// </summary>
        /// <remarks>
        /// 关闭后所有 <see cref="Debug(string, object[])"/> / <see cref="Debug(string, byte[])"/> 重载直接返回，
        /// 不构造字符串、不序列化参数、不写控制台与日志文件。
        /// </remarks>
        public static bool DebugEnabled
        {
            get => Volatile.Read(ref _debugEnabled) != 0;
            set => Volatile.Write(ref _debugEnabled, value ? 1 : 0);
        }

        /// <summary>
        /// 设置单个日志文件的最大字节数，设置后启用按大小滚动
        /// </summary>
        /// <param name="maxSize">最大字节数</param>
        public static void SetMaxFileSize(long maxSize)
        {
            _maxFileSize = maxSize;
            _fileSizeLimitEnabled = true;
        }

        /// <summary>
        /// 设置滚动归档保留的日志文件数量
        /// </summary>
        /// <param name="maxCount">保留的归档文件数，超出部分删除</param>
        public static void SetMaxLogFileCount(int maxCount)
        {
            _maxLogFileCount = maxCount;
        }

        /// <summary>
        /// 设置日志文件输出目录，默认是当前目录下的 Logs
        /// </summary>
        /// <param name="path">目录路径</param>
        public static void SetLogPath(string path)
        {
            _logPath = path;
        }

        static void WriteToFile(string fileName, string msg)
        {
            if (_fileSizeLimitEnabled)
            {
                CheckAndRotateFile(fileName);
            }
            File.AppendAllText(fileName, msg, Encoding.UTF8);
        }

        static void CheckAndRotateFile(string fileName)
        {
            try
            {
                if (File.Exists(fileName))
                {
                    var fileInfo = new FileInfo(fileName);
                    if (fileInfo.Length >= _maxFileSize)
                    {
                        RotateFiles(fileName);
                    }
                }
            }
            catch { }
        }

        static void RotateFiles(string fileName)
        {
            try
            {
                var baseName = Path.GetFileNameWithoutExtension(fileName);
                var ext = Path.GetExtension(fileName);
                var dir = Path.GetDirectoryName(fileName);

                var timestamp = DateTimeHelper.ToString("yyyyMMdd_HHmmss");
                var archiveName = Path.Combine(dir, $"{baseName}_{timestamp}{ext}");
                File.Move(fileName, archiveName);

                CleanupOldFiles(dir, baseName, ext);
            }
            catch { }
        }

        static void CleanupOldFiles(string dir, string baseName, string ext)
        {
            try
            {
                var files = Directory.GetFiles(dir, $"{baseName}_*{ext}")
                    .OrderByDescending(f => f)
                    .Skip(_maxLogFileCount);

                foreach (var file in files)
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// 日志
        /// </summary>
        static LogHelper()
        {
            _cache = new ConcurrentQueue<LogItem>();

            _logPath = PathHelper.GetCurrentPath("Logs");

            TaskHelper.LongRunning(() =>
            {
                while (true)
                {
                    if (_cache.IsEmpty)
                    {
                        ThreadHelper.Sleep(500);
                    }
                    else
                    {
                        var count = _cache.Count;

                        for (int i = 0; i < count; i++)
                        {
                            if (_cache.TryDequeue(out LogItem logItem))
                            {
                                try
                                {
                                    var fileName = PathHelper.GetFilePath(_logPath, logItem.Type + DateTimeHelper.ToString("yyyyMMdd") + ".log");
                                    var msg = $"{logItem.Time}   {logItem.Type}   {logItem.Msg}{Environment.NewLine}";
                                    Console.WriteLine(msg);
                                    WriteToFile(fileName, msg);
                                }
                                catch { }
                            }
                        }
                    }
                }
            });
        }

        /// <summary>
        /// 写入一条日志到内存缓存
        /// </summary>
        /// <param name="type">日志类型</param>
        /// <param name="msg">日志内容</param>
        static void Write(string type, string msg)
        {
            _cache.Enqueue(new LogItem() { Type = type, Msg = msg, Time = DateTimeHelper.ToString() });
        }

        /// <summary>
        /// 记录错误日志，异常与附加参数会被序列化后写入
        /// </summary>
        /// <param name="des">错误描述</param>
        /// <param name="ex">异常对象</param>
        /// <param name="params">附加参数，可为 null</param>
        public static void Error(string des, Exception ex, params object[] @params)
        {
            string paramStr = string.Empty;

            if (@params != null && @params.Any())
            {
                paramStr = SerializeHelper.Serialize(@params);
            }
            Write($"[Error]", $"{des}\terr:{SerializeHelper.Serialize(ex)},params:{paramStr}");
        }

        /// <summary>
        /// 记录警告日志，异常与附加参数会被序列化后写入
        /// </summary>
        /// <param name="des">警告描述</param>
        /// <param name="ex">异常对象</param>
        /// <param name="params">附加参数，可为 null</param>
        public static void Warn(string des, Exception ex, params object[] @params)
        {
            string paramStr = string.Empty;

            if (@params != null && @params.Any())
            {
                paramStr = SerializeHelper.Serialize(@params);
            }
            Write($"[Warn]", $"{des}\terr:{SerializeHelper.Serialize(ex)},params:{paramStr}");
        }

        /// <summary>
        /// 记录信息日志，附加参数会被序列化后写入
        /// </summary>
        /// <param name="des">信息描述</param>
        /// <param name="params">附加参数，可为 null</param>
        public static void Info(string des, params object[] @params)
        {
            string paramStr = string.Empty;

            if (@params != null && @params.Any())
            {
                paramStr = SerializeHelper.Serialize(@params);
            }
            Write($"[Info]", $"{des}\tparams:{paramStr}");
        }

        /// <summary>
        /// 记录调试日志，输出到控制台与日志文件
        /// </summary>
        /// <remarks>
        /// 输出受 <see cref="DebugEnabled"/> 控制，关闭时不构造字符串、不序列化参数、不产生任何输出。
        /// 首次传入异常时会有一次性的 JSON 契约初始化开销（约几十毫秒），热路径不要高频调用带异常的 Debug。
        /// </remarks>
        /// <param name="des">调试描述</param>
        /// <param name="params">附加参数，可为 null</param>
        public static void Debug(string des, params object[] @params)
        {
            if (!DebugEnabled) return;

            string paramStr = string.Empty;

            if (@params != null && @params.Any())
            {
                paramStr = SerializeHelper.Serialize(@params);
            }
            Write($"[Debug]", $"{des}\tparams:{paramStr}");
        }

        /// <summary>
        /// 记录字节数据的调试日志，按 UTF-8 解码，输出到控制台与日志文件
        /// </summary>
        /// <remarks>
        /// 输出受 <see cref="DebugEnabled"/> 控制，关闭时不解码字节、不产生任何输出。
        /// </remarks>
        /// <param name="des">调试描述</param>
        /// <param name="data">字节数据，为 null 或空时记录「内容为空」</param>
        public static void Debug(string des, byte[] data)
        {
            if (!DebugEnabled) return;

            var result = "内容为空";
            if (data != null && data.Any())
            {
                result = Encoding.UTF8.GetString(data);
            }
            Write("[Debug]", $"{des}\t{result}");
        }
    }

    /// <summary>
    /// 日志条目，保存日志类型、内容与入队时刻
    /// </summary>
    internal struct LogItem
    {
        public string Type { get; set; }

        public string Msg { get; set; }

        public string Time { get; set; }
    }
}