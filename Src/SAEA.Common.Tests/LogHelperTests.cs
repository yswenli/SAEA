/****************************************************************************
 * 
  ____    _    _____    _      ____             _        _   
 / ___|  / \  | ____|  / \    / ___|  ___   ___| | _____| |_ 
 \___ \ / _ \ |  _|   / _ \   \___ \ / _ \ / __| |/ / _ \ __|
  ___) / ___ \| |___ / ___ \   ___) | (_) | (__|   <  __/ |_ 
 |____/_/   \_\_____/_/   \_\ |____/ \___/ \___|_|\_\___|\__|
                                                                
 *Copyright (c) yswenli All Rights Reserved.
*CLR版本： net10.0
*机器名称：WALLE
*公司名称：yswenli
*命名空间：SAEA.Common.Tests
*文件名： LogHelperTests
*版本号： net10.0
*唯一标识：d6c51191-4bb5-4fad-b46a-34d4d586194c
*当前的用户域：WALLE
*创建人： yswenli
*电子邮箱：yswenli@outlook.com
*创建时间：2026/12/4 15:10:00
*描述：LogHelper.DebugEnabled 开关与 Debug 只输出一次的单元测试
*
*=====================================================================
*修改标记
*修改时间：2026/12/4 15:10:00
*修改人： yswenli
*版本号： net10.0
*描述：新建用例，锁定关闭开关时不产生输出、重新开启后同一句只输出一次
*
*****************************************************************************/
using System;
using System.IO;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SAEA.Common.Tests
{
    /// <summary>
    /// LogHelper 调试日志开关与去重用例：关闭后不输出，开启后同一条只出现一次。
    /// </summary>
    [TestClass]
    public class LogHelperTests
    {
        /// <summary>
        /// 关闭 DebugEnabled 时不写控制台也不入队；重新开启后同一标记只输出一次。
        /// </summary>
        [TestMethod]
        public void DebugEnabled_SetFalse_SuppressesDebugAndEnabledWritesOnce()
        {
            var originalOut = Console.Out;
            var originalEnabled = LogHelper.DebugEnabled;
            var marker = "LogHelperTests-marker-" + Guid.NewGuid().ToString("N");
            var writer = new StringWriter();

            try
            {
                Console.SetOut(writer);

                LogHelper.DebugEnabled = false;
                LogHelper.Debug(marker);

                // 后台线程空闲时以 500ms 为周期轮询队列，等两轮足以排除「已入队但尚未写出」。
                Thread.Sleep(1200);

                Assert.IsFalse(writer.ToString().Contains(marker), "关闭 DebugEnabled 后不应产生任何控制台输出。");

                LogHelper.DebugEnabled = true;
                LogHelper.Debug(marker);

                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (!writer.ToString().Contains(marker) && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(20);
                }

                var output = writer.ToString();

                Assert.IsTrue(output.Contains(marker), "重新开启 DebugEnabled 后调试日志应在 3 秒内写出。");
                Assert.AreEqual(1, CountOccurrences(output, marker), "同一条调试日志只能输出一次，不能同时被直接写出和后台队列重复写出。");
            }
            finally
            {
                LogHelper.DebugEnabled = originalEnabled;
                Console.SetOut(originalOut);
                writer.Dispose();
            }
        }

        /// <summary>
        /// 统计文本中指定子串出现的次数。
        /// </summary>
        /// <param name="text">待搜索文本</param>
        /// <param name="value">目标子串</param>
        /// <returns>出现次数</returns>
        private static int CountOccurrences(string text, string value)
        {
            var count = 0;
            var index = 0;

            while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }

            return count;
        }
    }
}