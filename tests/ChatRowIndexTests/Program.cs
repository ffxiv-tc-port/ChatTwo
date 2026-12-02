using System.Diagnostics;
using ChatTwo.Ui.ChatLog;

// 離線測試：RowIndex（聊天視窗訊息迴圈「哪些列要親自畫、哪些可以整段略過」）。
// 執行：dotnet run -c Release --project tests/ChatRowIndexTests/ChatRowIndexTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。
// 判準：照抄迴圈用法（SkipEnd → 整段略過或造訪一列，造訪的列照「真的高度」前進）跑出的造訪清單與終點，
// 必須等於逐列暴力走法（造訪＝強制，或列與 (top, bottom) 重疊）。校準：兩個故意寫錯的版本必須被抓到。

internal static class Program
{
    private static int failures;
    private static int passes;

    private delegate int SkipEndFn(RowIndex rows, int row, double y, double top, double bottom);

    private static readonly SkipEndFn Real = (rows, row, y, top, bottom) => rows.SkipEnd(row, y, top, bottom);

    private static int Main()
    {
        Run(nameof(EmptyTab), EmptyTab);
        Run(nameof(SingleRow), SingleRow);
        Run(nameof(AllUnmeasured), AllUnmeasured);
        Run(nameof(CollapsedRows), CollapsedRows);
        Run(nameof(ScrolledToTopAndBottom), ScrolledToTopAndBottom);
        Run(nameof(ZeroHeightRows), ZeroHeightRows);
        Run(nameof(TenThousandRowsRandomViews), TenThousandRowsRandomViews);
        Run(nameof(RandomEditsMatchModel), RandomEditsMatchModel);
        Run(nameof(CalibrationWrongExpectationFails), CalibrationWrongExpectationFails);
        Run(nameof(CalibrationMutantPlannersAreCaught), CalibrationMutantPlannersAreCaught);
        Timing();

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
        }
        catch (Exception e)
        {
            Check(name + " threw", false, e.ToString());
        }
    }

    private static bool Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            passes++;
            return true;
        }

        failures++;
        Console.WriteLine($"FAIL {name} {detail}");
        return false;
    }

    // ---- the loop as DrawMessages runs it, and the brute-force answer ----

    private sealed record Plan(List<int> Visited, List<(int From, int To)> Runs, double EndY);

    // trueHeight: what drawing a row in full reveals (used for rows whose advance is unknown).
    private static Plan Walk(RowIndex rows, double y0, double top, double bottom, Func<int, double> trueHeight, SkipEndFn skipEnd)
    {
        var visited = new List<int>();
        var runs = new List<(int, int)>();
        var y = y0;
        for (var r = 0; r < rows.Count;)
        {
            var end = Math.Min(skipEnd(rows, r, y, top, bottom), rows.Count);
            if (end > r)
            {
                runs.Add((r, end));
                y += rows.Sum(r, end);
                r = end;
                continue;
            }

            visited.Add(r);
            y += Known(rows.Advance(r), trueHeight(r));
            r++;
        }

        return new Plan(visited, runs, y);
    }

    private static Plan BruteForce(RowIndex rows, double y0, double top, double bottom, Func<int, double> trueHeight)
    {
        var visited = new List<int>();
        var y = y0;
        for (var r = 0; r < rows.Count; r++)
        {
            var adv = Known(rows.Advance(r), trueHeight(r));
            if (rows.IsForced(r) || (y < bottom && y + adv > top))
                visited.Add(r);
            y += adv;
        }

        return new Plan(visited, [], y);
    }

    private static double Known(float advance, double ifUnknown) => float.IsNaN(advance) ? ifUnknown : Math.Max(0, advance);

    private static bool SamePlan(Plan walk, Plan brute, RowIndex rows, out string why)
    {
        why = "";
        if (!walk.Visited.SequenceEqual(brute.Visited))
        {
            why = $"visited {Fmt(walk.Visited)} vs brute {Fmt(brute.Visited)}";
            return false;
        }

        if (walk.EndY != brute.EndY)
        {
            why = $"end y {walk.EndY} vs {brute.EndY}";
            return false;
        }

        foreach (var (from, to) in walk.Runs)
            for (var r = from; r < to; r++)
                if (rows.IsForced(r))
                {
                    why = $"run {from}-{to} passes over forced row {r}";
                    return false;
                }

        return true;
    }

    private static string Fmt(List<int> list) => list.Count <= 12 ? "[" + string.Join(",", list) + "]" : $"[{list.Count} rows: {list[0]}..{list[^1]}]";

    private static RowIndex Rows(params float[] advances)
    {
        var rows = new RowIndex();
        for (var i = 0; i < advances.Length; i++)
            rows.Append(i, advances[i], float.IsNaN(advances[i]));
        return rows;
    }

    private static void Expect(string name, RowIndex rows, double y0, double top, double bottom, int[] visited, (int, int)[] runs, Func<int, double>? trueHeight = null)
    {
        trueHeight ??= _ => 20;
        var walk = Walk(rows, y0, top, bottom, trueHeight, Real);
        var brute = BruteForce(rows, y0, top, bottom, trueHeight);
        Check(name + " matches brute force", SamePlan(walk, brute, rows, out var why), why);
        Check(name + " visited", walk.Visited.SequenceEqual(visited), Fmt(walk.Visited));
        Check(name + " runs", walk.Runs.SequenceEqual(runs), string.Join(",", walk.Runs));
    }

    // ---- cases ----

    private static void EmptyTab()
    {
        var rows = new RowIndex();
        Check("empty count", rows.Count == 0);
        Check("empty next forced", rows.NextForced(0) == 0);
        Check("empty heads", rows.HeadCount == 0 && rows.LastHeadIn(0, 0) == -1);
        Expect("empty", rows, 0, -40, 340, [], []);
    }

    private static void SingleRow()
    {
        Expect("one row in view", Rows(20), 0, -40, 340, [0], []);
        Expect("one row above view", Rows(20), 0, 100, 400, [], [(0, 1)]);
        Expect("one row below view", Rows(20), 500, 100, 400, [], [(0, 1)]);
        Expect("one row ending exactly at top", Rows(20), 0, 20, 400, [], [(0, 1)]);
        Expect("one row starting exactly at bottom", Rows(20), 400, 100, 400, [], [(0, 1)]);

        var forced = Rows(20);
        forced.SetForced(0, true);
        Expect("one forced row out of view", forced, 0, 100, 400, [0], []);
        Expect("one unmeasured row", Rows(float.NaN), 0, 100, 400, [0], []);
    }

    private static void AllUnmeasured()
    {
        var rows = Rows(Enumerable.Repeat(float.NaN, 50).ToArray());
        Expect("all unmeasured", rows, 0, 100, 200, Enumerable.Range(0, 50).ToArray(), [], r => 10 + r % 7);
    }

    private static void CollapsedRows()
    {
        // messages 0-2 one group, 3 alone, 4-5 a group, 6 alone
        var rows = new RowIndex();
        rows.Append(0, 30, false);
        rows.GrowLast();
        rows.GrowLast();
        rows.Append(3, 20, false);
        rows.Append(4, 25, false);
        rows.GrowLast();
        rows.Append(6, float.NaN, true);

        Check("collapsed count", rows.Count == 4);
        Check("collapsed sizes", rows.GroupSize(0) == 3 && rows.GroupSize(1) == 1 && rows.GroupSize(2) == 2 && rows.GroupSize(3) == 1);
        Check("collapsed first messages", rows.FirstMessage(2) == 4 && rows.FirstMessage(3) == 6);
        Check("collapsed heads", rows.HeadCount == 2 && rows.HeadRow(0) == 0 && rows.HeadRow(1) == 2);
        Check("last head in all", rows.LastHeadIn(0, 4) == 2);
        Check("last head before row 2", rows.LastHeadIn(0, 2) == 0);
        Check("no head in row 1 alone", rows.LastHeadIn(1, 2) == -1);
        Check("collapsed sum", rows.Sum(0, 3) == 75);
        Expect("collapsed, only the last row on screen", rows, 0, 80, 300, [3], [(0, 3)]);

        // The window start moves past message 1: the first group keeps message 2 only.
        rows.TrimFirst(2);
        Check("trimmed size", rows.GroupSize(0) == 1 && rows.FirstMessage(0) == 2);
        Check("trimmed group is no head", rows.HeadCount == 1 && rows.HeadRow(0) == 2);

        rows.DropFront(2);
        Check("dropped count", rows.Count == 2 && rows.FirstMessage(0) == 4);
        Check("dropped heads", rows.HeadCount == 1 && rows.HeadRow(0) == 0 && rows.LastHeadIn(0, 2) == 0);
        Check("dropped sum", rows.Sum(0, 1) == 25);
        Check("dropped next forced", rows.NextForced(0) == 1);

        rows.GrowLast();
        Check("grown last is head", rows.HeadCount == 2 && rows.HeadRow(1) == 1 && rows.GroupSize(1) == 2);
    }

    private static void ScrolledToTopAndBottom()
    {
        var rows = Rows(Enumerable.Repeat(20f, 10_000).ToArray());
        Expect("10k at top", rows, 0, -40, 340, Enumerable.Range(0, 17).ToArray(), [(17, 10_000)]);
        Expect("10k at bottom", rows, 0, 199_660, 200_040, Enumerable.Range(9983, 17).ToArray(), [(0, 9983)]);

        // The real shape: the last row never gets measured, so it is always visited.
        rows.SetAdvance(9999, float.NaN);
        rows.SetForced(9999, true);
        Expect("10k scrolled up, last row unmeasured", rows, 0, 99_960, 100_340, [.. Enumerable.Range(4998, 19), 9999], [(0, 4998), (5017, 9999)]);
    }

    private static void ZeroHeightRows()
    {
        Expect("zero-height rows at the top edge", Rows(20, 0, 0, 20), 0, 20, 400, [3], [(0, 3)]);
        Expect("zero-height row inside view", Rows(20, 0, 20), 0, -40, 400, [0, 1, 2], []);
        Expect("zero-height rows below view", Rows(20, 0, 0), 0, -40, 20, [0], [(1, 3)]);
    }

    private static void TenThousandRowsRandomViews()
    {
        var random = new Random(1203);
        var advances = new float[10_000];
        var truth = new double[10_000];
        for (var i = 0; i < advances.Length; i++)
        {
            truth[i] = random.Next(8) == 0 ? 0 : random.Next(1, 120) / 2.0;
            advances[i] = random.Next(50) == 0 ? float.NaN : (float)truth[i];
        }

        var rows = Rows(advances);
        for (var i = 0; i < 300; i++)
            rows.SetForced(random.Next(rows.Count), true);

        var total = BruteForce(rows, 0, 0, 0, r => truth[r]).EndY;
        var bad = 0;
        string? firstWhy = null;
        for (var v = 0; v < 2000; v++)
        {
            var top = random.NextDouble() * (total + 400) - 200;
            var bottom = top + random.Next(0, 900);
            var walk = Walk(rows, 0, top, bottom, r => truth[r], Real);
            var brute = BruteForce(rows, 0, top, bottom, r => truth[r]);
            if (!SamePlan(walk, brute, rows, out var why))
            {
                bad++;
                firstWhy ??= $"top {top} bottom {bottom}: {why}";
            }
        }

        Check("10k random views match brute force", bad == 0, $"{bad} views differ; first: {firstWhy}");
    }

    // Random appends, growth, drops, trims and edits against a plain list, across the array resizes and compactions.
    private static void RandomEditsMatchModel()
    {
        var random = new Random(7);
        var rows = new RowIndex();
        var model = new List<(int First, int Size, float Adv, bool Forced)>();
        var stream = 0;
        var bad = 0;
        string? firstWhy = null;

        for (var op = 0; op < 40_000; op++)
        {
            var kind = random.Next(100);
            if (kind < 45 || model.Count == 0)
            {
                var adv = random.Next(10) == 0 ? float.NaN : random.Next(0, 60);
                var forced = random.Next(5) == 0;
                rows.Append(stream, adv, forced);
                model.Add((stream, 1, adv, forced));
                stream++;
            }
            else if (kind < 60)
            {
                rows.GrowLast();
                var last = model[^1];
                model[^1] = last with { Size = last.Size + 1 };
                stream++;
            }
            else if (kind < 75)
            {
                var n = Math.Min(model.Count, random.Next(0, 4));
                rows.DropFront(n);
                model.RemoveRange(0, n);
            }
            else if (kind < 80)
            {
                if (model[0].Size > 1)
                {
                    var m = random.Next(1, model[0].Size);
                    rows.TrimFirst(m);
                    model[0] = model[0] with { First = model[0].First + m, Size = model[0].Size - m };
                }
            }
            else if (kind < 92)
            {
                var r = random.Next(model.Count);
                var adv = random.Next(8) == 0 ? float.NaN : random.Next(0, 60);
                rows.SetAdvance(r, adv);
                model[r] = model[r] with { Adv = adv };
            }
            else
            {
                var r = random.Next(model.Count);
                var forced = random.Next(2) == 0;
                rows.SetForced(r, forced);
                model[r] = model[r] with { Forced = forced };
            }

            if (!SameAsModel(rows, model, random, out var why))
            {
                bad++;
                firstWhy ??= $"after op {op}: {why}";
                if (bad > 5)
                    break;
            }
        }

        Check("random edits match model", bad == 0, firstWhy ?? "");
        Check("random edits reached a large size", stream > 10_000, stream.ToString());
    }

    private static bool SameAsModel(RowIndex rows, List<(int First, int Size, float Adv, bool Forced)> model, Random random, out string why)
    {
        why = "";
        if (rows.Count != model.Count)
        {
            why = $"count {rows.Count} vs {model.Count}";
            return false;
        }

        for (var i = 0; i < model.Count; i++)
        {
            var (first, size, adv, forced) = model[i];
            if (rows.FirstMessage(i) != first || rows.GroupSize(i) != size || rows.IsForced(i) != forced
                || BitConverter.SingleToInt32Bits(rows.Advance(i)) != BitConverter.SingleToInt32Bits(adv))
            {
                why = $"row {i}: ({rows.FirstMessage(i)},{rows.GroupSize(i)},{rows.Advance(i)},{rows.IsForced(i)}) vs ({first},{size},{adv},{forced})";
                return false;
            }
        }

        var heads = Enumerable.Range(0, model.Count).Where(i => model[i].Size > 1).ToList();
        var got = Enumerable.Range(0, rows.HeadCount).Select(rows.HeadRow).ToList();
        if (!heads.SequenceEqual(got))
        {
            why = $"heads {Fmt(got)} vs {Fmt(heads)}";
            return false;
        }

        for (var probe = 0; probe < 4; probe++)
        {
            var a = random.Next(model.Count + 1);
            var b = random.Next(a, model.Count + 1);
            var sum = 0.0;
            for (var i = a; i < b; i++)
                sum += float.IsNaN(model[i].Adv) ? 0 : Math.Max(0, model[i].Adv);
            if (rows.Sum(a, b) != sum)
            {
                why = $"sum {a}-{b} {rows.Sum(a, b)} vs {sum}";
                return false;
            }

            var next = Enumerable.Range(a, model.Count - a).Where(i => model[i].Forced).DefaultIfEmpty(model.Count).First();
            if (rows.NextForced(a) != next)
            {
                why = $"next forced from {a}: {rows.NextForced(a)} vs {next}";
                return false;
            }

            var lastHead = heads.Where(h => h >= a && h < b).DefaultIfEmpty(-1).Last();
            if (rows.LastHeadIn(a, b) != lastHead)
            {
                why = $"last head in {a}-{b}: {rows.LastHeadIn(a, b)} vs {lastHead}";
                return false;
            }
        }

        return true;
    }

    // ---- calibration: the checks above must be able to fail ----

    private static void CalibrationWrongExpectationFails()
    {
        var rows = Rows(Enumerable.Repeat(20f, 100).ToArray());
        var walk = Walk(rows, 0, -40, 340, _ => 20, Real);
        var wrong = Enumerable.Range(0, 18).ToList(); // one row too many: row 17 starts at 340, the bottom edge
        Check("calibration: a deliberately wrong expectation is rejected", !walk.Visited.SequenceEqual(wrong));
        Check("calibration: the right expectation is accepted", walk.Visited.SequenceEqual(Enumerable.Range(0, 17)));
    }

    private static void CalibrationMutantPlannersAreCaught()
    {
        // Passes over one row more than allowed.
        SkipEndFn oneTooMany = (rows, row, y, top, bottom) =>
        {
            var end = rows.SkipEnd(row, y, top, bottom);
            return end > row && end < rows.Count ? end + 1 : end;
        };

        // Treats a row ending exactly at the top edge as visible (>= instead of >): visits one row too many.
        SkipEndFn edgeInclusive = (rows, row, y, top, bottom) => rows.SkipEnd(row, y, top - 0.25, bottom);

        foreach (var (name, mutant) in new[] { ("one row too many", oneTooMany), ("top edge inclusive", edgeInclusive) })
        {
            var random = new Random(99);
            var rows = Rows(Enumerable.Range(0, 2000).Select(_ => (float)random.Next(1, 40)).ToArray());
            var caught = 0;
            for (var v = 0; v < 200; v++)
            {
                // Tops on row boundaries, so the edge case actually happens.
                var top = rows.Sum(0, random.Next(rows.Count));
                var bottom = top + random.Next(1, 600);
                var walk = Walk(rows, 0, top, bottom, _ => 0, mutant);
                var brute = BruteForce(rows, 0, top, bottom, _ => 0);
                if (!SamePlan(walk, brute, rows, out _))
                    caught++;
            }

            Check($"calibration: mutant '{name}' is caught", caught > 0, "never differed from brute force");
        }
    }

    // ---- timing: the planner alone, one frame of a 10k-row tab ----

    private static void Timing()
    {
        var rows = Rows(Enumerable.Repeat(21f, 10_000).ToArray());
        rows.SetAdvance(9999, float.NaN);
        rows.SetForced(9999, true);
        var total = rows.Sum(0, 10_000);
        var views = new[] { ("bottom", total - 300), ("middle", total / 2), ("top", 0.0) };
        foreach (var (name, top) in views)
        {
            var frames = 200_000;
            var sw = Stopwatch.StartNew();
            var steps = 0;
            for (var f = 0; f < frames; f++)
            {
                var y = 0.0;
                for (var r = 0; r < rows.Count;)
                {
                    var end = rows.SkipEnd(r, y, top - 45, top + 345);
                    if (end > r)
                    {
                        y += rows.Sum(r, end);
                        r = end;
                    }
                    else
                    {
                        y += 21;
                        r++;
                    }

                    steps++;
                }
            }

            Console.WriteLine($"timing {name}: {sw.Elapsed.TotalMilliseconds * 1000 / frames:F2} us per frame, {steps / frames} steps per frame");
        }
    }
}
