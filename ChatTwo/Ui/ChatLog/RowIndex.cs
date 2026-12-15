namespace ChatTwo.Ui.ChatLog;

/// <summary>
/// One entry per row of a tab's message window, in draw order: the row's first message (a stream index the caller
/// maps to the list), how many messages it collapses, and how much vertical space it took when last drawn.
/// Lets the draw loop jump over runs of rows it does not have to touch without walking them.
/// </summary>
/// <remarks>
/// Pure data, no ImGui; draw thread only. An advance is NaN while unknown and counts as 0 in sums; known advances are
/// clamped to 0 or more so sums never decrease. A forced row is one the caller must visit itself.
/// </remarks>
public sealed class RowIndex
{
    private int[] First = new int[256];
    private int[] Size = new int[256];
    private float[] Adv = new float[256];
    private float[] StampW = new float[256];
    private sbyte[] Sides = new sbyte[256];
    private double[] Prefix = new double[257];
    private ulong[] Forced = new ulong[4];

    // Live rows are physical [Base, End). Prefix[p] - Prefix[q] is the sum of known advances of [q, p); entries
    // after DirtyFrom are stale until EnsurePrefix. Prefix[Base] is any origin.
    private int Base;
    private int End;
    private int DirtyFrom;

    // Physical indices of rows collapsing more than one message, ascending: rows only grow at the end and leave
    // at the front, so this stays sorted.
    private int[] Heads = new int[64];
    private int HeadsStart;
    private int HeadsEnd;

    public int Count => End - Base;
    public int HeadCount => HeadsEnd - HeadsStart;

    public int FirstMessage(int row) => First[Base + row];
    public int GroupSize(int row) => Size[Base + row];
    public float Advance(int row) => Adv[Base + row];
    public bool IsForced(int row) => IsForcedPhysical(Base + row);
    public int HeadRow(int k) => Heads[HeadsStart + k] - Base;
    public float StampWidth(int row) => StampW[Base + row];
    public void SetStampWidth(int row, float width) => StampW[Base + row] = width;

    /// <summary>The screen side a group head's height was measured on (see Message.RowLayoutSide); 0 = none.</summary>
    public int Side(int row) => Sides[Base + row];
    public void SetSide(int row, int side) => Sides[Base + row] = (sbyte)side;

    /// <summary>Index (for <see cref="HeadRow"/>) of the first group head at or after <paramref name="row"/>.</summary>
    public int FirstHeadFrom(int row)
    {
        int lo = HeadsStart, hi = HeadsEnd;
        var limit = Base + row;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Heads[mid] < limit)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo - HeadsStart;
    }

    public void Clear()
    {
        Array.Clear(Forced);
        Base = End = DirtyFrom = 0;
        Prefix[0] = 0;
        HeadsStart = HeadsEnd = 0;
    }

    public void Append(int firstMessage, float advance, bool forced)
    {
        if (End == First.Length)
            MakeRoom();

        var p = End++;
        First[p] = firstMessage;
        Size[p] = 1;
        Adv[p] = advance;
        StampW[p] = float.NaN;
        Sides[p] = 0;
        SetForcedPhysical(p, forced);
        Prefix[p + 1] = Prefix[p] + Known(advance);
        if (DirtyFrom == p)
            DirtyFrom = p + 1;
    }

    /// <summary>The last row takes the next message as well.</summary>
    public void GrowLast()
    {
        var p = End - 1;
        if (++Size[p] == 2)
        {
            if (HeadsEnd == Heads.Length)
                MakeHeadRoom();
            Heads[HeadsEnd++] = p;
        }
    }

    public void DropFront(int rows)
    {
        rows = Math.Min(rows, Count);
        for (var p = Base; p < Base + rows; p++)
            SetForcedPhysical(p, false);

        Base += rows;
        while (HeadsStart < HeadsEnd && Heads[HeadsStart] < Base)
            HeadsStart++;
        if (DirtyFrom < Base)
            DirtyFrom = Base;
    }

    /// <summary>The first row loses its first <paramref name="messages"/> messages; its next one heads it now.</summary>
    public void TrimFirst(int messages)
    {
        First[Base] += messages;
        Size[Base] -= messages;
        if (Size[Base] < 2 && HeadsStart < HeadsEnd && Heads[HeadsStart] == Base)
            HeadsStart++;
    }

    public void SetAdvance(int row, float advance)
    {
        var p = Base + row;
        if (BitConverter.SingleToInt32Bits(Adv[p]) == BitConverter.SingleToInt32Bits(advance))
            return;

        Adv[p] = advance;
        if (p < DirtyFrom)
            DirtyFrom = p;
    }

    public void SetForced(int row, bool value) => SetForcedPhysical(Base + row, value);

    /// <summary>First forced row at or after <paramref name="row"/>, or <see cref="Count"/>.</summary>
    public int NextForced(int row)
    {
        var p = Base + row;
        if (p >= End)
            return Count;

        var word = p >> 6;
        var bits = Forced[word] & (ulong.MaxValue << (p & 63));
        while (bits == 0)
        {
            if (++word << 6 >= End)
                return Count;
            bits = Forced[word];
        }

        return Math.Min(Count, (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits) - Base);
    }

    /// <summary>Sum of the known advances of rows [from, to).</summary>
    public double Sum(int from, int to)
    {
        EnsurePrefix();
        return Prefix[Base + to] - Prefix[Base + from];
    }

    /// <summary>The last row in [from, to) collapsing more than one message, or -1.</summary>
    public int LastHeadIn(int from, int to)
    {
        int lo = HeadsStart, hi = HeadsEnd;
        var limit = Base + to;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Heads[mid] < limit)
                lo = mid + 1;
            else
                hi = mid;
        }

        if (lo == HeadsStart)
            return -1;

        var row = Heads[lo - 1] - Base;
        return row >= from ? row : -1;
    }

    /// <summary>
    /// Row <paramref name="row"/> starts at <paramref name="y"/>. Returns <paramref name="row"/> when the caller has to
    /// visit it (forced, or it overlaps (top, bottom)), otherwise the end of the run [row, end) it can pass over at once:
    /// rows ending at or above top, or starting at or below bottom, up to the next forced row.
    /// </summary>
    public int SkipEnd(int row, double y, double top, double bottom)
    {
        if (IsForced(row))
            return row;

        var next = NextForced(row);
        if (y >= bottom)
            return next;

        return FirstEndingAfter(row, next, top - y);
    }

    // Smallest k in [from, to) with Sum(from, k + 1) > distance, or to.
    private int FirstEndingAfter(int from, int to, double distance)
    {
        EnsurePrefix();
        var target = Prefix[Base + from] + distance;
        int lo = Base + from, hi = Base + to;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Prefix[mid + 1] > target)
                hi = mid;
            else
                lo = mid + 1;
        }

        return lo - Base;
    }

    private static double Known(float advance) => float.IsNaN(advance) || advance < 0 ? 0 : advance;

    private void EnsurePrefix()
    {
        if (DirtyFrom >= End)
            return;

        for (var p = Math.Max(DirtyFrom, Base); p < End; p++)
            Prefix[p + 1] = Prefix[p] + Known(Adv[p]);
        DirtyFrom = End;
    }

    private bool IsForcedPhysical(int p) => (Forced[p >> 6] & (1UL << (p & 63))) != 0;

    private void SetForcedPhysical(int p, bool value)
    {
        if (value)
            Forced[p >> 6] |= 1UL << (p & 63);
        else
            Forced[p >> 6] &= ~(1UL << (p & 63));
    }

    // Moves the live rows to the start, growing the arrays when they are more than half full.
    private void MakeRoom()
    {
        var count = Count;
        var capacity = count * 2 > First.Length ? First.Length * 2 : First.Length;
        var forced = new bool[count];
        for (var i = 0; i < count; i++)
            forced[i] = IsForcedPhysical(Base + i);

        First = Moved(First, capacity);
        Size = Moved(Size, capacity);
        Adv = Moved(Adv, capacity);
        StampW = Moved(StampW, capacity);
        Sides = Moved(Sides, capacity);
        if (Prefix.Length != capacity + 1)
            Prefix = new double[capacity + 1];
        if (Forced.Length != (capacity + 63) / 64)
            Forced = new ulong[(capacity + 63) / 64];
        else
            Array.Clear(Forced);

        for (var i = 0; i < count; i++)
            SetForcedPhysical(i, forced[i]);
        for (var h = HeadsStart; h < HeadsEnd; h++)
            Heads[h] -= Base;

        End = count;
        Base = 0;
        Prefix[0] = 0;
        DirtyFrom = 0;
        EnsurePrefix();
    }

    private T[] Moved<T>(T[] array, int capacity)
    {
        var target = array.Length == capacity ? array : new T[capacity];
        Array.Copy(array, Base, target, 0, Count);
        return target;
    }

    private void MakeHeadRoom()
    {
        var count = HeadCount;
        var target = count * 2 > Heads.Length ? new int[Heads.Length * 2] : Heads;
        Array.Copy(Heads, HeadsStart, target, 0, count);
        Heads = target;
        HeadsStart = 0;
        HeadsEnd = count;
    }
}
