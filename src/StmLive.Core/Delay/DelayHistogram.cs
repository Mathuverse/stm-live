namespace StmLive.Core.Delay;

/// <summary>
/// Delay histogram matching the SQL <c>width_bucket(delay_s, -300, 1800, 35)</c> layout:
/// index 0 = earlier than -5 min, 1..35 = one-minute bins from -5 to +30 min, 36 = 30 min or later.
/// Histograms add up exactly, so any date range can be summarized from hourly rows.
/// </summary>
public sealed class DelayHistogram
{
    public const int Bins = 37;
    public const int MinS = -300;
    public const int MaxS = 1800;
    public const int WidthS = 60;

    /// <summary>On time = no more than 1 minute early and less than 5 minutes late (ADR 0004).</summary>
    public const int OnTimeEarlyS = -60;
    public const int OnTimeLateS = 300;

    public long[] Counts { get; } = new long[Bins];
    public long N => Counts.Sum();

    public static int BinOf(int delayS) =>
        delayS < MinS ? 0 : delayS >= MaxS ? Bins - 1 : 1 + (delayS - MinS) / WidthS;

    public void Add(int delayS) => Counts[BinOf(delayS)]++;

    public void Add(IReadOnlyList<int> hist)
    {
        if (hist.Count != Bins) throw new ArgumentException($"Expected {Bins} bins, got {hist.Count}");
        for (var i = 0; i < Bins; i++) Counts[i] += hist[i];
    }

    /// <summary>Quantile in seconds, linear inside the bin. Overflow bins report their edge.</summary>
    public double? Quantile(double q)
    {
        var n = N;
        if (n == 0) return null;
        var target = q * n;
        long cum = 0;
        for (var i = 0; i < Bins; i++)
        {
            var c = Counts[i];
            if (c == 0) continue;
            if (cum + c >= target)
            {
                if (i == 0) return MinS;
                if (i == Bins - 1) return MaxS;
                var lo = MinS + (i - 1) * WidthS;
                return lo + WidthS * Math.Clamp((target - cum) / c, 0, 1);
            }
            cum += c;
        }
        return MaxS;
    }

    /// <summary>Share of observations in the on-time window, using whole bins (-1 min to +5 min).</summary>
    public double? OnTimeShare()
    {
        var n = N;
        if (n == 0) return null;
        long ok = 0;
        for (var i = BinOf(OnTimeEarlyS); i < BinOf(OnTimeLateS); i++) ok += Counts[i];
        return (double)ok / n;
    }
}
