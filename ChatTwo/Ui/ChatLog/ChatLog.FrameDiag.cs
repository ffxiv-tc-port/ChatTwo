using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ChatTwo.Ui.ChatLog;

// Slow-frame diagnostics for the whole Draw handler: counts are summed into a struct field every frame and only a
// frame over the threshold is kept; text is built only when a line is written, at most once a minute.
// Draw thread only. Counts only, never message text or names.
public partial class ChatLog
{
    private struct DrawFrameStats
    {
        public long Ticks;
        public long LogTicks;
        public long LockWaitTicks;
        public int Tabs;
        public int PopoutTabs;
        public int BusySkips;
        public int Messages;
        public int MaxTabMessages;
        public int Walked;
        public int Drawn;
        public int Unmeasured;
        public int LayoutChanged;
        public int Dummy;
        public int Collapsed;
        public int Passed;
        public int Runs;
        public int Rebuilds;
        public bool Reset;
        public bool Collapse;
        public bool Table;
        public int Gen0;
        public int Gen2;
        public ulong Cycles;
        public uint PageFaults;
        public long Allocated;
        public long UpkeepTicks;
        public long FullDrawTicks;
        public long SlowRowTicks;
        public bool SlowRowFull;
        public int SlowRowChunks;
        public int SlowRowChars;
        public int SlowRowIcons;
    }

    // Thread cycles tell time on the CPU from time off it (preempted, or waiting on a page fault): a slow frame whose
    // cycles look like a normal frame's spent its extra time off the CPU. Page faults are the whole process's.
    [DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static extern bool GetProcessMemoryInfo(nint process, out ProcessMemoryCounters counters, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    private static uint PageFaultCount()
        => GetProcessMemoryInfo(GetCurrentProcess(), out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? counters.PageFaultCount : 0;

    private static ulong ThreadCycles() => QueryThreadCycleTime(GetCurrentThread(), out var cycles) ? cycles : 0;

    private static readonly long SlowFrameTicks = Stopwatch.Frequency * 8 / 1000;
    private const long SlowFrameLogIntervalMs = 60_000;

    private DrawFrameStats FrameDiag;
    private long FrameDiagStart;
    private DrawFrameStats WorstSlowFrame;
    private DrawFrameStats LastNormalFrame;
    private int SlowFrames;
    private int FramesSinceSlowLog;
    private long SlowTicksSum;
    // Cycles per Stopwatch tick over the normal frames since the last line: converts a slow frame's cycles to time.
    private double NormalCycles;
    private double NormalTicks;
    // Environment.TickCount64 of the last line; 0 = none yet, which lets the first slow frame be written at once.
    private long LastSlowLogMs;

    // Read once per frame so Begin and End agree. When the option is switched back on after being off,
    // the window restarts from then instead of reporting across the time it was off.
    private bool FrameDiagOn;
    private bool FrameDiagWasOff;

    private void BeginFrameDiag()
    {
        FrameDiagOn = Plugin.Config.SlowFrameDiagnostics;
        if (!FrameDiagOn)
        {
            FrameDiagWasOff = true;
            return;
        }

        if (FrameDiagWasOff)
        {
            FrameDiagWasOff = false;
            SlowFrames = 0;
            FramesSinceSlowLog = 0;
            SlowTicksSum = 0;
            NormalCycles = 0;
            NormalTicks = 0;
            WorstSlowFrame = default;
            LastSlowLogMs = Environment.TickCount64;
        }

        FrameDiag = default;
        FrameDiag.Gen0 = GC.CollectionCount(0);
        FrameDiag.Gen2 = GC.CollectionCount(2);
        FrameDiag.Allocated = GC.GetAllocatedBytesForCurrentThread();
        FrameDiag.PageFaults = PageFaultCount();
        FrameDiag.Cycles = ThreadCycles();
        FrameDiagStart = Stopwatch.GetTimestamp();
    }

    public void EndFrameDiag()
    {
        if (!FrameDiagOn)
            return;

        FrameDiag.Ticks = Stopwatch.GetTimestamp() - FrameDiagStart;
        FrameDiag.Cycles = ThreadCycles() - FrameDiag.Cycles;
        FrameDiag.PageFaults = PageFaultCount() - FrameDiag.PageFaults;
        FrameDiag.Allocated = GC.GetAllocatedBytesForCurrentThread() - FrameDiag.Allocated;
        FrameDiag.Gen0 = GC.CollectionCount(0) - FrameDiag.Gen0;
        FrameDiag.Gen2 = GC.CollectionCount(2) - FrameDiag.Gen2;
        FramesSinceSlowLog++;

        if (FrameDiag.Ticks >= SlowFrameTicks)
        {
            SlowFrames++;
            SlowTicksSum += FrameDiag.Ticks;
            if (FrameDiag.Ticks > WorstSlowFrame.Ticks)
                WorstSlowFrame = FrameDiag;
        }
        else
        {
            LastNormalFrame = FrameDiag;
            NormalCycles += FrameDiag.Cycles;
            NormalTicks += FrameDiag.Ticks;
        }

        if (SlowFrames == 0)
            return;

        var nowMs = Environment.TickCount64;
        if (nowMs - LastSlowLogMs < SlowFrameLogIntervalMs)
            return;

        WriteSlowFrameLine(LastSlowLogMs == 0 ? 0 : (nowMs - LastSlowLogMs) / 1000);
        LastSlowLogMs = nowMs;
        SlowFrames = 0;
        FramesSinceSlowLog = 0;
        SlowTicksSum = 0;
        NormalCycles = 0;
        NormalTicks = 0;
        WorstSlowFrame = default;
    }

    private void WriteSlowFrameLine(long windowSeconds)
    {
        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        static string YesNo(bool value) => value ? "是" : "否";

        var w = WorstSlowFrame;
        var n = LastNormalFrame;
        var span = windowSeconds == 0 ? "載入以來" : $"過去 {windowSeconds} 秒";
        var rate = NormalTicks > 0 ? NormalCycles / NormalTicks : 0;
        var onCpu = rate > 0 ? $"{Ms((long)(w.Cycles / rate)):F1} ms" : "?";
        Plugin.Log.Information(
            $"[繪製慢幀] {span} {SlowFrames}/{FramesSinceSlowLog} 幀超過 8 ms（平均 {Ms(SlowTicksSum) / SlowFrames:F1} ms）。"
            + $"最慢一幀 {Ms(w.Ticks):F1} ms：訊息迴圈 {Ms(w.LogTicks):F1} ms、等鎖 {Ms(w.LockWaitTicks):F1} ms（忙碌略過 {w.BusySkips} 次）；"
            + $"分頁 {w.Tabs} 個（彈出視窗 {w.PopoutTabs} 個）、訊息 {w.Messages} 則（單一分頁最多 {w.MaxTabMessages}）；"
            + $"迴圈走過 {w.Walked} 列＝完整畫 {w.Drawn}（其中未量高度 {w.Unmeasured}、版面變了重量 {w.LayoutChanged}）＋佔位跳過 {w.Dummy}；"
            + $"整段略過 {w.Passed} 列（{w.Runs} 段）、重複摺疊 {w.Collapsed} 則、重建列索引 {w.Rebuilds} 次；"
            + $"重設高度={YesNo(w.Reset)}、摺疊重複={YesNo(w.Collapse)}、表格樣式={YesNo(w.Table)}、繪製上限 {Plugin.Config.MaxLinesToRender}；GC 第0代 {w.Gen0} 次、第2代 {w.Gen2} 次。"
            + $"在 CPU 上約 {onCpu}（CPU 週期 {w.Cycles / 1e6:F1} 百萬）、整個行程分頁錯誤 {w.PageFaults} 次、本執行緒配置 {w.Allocated / 1024.0:F1} KB；"
            + $"列索引維護 {Ms(w.UpkeepTicks):F2} ms、完整畫合計 {Ms(w.FullDrawTicks):F2} ms、最慢一列 {Ms(w.SlowRowTicks):F2} ms"
            + $"（{(w.SlowRowFull ? "完整畫" : "佔位")}，片段 {w.SlowRowChunks} 個、{w.SlowRowChars} 字、圖示 {w.SlowRowIcons} 個）。"
            + $"對照上一個正常幀 {Ms(n.Ticks):F1} ms：訊息迴圈 {Ms(n.LogTicks):F1} ms、訊息 {n.Messages} 則、走過 {n.Walked} 列、完整畫 {n.Drawn} 列、整段略過 {n.Passed} 列、"
            + $"CPU 週期 {n.Cycles / 1e6:F1} 百萬、分頁錯誤 {n.PageFaults} 次、配置 {n.Allocated / 1024.0:F1} KB、完整畫合計 {Ms(n.FullDrawTicks):F2} ms、最慢一列 {Ms(n.SlowRowTicks):F2} ms。");
    }

    private void NoteUpkeep(long startTimestamp)
        => FrameDiag.UpkeepTicks += Stopwatch.GetTimestamp() - startTimestamp;

    private void NoteRow(long startTimestamp, bool full, Message message)
    {
        var ticks = Stopwatch.GetTimestamp() - startTimestamp;
        if (full)
            FrameDiag.FullDrawTicks += ticks;
        if (ticks <= FrameDiag.SlowRowTicks)
            return;

        FrameDiag.SlowRowTicks = ticks;
        FrameDiag.SlowRowFull = full;
        FrameDiag.SlowRowChunks = message.Sender.Count + message.Content.Count;
        FrameDiag.SlowRowChars = 0;
        FrameDiag.SlowRowIcons = 0;
        foreach (var chunk in message.Content)
        {
            if (chunk is TextChunk text)
                FrameDiag.SlowRowChars += text.Content?.Length ?? 0;
            else if (chunk is IconChunk)
                FrameDiag.SlowRowIcons++;
        }
    }

    private void NoteLockWait(long startTimestamp, bool acquired)
    {
        FrameDiag.LockWaitTicks += Stopwatch.GetTimestamp() - startTimestamp;
        if (!acquired)
            FrameDiag.BusySkips++;
    }

    private void NoteMessageLoop(long startTimestamp, int messages, int walked, int drawn, int unmeasured, int layoutChanged, int dummy, int collapsed, int passed, int runs, bool reset, bool rebuilt, bool isTable)
    {
        FrameDiag.LogTicks += Stopwatch.GetTimestamp() - startTimestamp;
        FrameDiag.Tabs++;
        FrameDiag.Messages += messages;
        if (messages > FrameDiag.MaxTabMessages)
            FrameDiag.MaxTabMessages = messages;
        FrameDiag.Walked += walked;
        FrameDiag.Drawn += drawn;
        FrameDiag.Unmeasured += unmeasured;
        FrameDiag.LayoutChanged += layoutChanged;
        FrameDiag.Dummy += dummy;
        FrameDiag.Collapsed += collapsed;
        FrameDiag.Passed += passed;
        FrameDiag.Runs += runs;
        if (rebuilt)
            FrameDiag.Rebuilds++;
        FrameDiag.Reset |= reset;
        FrameDiag.Collapse |= Plugin.Config.CollapseDuplicateMessages;
        FrameDiag.Table |= isTable;
    }
}
