using System.Diagnostics;

namespace Neon75ExtremeTool
{
    /// <summary>
    /// 单调毫秒时钟。
    /// 原本各处用的是 Environment.TickCount64（.NET Core 3.0+ 才有的 API），
    /// .NET Framework 4.8 上不存在，而且 Environment.TickCount 是 int、
    /// 约 49 天就会溢出成负数，用来做时间差会突然算出个天大的值。
    /// Stopwatch 是单调递增的，没有溢出问题，语义也正好对上。
    /// </summary>
    internal static class Clock
    {
        private static readonly Stopwatch Sw = Stopwatch.StartNew();
        public static long Ms { get { return Sw.ElapsedMilliseconds; } }
    }
}
