namespace VintageHorizons;

/// <summary>Paired timestamps, scoped to one submitted frame. Poll only the oldest frame,
/// and only once its final timestamp is available. Pairs can nest without a GL target conflict.</summary>
internal sealed class LodFrameGpuQueries : IDisposable
{
    internal const int MaxSpans = 64;
    const int BufferedFrames = 12;
    const int ReadDelay = 3;

    internal readonly record struct Span(string Name, long BeginNs, long EndNs);

    sealed class Slot
    {
        public readonly int[] Queries = new int[MaxSpans * 2];
        public readonly string?[] Names = new string?[MaxSpans];
        public readonly bool[] Closed = new bool[MaxSpans];
        public int Count;
        public int Frame;
        public int LastQuery;
        public long Sequence;
    }

    readonly ILodGpuTimerApi api;
    readonly Slot[] slots = Enumerable.Range(0, BufferedFrames).Select(_ => new Slot()).ToArray();
    readonly Queue<Slot> pending = new(BufferedFrames);
    Slot? writing;
    int next;

    public LodFrameGpuQueries(ILodGpuTimerApi api) => this.api = api;

    public int PendingCount => pending.Count;
    public int DroppedFrames { get; private set; }
    public int DroppedSpans { get; private set; }
    public int OmittedSpans { get; private set; }

    public void BeginFrame(int frame, long sequence)
    {
        if (pending.Count == slots.Length)
        {
            DroppedFrames++;
            return;
        }
        writing = slots[next];
        next = (next + 1) % slots.Length;
        writing.Frame = frame;
        writing.Sequence = sequence;
        writing.Count = 0;
        writing.LastQuery = 0;
    }

    public int Begin(string name)
    {
        if (writing == null) return -1;
        if (writing.Count == MaxSpans)
        {
            DroppedSpans++;
            return -1;
        }
        int index = writing.Count++;
        writing.Names[index] = name;
        writing.Closed[index] = false;
        Stamp(writing, index * 2);
        return index;
    }

    public void End(int index)
    {
        if (writing == null || index < 0) return;
        Stamp(writing, index * 2 + 1);
        writing.Closed[index] = true;
    }

    void Stamp(Slot slot, int index)
    {
        ref int query = ref slot.Queries[index];
        if (query == 0) query = api.CreateQuery();
        api.RecordTimestamp(query);
        slot.LastQuery = query;
    }

    public void EndFrame()
    {
        if (writing == null) return;
        // Keep empty submissions in the FIFO too, so slots always return in issue order.
        pending.Enqueue(writing);
        writing = null;
    }

    public bool TryRead(long sequence, out int frame, out Span[] samples)
    {
        frame = -1;
        samples = [];
        if (!pending.TryPeek(out Slot? slot) || sequence - slot.Sequence < ReadDelay)
            return false;
        long last = 0;
        if (slot.LastQuery != 0 && !api.TryGetResultNanoseconds(slot.LastQuery, out last))
            return false;

        Span[] spans = slot.Count == 0 ? [] : new Span[slot.Count];
        int count = 0;
        for (int i = 0; i < slot.Count; i++)
        {
            if (!slot.Closed[i])
            {
                OmittedSpans++;
                continue;
            }
            if (!Read(slot.Queries[i * 2], out long begin)
                || !Read(slot.Queries[i * 2 + 1], out long end) || end < begin)
            {
                OmittedSpans++;
                continue;
            }
            spans[count++] = new Span(slot.Names[i]!, begin, end);
        }
        if (count != spans.Length) Array.Resize(ref spans, count);
        pending.Dequeue();
        frame = slot.Frame;
        samples = spans;
        return true;

        bool Read(int query, out long value)
        {
            if (query != slot.LastQuery) return api.TryGetResultNanoseconds(query, out value);
            value = last;
            return true;
        }
    }

    public void Dispose()
    {
        foreach (Slot slot in slots)
        foreach (int query in slot.Queries)
        {
            if (query == 0) continue;
            try { api.DeleteQuery(query); }
            catch { /* A diagnostic must not prevent context teardown. */ }
        }
    }
}
