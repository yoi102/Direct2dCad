namespace Direct2dCad.Rendering.Direct2D.Entities;

/// <summary>
/// The hatch line budget of one vector page (see <see cref="Hosting.Direct2DVectorPage"/>). Each family caps its own
/// lines, but a page of many dense hatches still came to millions of them: its XPS spool and the memory to write it
/// grew without bound. Every family drawn as lines records how many it spans and how far apart they are; a page that
/// drew more than <see cref="MaximumLines"/> is recorded again with <see cref="MinimumSpacingStrokeWidths"/> raised
/// just enough to fit, so only the densest families give way (see
/// <see cref="Direct2DHatchRenderer.ResolveLineSetStep"/>). Half a million lines export to XPS in about ten seconds,
/// to about 7 MB with 0.7 GB of memory; 1.2 million took 22 seconds, 16 MB and 1.5 GB.
/// </summary>
internal sealed class Direct2DVectorHatchBudget(long maximumLines = Direct2DVectorHatchBudget.DefaultMaximumLines)
{
    internal const long DefaultMaximumLines = 1 << 19;
    private const int BucketsPerOctave = 16;
    private const double MaximumSpacingLog2 = 40;
    private readonly Dictionary<(int Bucket, bool Dashed), (double LineSets, long Families)> _families = [];
    private bool _tightened;

    public long MaximumLines { get; } = Math.Max(1, maximumLines);

    /// <summary>The hatch lines drawn since the page was last recorded.</summary>
    public long DrawnLines { get; private set; }

    /// <summary>
    /// The spacing, in stroke widths, below which a family's lines are thinned to at most that far apart. At 1 only
    /// continuous lines closer than their stroke are, which overlap into solid ink.
    /// </summary>
    public double MinimumSpacingStrokeWidths { get; private set; } = 1;

    /// <summary>A family drawn as lines: the line sets it spans, their spacing and the lines it drew.</summary>
    public void Record(double lineSetCount, double spacingStrokeWidths, bool dashed, int drawnLines)
    {
        DrawnLines += drawnLines;
        if (!double.IsFinite(lineSetCount) || lineSetCount <= 0)
            return;

        var spacingLog2 = spacingStrokeWidths > 0 ? Math.Log2(spacingStrokeWidths) : -MaximumSpacingLog2;
        var bucket = (int)Math.Floor(Math.Clamp(spacingLog2, -MaximumSpacingLog2, MaximumSpacingLog2) * BucketsPerOctave);
        _families[(bucket, dashed)] = _families.TryGetValue((bucket, dashed), out var families)
            ? (families.LineSets + lineSetCount, families.Families + 1)
            : (lineSetCount, 1);
    }

    /// <summary>
    /// Called after the page is recorded. When it drew more than <see cref="MaximumLines"/> hatch lines (and was not
    /// already recorded again), sets the smallest <see cref="MinimumSpacingStrokeWidths"/> whose estimate fits, or
    /// the largest, which leaves about a line a family, and returns true: the page is to be recorded again.
    /// </summary>
    public bool TryTighten()
    {
        var overBudget = DrawnLines > MaximumLines && !_tightened;
        if (overBudget)
        {
            _tightened = true;
            var low = 0.0;
            var high = MaximumSpacingLog2;
            if (EstimateLines(1) <= MaximumLines)
            {
                high = 0;
            }
            else if (EstimateLines(Math.Pow(2, high)) <= MaximumLines)
            {
                for (var iteration = 0; iteration < 48; iteration++)
                {
                    var middle = (low + high) / 2;
                    if (EstimateLines(Math.Pow(2, middle)) <= MaximumLines)
                        high = middle;
                    else
                        low = middle;
                }
            }

            MinimumSpacingStrokeWidths = Math.Pow(2, high);
        }

        DrawnLines = 0;
        _families.Clear();
        return overBudget;
    }

    /// <summary>
    /// An upper bound on the lines the recorded families draw at <paramref name="minimumSpacing"/>: each bucket at
    /// its widest spacing (the fewest lines thinned away), and one line more a family for rounding.
    /// </summary>
    private double EstimateLines(double minimumSpacing)
    {
        var lines = 0.0;
        foreach (var ((bucket, dashed), families) in _families)
        {
            var widestSpacing = Math.Pow(2, (bucket + 1.0) / BucketsPerOctave);
            var step = Direct2DHatchRenderer.ResolveLineSetStep(
                1, widestSpacing, vectorOutput: true, dashed, minimumSpacing);
            lines += families.LineSets / step + families.Families;
        }

        return lines;
    }
}
