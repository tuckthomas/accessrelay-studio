// Restart events have a CLR instance but no suspension identifier. Do not
// attribute an end to the most recent start while an earlier end is outstanding.
internal sealed class Suspensions
{
    private readonly List<(char Kind, long Tick)> _edges = [];
    internal List<object[]> Markers { get; } = [];
    internal List<long[]> Gaps { get; } = [];

    internal void Start(long tick, bool gc) => _edges.Add((gc ? 'S' : 'N', tick));
    internal void Restart(long tick) => _edges.Add(('B', tick));
    internal void Resumed(long tick) => _edges.Add(('E', tick));

    internal void Finish(long begin, long end, int lost)
    {
        // Unknown loss must remain unlocated. Adding even one local gap would
        // make the downstream reader treat the rest of the trace as known.
        if (lost > 0) return;
        int first = 0, outstanding = 0, count = 0, gc = 0;
        bool restarting = false;
        long previous = begin;
        for (int i = 0; i < _edges.Count; i++)
        {
            var (kind, tick) = _edges[i];
            if (tick < previous || tick > end)
                throw new InvalidDataException("Suspension markers outside the ordered coverage window.");
            previous = tick;
            if (kind is 'S' or 'N')
            {
                if (outstanding != 0 && !restarting) throw BadOrder(tick);
                count++;
                if (kind == 'S') gc++;
                outstanding++;
                restarting = false;
            }
            else if (kind == 'B')
            {
                if (restarting || (outstanding == 0 && i != 0)) throw BadOrder(tick);
                if (outstanding == 0) outstanding++; // coverage starts during a suspension
                restarting = true;
            }
            else
            {
                if (outstanding == 0 && i != 0 || outstanding == 1 && !restarting)
                    throw BadOrder(tick);
                if (--outstanding > 0) continue;
                // A leading partial suspension lacks a reason. A mixed cluster
                // has multiple plausible ends. Neither gives a reliable GC span.
                if (count == 0 || _edges[first].Kind == 'B') Exclude(begin, tick);
                else if (gc != 0 && gc != count) Exclude(_edges[first].Tick, tick);
                else if (gc == count)
                {
                    // Keep GC-only overlaps in logged order for gc_markers.py.
                    // Its strict and optional policies must see the same events.
                    for (int k = first; k <= i; k++)
                    {
                        var edge = _edges[k];
                        string name = edge.Kind switch
                        {
                            'S' => "pause_start", 'B' => "GCRestartEEBegin", _ => "GCRestartEEEnd"
                        };
                        Markers.Add([name, edge.Tick]);
                    }
                }
                first = i + 1;
                outstanding = count = gc = 0;
                restarting = false;
            }
        }
        if (first < _edges.Count)
            Exclude(_edges[first].Kind == 'B' ? begin : _edges[first].Tick, end);

        static InvalidDataException BadOrder(long tick) => new($"Ambiguous CLR restart at tick {tick}.");
    }

    private void Exclude(long left, long right)
    {
        if (right <= left) throw new InvalidDataException("Ambiguous suspension has no measurable extent.");
        Gaps.Add([left, right]);
    }

    internal static void Check()
    {
        static Suspensions Read(string events, int lost = 0)
        {
            var reader = new Suspensions();
            long at = 10;
            foreach (char kind in events)
            {
                if (kind == 'B') reader.Restart(at);
                else if (kind == 'E') reader.Resumed(at);
                else reader.Start(at, kind == 'S');
                at++;
            }
            reader.Finish(0, 100, lost);
            return reader;
        }
        foreach (string cluster in new[] { "SBNEBE", "SBNBEE", "NBSEBE", "NBSBEE" })
        {
            var data = Read("SBE" + cluster + "SBE");
            if (data.Gaps is not [[13, 18]] || data.Markers.Count != 6 ||
                (long)data.Markers[2][1] != 12 || (long)data.Markers[3][1] != 19)
                throw new InvalidDataException($"Mixed restart cluster leaked into another pause ({cluster}).");
            var lost = Read(cluster, 1);
            if (lost.Gaps.Count != 0 || lost.Markers.Count != 0) throw new InvalidDataException("Loss incorrectly localized.");
        }
        if (Read("NBESBE").Markers.Count != 3 || Read("SBSBEE").Markers.Count != 6 ||
            Read("SBSEBE").Markers.Count != 6 || Read("BESBENB").Gaps is not [[0, 11], [15, 100]] ||
            Read("SBNE").Gaps is not [[10, 100]])
            throw new InvalidDataException("Suspension boundaries were lost.");
        try { Read("SNE"); throw new Exception("Unbalanced starts accepted."); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS mixed and GC-only restarts, cut-off pauses, malformed ordering and unlocated loss.");
    }
}
